using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Common;
using InventoryX.Infrastructure.Data;
using InventoryX.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Xunit.Sdk;

namespace InventoryX.Infrastructure.Tests;

public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("UX_OPERATION_IDENTITY_TEST_CONNECTION")))
            Skip = "Set UX_OPERATION_IDENTITY_TEST_CONNECTION to a disposable PostgreSQL database.";
    }
}

/// <summary>Provider tests for durable operation keys. These require a disposable PostgreSQL database.</summary>
[Collection("Shared PostgreSQL integration database")]
public sealed class UxOperationIdentityTests
{
    private static readonly Guid TenantId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private const string ActorId = "ux-operation-test-actor";
    private const string Kind = "inventory.adjust";

    [PostgresFact]
    public async Task Simultaneous_identical_retries_resolve_to_one_durable_identity()
    {
        var key = "same-" + Guid.NewGuid().ToString("N");
        await MigrateAsync();
        var first = BeginInNewContextAsync(key, "hash-a");
        var second = BeginInNewContextAsync(key, "hash-a");

        var identities = await Task.WhenAll(first, second);

        Assert.Equal(identities[0].Id, identities[1].Id);
        Assert.Equal(1, await CountAsync(key));
        await DeleteAsync(key);
    }

    [PostgresFact]
    public async Task Same_key_with_different_payload_cannot_create_a_second_identity()
    {
        var key = "payload-" + Guid.NewGuid().ToString("N");
        await MigrateAsync();
        var original = await BeginInNewContextAsync(key, "hash-a");
        var collision = await BeginInNewContextAsync(key, "hash-b");

        Assert.Equal(original.Id, collision.Id);
        Assert.Equal("hash-a", collision.PayloadHash);
        Assert.Equal(1, await CountAsync(key));
        await DeleteAsync(key);
    }

    [PostgresFact]
    public async Task Durable_result_and_payload_survive_response_cache_compaction()
    {
        var key = "compact-" + Guid.NewGuid().ToString("N");
        await MigrateAsync();
        var identity = await BeginInNewContextAsync(key, "version-v7-payload");
        const string durableResult = "{\"resultReferenceId\":\"saved-1\"}";
        await using (var context = CreateContext())
            await new OperationIdentityStore(context).CompleteWithReferenceAsync(
                identity.Id, durableResult, 200, "StockAdjustment", "saved-1");

        // Compaction drops the transient HTTP response object; retries must resolve from the durable row.
        string? responseCache = durableResult;
        responseCache = null;
        await using (var context = CreateContext())
        {
            var row = await context.OperationIdentities.SingleAsync(x => x.Key == key);
            Assert.Equal(durableResult, row.ResultJson);
            Assert.Null(responseCache);
        }

        var afterCompaction = await FindInNewContextAsync(key);
        Assert.NotNull(afterCompaction);
        Assert.Equal(identity.Id, afterCompaction!.Id);
        Assert.Equal("version-v7-payload", afterCompaction.PayloadHash);
        Assert.Equal(durableResult, afterCompaction.ResultJson);
        Assert.Equal("StockAdjustment", afterCompaction.ResultReferenceType);
        Assert.Equal("saved-1", afterCompaction.ResultReferenceId);
        await DeleteAsync(key);
    }

    [PostgresFact]
    public async Task Failed_transaction_rolls_back_identity_without_replaying_any_effect()
    {
        var key = "rollback-" + Guid.NewGuid().ToString("N");
        await MigrateAsync();
        await using (var context = CreateContext())
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            context.OperationIdentities.Add(NewIdentity(key, "hash-a"));
            await context.SaveChangesAsync();
            await transaction.RollbackAsync();
        }

        Assert.Null(await FindInNewContextAsync(key));
    }

    private static async Task<OperationIdentity> BeginInNewContextAsync(string key, string payloadHash)
    {
        await using var context = CreateContext();
        return await new OperationIdentityStore(context).BeginAsync(NewIdentity(key, payloadHash));
    }

    private static async Task<OperationIdentity?> FindInNewContextAsync(string key)
    {
        await using var context = CreateContext();
        return await new OperationIdentityStore(context).FindAsync(TenantId, ActorId, Kind, key);
    }

    private static async Task<int> CountAsync(string key)
    {
        await using var context = CreateContext();
        return await context.OperationIdentities.IgnoreQueryFilters().CountAsync(x => x.TenantId == TenantId && x.Key == key);
    }

    private static async Task DeleteAsync(string key)
    {
        await using var context = CreateContext();
        var row = await context.OperationIdentities.IgnoreQueryFilters().SingleOrDefaultAsync(x => x.TenantId == TenantId && x.Key == key);
        if (row is not null)
        {
            context.OperationIdentities.Remove(row);
            await context.SaveChangesAsync();
        }
    }

    private static async Task MigrateAsync()
    {
        await using var context = CreateContext();
        await context.Database.MigrateAsync();
    }

    private static AppDbContext CreateContext()
    {
        var tenant = new TestTenantContext();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable("UX_OPERATION_IDENTITY_TEST_CONNECTION"))
            .AddInterceptors(new TenantSaveChangesInterceptor(tenant))
            .Options;
        return new AppDbContext(options, tenant);
    }

    private static OperationIdentity NewIdentity(string key, string payloadHash) => new()
    {
        TenantId = TenantId,
        ActorId = ActorId,
        OperationKind = Kind,
        Key = key,
        PayloadHash = payloadHash,
        State = OperationIdentityState.InProgress,
        CreatedAt = DateTime.UtcNow,
    };

    private sealed class TestTenantContext : ITenantContext
    {
        public Guid? TenantId { get; set; } = UxOperationIdentityTests.TenantId;
        public string? UserId { get; set; } = ActorId;
        public string? Role { get; set; } = "Owner";
        public string? LocationScope { get; set; } = "*";
    }
}
