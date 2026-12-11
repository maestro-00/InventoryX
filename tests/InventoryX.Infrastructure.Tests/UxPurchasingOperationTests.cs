using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Common;
using InventoryX.Domain.Models.Purchasing;
using InventoryX.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Infrastructure.Tests;

/// <summary>Provider checks for optimistic concurrency on saved purchasing effects.</summary>
[Collection("Shared PostgreSQL integration database")]
public sealed class UxPurchasingOperationTests
{
    private static readonly Guid TenantId = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
    private const string ActorId = "ux-purchasing-operation-test-actor";

    [PostgresFact]
    public async Task Goods_receipt_has_a_persisted_optimistic_concurrency_token()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable("UX_OPERATION_IDENTITY_TEST_CONNECTION"))
            .Options;
        await using var context = new AppDbContext(options);
        var property = context.Model.FindEntityType(typeof(GoodsReceipt))!
            .FindProperty(nameof(GoodsReceipt.RowVersion));

        Assert.NotNull(property);
        Assert.True(property!.IsConcurrencyToken);
        await context.Database.MigrateAsync();
        await context.Database.OpenConnectionAsync();
        await using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT data_type FROM information_schema.columns WHERE table_name = 'GoodsReceipts' AND column_name = 'RowVersion'";
        Assert.Equal("bytea", await command.ExecuteScalarAsync());
    }

    [PostgresFact]
    public async Task Purchasing_operation_kinds_allow_same_key_but_reject_a_duplicate_effect_identity()
    {
        var key = "purchasing-" + Guid.NewGuid().ToString("N");
        var kinds = new[]
        {
            "purchasing.receipt.v2",
            "purchasing.supplier-invoice.v2",
            "purchasing.landed-cost.v2",
            "purchasing.close-short.v2",
        };
        await using (var context = CreateTenantContext())
        {
            await context.Database.MigrateAsync();
            context.OperationIdentities.AddRange(kinds.Select(kind => NewIdentity(kind, key)));
            await context.SaveChangesAsync();
        }

        await using (var context = CreateTenantContext())
        {
            Assert.Equal(4, await context.OperationIdentities.IgnoreQueryFilters()
                .CountAsync(item => item.TenantId == TenantId && item.Key == key));
            context.OperationIdentities.Add(NewIdentity(kinds[0], key));
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        }

        await using (var context = CreateTenantContext())
        {
            var rows = await context.OperationIdentities.IgnoreQueryFilters()
                .Where(item => item.TenantId == TenantId && item.Key == key).ToListAsync();
            Assert.Equal(4, rows.Count);
            context.OperationIdentities.RemoveRange(rows);
            await context.SaveChangesAsync();
        }
    }

    private static AppDbContext CreateTenantContext()
    {
        var tenant = new TestTenantContext { TenantId = TenantId, UserId = ActorId, Role = "Owner", LocationScope = "*" };
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable("UX_OPERATION_IDENTITY_TEST_CONNECTION"))
            .AddInterceptors(new TenantSaveChangesInterceptor(tenant))
            .Options;
        return new AppDbContext(options, tenant);
    }

    private static OperationIdentity NewIdentity(string kind, string key) => new()
    {
        TenantId = TenantId,
        ActorId = ActorId,
        OperationKind = kind,
        Key = key,
        PayloadHash = Guid.NewGuid().ToString("N"),
        State = OperationIdentityState.InProgress,
        CreatedAt = DateTime.UtcNow,
    };
}
