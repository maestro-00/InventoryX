using FluentAssertions;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Auditing;
using InventoryX.Infrastructure.Data;
using InventoryX.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace InventoryX.Infrastructure.Tests;

[Collection("Shared PostgreSQL integration database")]
public sealed class UxNotificationTargetTests : IDisposable
{
    private readonly TestDb _db = new(Guid.NewGuid(), "owner-1");

    [Fact]
    public async Task Notification_consolidation_updates_only_typed_target_metadata_and_severity()
    {
        await using var context = _db.CreateContext();
        var service = new NotificationService(context);
        var productId = Guid.NewGuid();
        var locationId = Guid.NewGuid();
        await service.RaiseAsync(NotificationType.LowStock, "low-stock:key", "Low stock", severity: NotificationSeverity.Warning,
            targetKind: NotificationTargetKind.Product, targetId: productId.ToString(), targetLocationId: locationId);
        await service.RaiseAsync(NotificationType.OutOfStock, "low-stock:key", "Out of stock", severity: NotificationSeverity.Critical,
            targetKind: NotificationTargetKind.Product, targetId: productId.ToString(), targetLocationId: locationId);

        var notification = await context.Notifications.SingleAsync();
        notification.OccurrenceCount.Should().Be(2);
        notification.Severity.Should().Be(NotificationSeverity.Critical);
        notification.TargetKind.Should().Be(NotificationTargetKind.Product);
        notification.TargetId.Should().Be(productId.ToString());
        notification.TargetLocationId.Should().Be(locationId);
        notification.ConsolidationKey.Should().Be("low-stock:key");
    }

    [Fact]
    public async Task Unsupported_historical_target_stays_untyped_and_does_not_gain_a_client_url()
    {
        await using var context = _db.CreateContext();
        context.Notifications.Add(new Notification
        {
            Type = NotificationType.DailyDigest,
            Channel = NotificationChannel.InApp,
            ConsolidationKey = "legacy:opaque:private",
            Title = "Older alert",
            LastRaisedAt = DateTime.UtcNow,
        });
        await context.SaveChangesAsync();

        var notification = await context.Notifications.SingleAsync();
        notification.TargetKind.Should().BeNull();
        notification.TargetId.Should().BeNull();
    }

    [PostgresFact]
    public async Task Migration_backfills_only_recognized_legacy_notification_targets()
    {
        await using var postgres = CreatePostgresContext();
        await postgres.Database.MigrateAsync();
        var tenantId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var locationId = Guid.NewGuid();
        var known = new Notification
        {
            TenantId = tenantId,
            Type = NotificationType.LowStock,
            ConsolidationKey = $"low-stock:{productId}:{locationId}",
            Title = "Legacy low stock",
            LastRaisedAt = DateTime.UtcNow,
        };
        var opaque = new Notification
        {
            TenantId = tenantId,
            Type = NotificationType.DailyDigest,
            ConsolidationKey = "legacy:opaque:private",
            Title = "Legacy digest",
            LastRaisedAt = DateTime.UtcNow,
        };
        postgres.Notifications.AddRange(known, opaque);
        await postgres.SaveChangesAsync();
        postgres.Entry(known).Property(item => item.TargetKind).CurrentValue = null;
        postgres.Entry(known).Property(item => item.TargetId).CurrentValue = null;
        postgres.Entry(known).Property(item => item.TargetLocationId).CurrentValue = null;
        await postgres.SaveChangesAsync();

        var migrationType = postgres.GetService<IMigrationsAssembly>().Migrations.Single(pair =>
            pair.Key.EndsWith("_UxReportingLifecycleAndNotificationTargets", StringComparison.Ordinal)).Value;
        var migration = postgres.GetService<IMigrationsAssembly>().CreateMigration(migrationType, postgres.Database.ProviderName!);
        await postgres.Database.OpenConnectionAsync();
        foreach (var sqlOperation in migration.UpOperations.OfType<SqlOperation>())
        {
            await using var command = postgres.Database.GetDbConnection().CreateCommand();
            command.CommandText = sqlOperation.Sql;
            await command.ExecuteNonQueryAsync();
        }

        postgres.ChangeTracker.Clear();
        var rows = await postgres.Notifications.IgnoreQueryFilters().Where(item => item.TenantId == tenantId).ToListAsync();
        var restored = rows.Single(item => item.Id == known.Id);
        restored.TargetKind.Should().Be(NotificationTargetKind.Product);
        restored.TargetId.Should().Be(productId.ToString());
        restored.TargetLocationId.Should().Be(locationId);
        rows.Single(item => item.Id == opaque.Id).TargetKind.Should().BeNull();
        postgres.Notifications.RemoveRange(rows);
        await postgres.SaveChangesAsync();
    }

    public void Dispose() => _db.Dispose();

    private static AppDbContext CreatePostgresContext()
    {
        var tenant = new TestTenantContext();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable("UX_OPERATION_IDENTITY_TEST_CONNECTION"))
            .AddInterceptors(new TenantSaveChangesInterceptor(tenant)).Options;
        return new AppDbContext(options, tenant);
    }
}
