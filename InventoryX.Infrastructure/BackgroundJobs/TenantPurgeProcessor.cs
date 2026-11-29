using System.Data;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.Data;
using InventoryX.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace InventoryX.Infrastructure.BackgroundJobs;

/// <summary>Consumes deletion requests only after rechecking retention, warning acceptance and outstanding collections.</summary>
public sealed class TenantPurgeProcessor(AppDbContext context, ITenantContext tenantContext)
{
    public async Task<int> ProcessBatchAsync(DateTime now, CancellationToken cancellationToken = default)
    {
        var candidates = await context.OutboxMessages.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.Type == "tenant.purge.requested" && m.ProcessedAt == null && m.AvailableAt <= now)
            .OrderBy(m => m.OccurredAt).Select(m => new { m.Id, m.TenantId }).Take(20).ToListAsync(cancellationToken);
        var purged = 0;
        foreach (var candidate in candidates)
        {
            context.ChangeTracker.Clear();
            tenantContext.TenantId = candidate.TenantId;
            await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            var message = await context.OutboxMessages.SingleOrDefaultAsync(m => m.Id == candidate.Id, cancellationToken);
            if (message is null || message.ProcessedAt is not null) continue;
            var subscription = await context.Subscriptions.SingleOrDefaultAsync(cancellationToken);
            if (subscription is null || subscription.CancelledAt is null || subscription.Status != SubscriptionStatus.PurgePending)
            {
                message.ProcessedAt = now;
                await context.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                continue;
            }
            if (subscription.CancelledAt.Value.AddDays(90) > now || subscription.PurgeAt is null || subscription.PurgeAt > now ||
                subscription.RetentionWarningAcceptedAt is null || subscription.RetentionWarningAcceptedAt.Value.AddDays(7) > now)
            {
                message.AvailableAt = now.AddHours(1);
                await context.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                continue;
            }
            // Versioned write serializes deletion against payment preparation and verified reactivation.
            subscription.UpdatedAt = now;
            await context.SaveChangesAsync(cancellationToken);
            if (await context.PaymentIntents.AnyAsync(i => i.SubscriptionId == subscription.Id && i.Status == PaymentIntentStatus.Pending, cancellationToken) ||
                await context.BillingIdempotencyRecords.AnyAsync(r => r.Key == $"__billing:collection:{subscription.Id:N}", cancellationToken))
            {
                message.AvailableAt = now.AddMinutes(1);
                await context.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                continue;
            }
            var sql = context.GetService<ISqlGenerationHelper>();
            foreach (var entity in DeletionOrder(context.Model))
            {
                var store = StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
                var table = sql.DelimitIdentifier(store.Name, store.Schema);
                var tenantColumn = sql.DelimitIdentifier(entity.FindProperty("TenantId")!.GetColumnName(store)!);
#pragma warning disable EF1002 // Identifiers come only from EF metadata and are delimited; tenant values are parameters.
                // Self-referential category trees can contain parents before children in storage order.
                foreach (var property in entity.GetForeignKeys().Where(fk => fk.PrincipalEntityType == entity)
                    .SelectMany(fk => fk.Properties).Where(p => p.IsNullable).Distinct())
                {
                    var column = sql.DelimitIdentifier(property.GetColumnName(store)!);
                    await context.Database.ExecuteSqlRawAsync($"UPDATE {table} SET {column} = NULL WHERE {tenantColumn} = {{0}};", [candidate.TenantId], cancellationToken);
                }
                // This is the sole lifecycle deletion path, including tenant audit history. Ordinary saves remain append-only.
                await context.Database.ExecuteSqlRawAsync($"DELETE FROM {table} WHERE {tenantColumn} = {{0}};", [candidate.TenantId], cancellationToken);
#pragma warning restore EF1002
            }
            await context.Tenants.Where(t => t.Id == candidate.TenantId).ExecuteDeleteAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            context.ChangeTracker.Clear();
            BillingMetrics.TenantsPurged.Add(1);
            purged++;
        }
        return purged;
    }

    private static IEnumerable<IEntityType> DeletionOrder(IModel model)
    {
        var remaining = model.GetEntityTypes().Where(e => e.BaseType is null && e.GetTableName() is not null &&
            e.FindProperty("TenantId")?.ClrType is { } type && (type == typeof(Guid) || type == typeof(Guid?))).ToList();
        var ordered = new List<IEntityType>();
        while (remaining.Count > 0)
        {
            var leaf = remaining.FirstOrDefault(principal => !remaining.Any(dependent => dependent != principal &&
                dependent.GetForeignKeys().Any(fk => fk.PrincipalEntityType == principal)));
            if (leaf is null) throw new InvalidOperationException("Tenant deletion requires an explicit strategy for the relationship cycle.");
            ordered.Add(leaf);
            remaining.Remove(leaf);
        }
        return ordered;
    }
}
