using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Auditing;
using InventoryX.Domain.Models.Common;
using InventoryX.Domain.Models.Inventory;
using InventoryX.Domain.Models.Purchasing;
using InventoryX.Domain.Models.Selling;
using InventoryX.Domain.Models.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace InventoryX.Infrastructure.Data
{
    /// <summary>
    /// Stamps TenantId and audit fields on save, rejects cross-tenant writes
    /// (constitution G6 release-blocking rule) and enforces append-only
    /// semantics for the audit log.
    /// </summary>
    public class TenantSaveChangesInterceptor(ITenantContext tenantContext) : SaveChangesInterceptor
    {
        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            ApplyRules(eventData.Context);
            return base.SavingChanges(eventData, result);
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            ApplyRules(eventData.Context);
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        private void ApplyRules(DbContext? context)
        {
            if (context is null) return;
            var now = DateTime.UtcNow;
            var currentTenant = tenantContext.TenantId;
            var currentUser = tenantContext.UserId;

            var billingAudits = new List<AuditLogEntry>();
            foreach (var entry in context.ChangeTracker.Entries().ToList())
            {
                if (entry.Entity is PaymentMethod method && entry.State is EntityState.Added or EntityState.Modified)
                {
                    if (method.EncryptedAuthorizationCode is { } authorization && !authorization.StartsWith("v1:", StringComparison.Ordinal))
                        throw new InvalidOperationException("Billing authorization must be encrypted before persistence.");
                    if (method.EncryptedPhoneNumber is { } phone && !phone.StartsWith("v1:", StringComparison.Ordinal))
                        throw new InvalidOperationException("Billing phone must be encrypted before persistence.");
                }
                if (entry.Entity is AuditLogEntry && entry.State is EntityState.Modified or EntityState.Deleted)
                    throw new InvalidOperationException("AuditLogEntry is append-only; entries cannot be modified or deleted.");

                if (entry.Entity is Subscription or BillingPeriod or PaymentIntent or PaymentAttempt
                    or PaymentMethod or ScheduledSubscriptionChange or Sale or StockLevel
                    or PurchaseOrder or GoodsReceipt
                    && entry.State is EntityState.Added or EntityState.Modified)
                {
                    entry.Property(nameof(GlobalModel.RowVersion)).CurrentValue = Guid.NewGuid().ToByteArray();
                    if (entry.State == EntityState.Modified)
                        entry.Property(nameof(GlobalModel.RowVersion)).IsModified = true;
                }

                if (entry.Entity is GlobalModel global)
                {
                    switch (entry.State)
                    {
                        case EntityState.Added:
                            global.CreatedAt = global.CreatedAt == default ? now : global.CreatedAt;
                            global.CreatedBy ??= currentUser;
                            break;
                        case EntityState.Modified:
                            global.UpdatedAt = now;
                            global.UpdatedBy = currentUser;
                            break;
                    }
                }

                if (entry.Entity is BaseModel tenantOwned)
                {
                    switch (entry.State)
                    {
                        case EntityState.Added when tenantOwned.TenantId == Guid.Empty:
                            tenantOwned.TenantId = currentTenant
                                ?? throw new InvalidOperationException(
                                    "Cannot save a tenant-owned entity without a tenant context.");
                            break;
                        case EntityState.Added:
                        case EntityState.Modified:
                        case EntityState.Deleted:
                            if (currentTenant is not null && tenantOwned.TenantId != currentTenant)
                                throw new InvalidOperationException(
                                    $"Rejected cross-tenant write: entity {entry.Metadata.ClrType.Name} belongs to another tenant.");
                            break;
                    }
                }
                if (entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
                    && entry.Entity is GlobalModel billingEntity
                    && BillingAuditSnapshot.Capture(entry) is { } snapshot
                    && (entry.State != EntityState.Modified || entry.Entity is Tenant || snapshot.Before != snapshot.After))
                    billingAudits.Add(new AuditLogEntry
                    {
                        TenantId = billingEntity is BaseModel owned ? owned.TenantId : billingEntity.Id,
                        Actor = currentUser ?? "system",
                        Action = $"billing.{entry.Metadata.ClrType.Name}.{entry.State.ToString().ToLowerInvariant()}",
                        EntityType = entry.Metadata.ClrType.Name,
                        EntityId = billingEntity.Id.ToString(),
                        BeforeJson = snapshot.Before,
                        AfterJson = snapshot.After,
                        OccurredAt = now,
                        CreatedAt = now,
                        CreatedBy = currentUser,
                    });
            }
            context.Set<AuditLogEntry>().AddRange(billingAudits);
        }
    }
}
