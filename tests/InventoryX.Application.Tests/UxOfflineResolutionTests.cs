using System.Text.Json;
using FluentAssertions;
using InventoryX.Application.Commands.RequestHandlers.Sync;
using InventoryX.Application.Commands.Requests.Sync;
using InventoryX.Application.Exceptions;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Inventory;
using InventoryX.Domain.Models.Selling;
using InventoryX.Domain.Models.Sync;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Tests;

public sealed class UxOfflineResolutionTests : IDisposable
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly TestDb _db;

    public UxOfflineResolutionTests()
    {
        _db = new TestDb(_tenantId, "manager-1");
        _db.TenantContext.Role = "Manager";
        _db.TenantContext.LocationScope = "*";
    }

    [Fact]
    public async Task Retry_release_preserves_the_original_offline_identity_and_payload()
    {
        await using var context = _db.CreateContext();
        var (location, register, rejected) = await AddRejectedAsync(context, """{"sale":1}""", "payload-hash");
        var before = (rejected.ClientSaleId, rejected.RegisterId, rejected.PayloadJson, rejected.PayloadHash);

        var result = await new ResolveRejectedOfflineSaleCommandHandler(context, _db.TenantContext)
            .Handle(new ResolveRejectedOfflineSaleCommand
            {
                RejectedSaleId = rejected.Id,
                Resolution = "retryRelease",
                Note = "Catalogue entry has been restored",
            }, CancellationToken.None);

        result.Status.Should().Be(nameof(RejectedOfflineSaleStatus.ReleasedForRetry));
        var stored = await context.RejectedOfflineSales.SingleAsync(item => item.Id == rejected.Id);
        (stored.ClientSaleId, stored.RegisterId, stored.PayloadJson, stored.PayloadHash).Should().Be(before);
        stored.ResolvedBy.Should().Be(_db.TenantContext.UserId);
        stored.ResolvedAt.Should().NotBeNull();
        location.Should().NotBeNull();
        register.Should().NotBeNull();
    }

    [Fact]
    public async Task Reconciliation_links_an_authoritative_sale_without_rewriting_the_rejected_envelope()
    {
        await using var context = _db.CreateContext();
        var (_, register, rejected) = await AddRejectedAsync(context, """{"sale":2}""", "unchanged-hash");
        var reconciliation = new Sale
        {
            LocationId = register.LocationId,
            RegisterId = register.Id,
            ShiftId = Guid.NewGuid(),
            CashierId = "manager-1",
            ClientSaleId = Guid.NewGuid(),
            Status = SaleStatus.Completed,
            OccurredAt = DateTime.UtcNow,
        };
        context.Sales.Add(reconciliation);
        await context.SaveChangesAsync();

        var result = await new ResolveRejectedOfflineSaleCommandHandler(context, _db.TenantContext)
            .Handle(new ResolveRejectedOfflineSaleCommand
            {
                RejectedSaleId = rejected.Id,
                Resolution = "reconcileLinked",
                LinkedReconciliationSaleId = reconciliation.Id,
                Note = "Compensating sale verified",
            }, CancellationToken.None);

        result.Status.Should().Be(nameof(RejectedOfflineSaleStatus.Reconciled));
        result.LinkedReconciliationSaleId.Should().Be(reconciliation.Id);
        var stored = await context.RejectedOfflineSales.SingleAsync(item => item.Id == rejected.Id);
        stored.ClientSaleId.Should().Be(rejected.ClientSaleId);
        stored.PayloadJson.Should().Be("""{"sale":2}""");
        stored.PayloadHash.Should().Be("unchanged-hash");
    }

    [Fact]
    public async Task Non_manager_cannot_resolve_a_rejected_offline_sale()
    {
        await using var context = _db.CreateContext();
        var (_, _, rejected) = await AddRejectedAsync(context, "{}", "hash");
        _db.TenantContext.Role = "Cashier";

        var act = () => new ResolveRejectedOfflineSaleCommandHandler(context, _db.TenantContext)
            .Handle(new ResolveRejectedOfflineSaleCommand
            {
                RejectedSaleId = rejected.Id,
                Resolution = "retryRelease",
            }, CancellationToken.None);

        var error = await act.Should().ThrowAsync<CustomException>();
        error.Which.StatusCode.Should().Be(403);
    }

    [Fact]
    public async Task Manager_cannot_resolve_or_list_rejected_sales_outside_location_scope()
    {
        await using var context = _db.CreateContext();
        var (location, _, rejected) = await AddRejectedAsync(context, "{}", "hash");
        _db.TenantContext.LocationScope = Guid.NewGuid().ToString("D");

        var resolve = () => new ResolveRejectedOfflineSaleCommandHandler(context, _db.TenantContext)
            .Handle(new ResolveRejectedOfflineSaleCommand
            {
                RejectedSaleId = rejected.Id,
                Resolution = "retryRelease",
            }, CancellationToken.None);

        await resolve.Should().ThrowAsync<NotFoundException>();
        var listed = await new ListRejectedOfflineSalesQueryHandler(context, _db.TenantContext)
            .Handle(new ListRejectedOfflineSalesQuery(), CancellationToken.None);
        listed.Should().BeEmpty();
        location.Should().NotBeNull();
    }

    [Fact]
    public async Task Manager_list_contains_only_scoped_sales_and_safe_cause_impact_and_actions()
    {
        await using var context = _db.CreateContext();
        var payload = """{"lines":[{"qty":2,"unitPrice":10,"lineDiscount":1,"taxComponentsJson":"[{\"amount\":1.5}]"}]}""";
        var (location, _, rejected) = await AddRejectedAsync(context, payload, "hash");
        _db.TenantContext.LocationScope = location.Id.ToString("D");

        var listed = await new ListRejectedOfflineSalesQueryHandler(context, _db.TenantContext)
            .Handle(new ListRejectedOfflineSalesQuery(), CancellationToken.None);

        listed.Should().ContainSingle();
        listed[0].LocationId.Should().Be(location.Id);
        listed[0].OriginalAmount.Should().Be(20.5m);
        listed[0].Cause.Should().Be("The sale could not be synchronized with the current product or stock data.");
        listed[0].Impact.Should().Contain("original device-saved sale is retained");
        listed[0].AllowedActions.Should().Equal("retryRelease", "reconcileLinked");
        listed[0].Id.Should().Be(rejected.Id);
        JsonSerializer.Serialize(listed).Should().NotContain("total");
    }

    private async Task<(Location Location, Register Register, RejectedOfflineSale Rejected)> AddRejectedAsync(
        InventoryX.Infrastructure.Data.AppDbContext context,
        string payload,
        string hash)
    {
        var location = new Location { Name = "Main" };
        var register = new Register { Name = "Till 1", LocationId = location.Id };
        var rejected = new RejectedOfflineSale
        {
            ClientSaleId = Guid.NewGuid(),
            RegisterId = register.Id,
            PayloadJson = payload,
            PayloadHash = hash,
            RejectionReason = "Stock snapshot is stale",
            TraceId = "trace-offline-1",
            Status = RejectedOfflineSaleStatus.Open,
        };
        context.AddRange(location, register, rejected);
        await context.SaveChangesAsync();
        return (location, register, rejected);
    }

    public void Dispose() => _db.Dispose();
}
