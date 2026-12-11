using FluentAssertions;
using FluentValidation;
using InventoryX.Application.Commands.RequestHandlers.Inventory;
using InventoryX.Application.Commands.Requests.Inventory;
using InventoryX.Application.Exceptions;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Catalog;
using InventoryX.Domain.Models.Inventory;
using InventoryX.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Tests.Inventory;

public sealed class UxStockIntentTests : IDisposable
{
    private readonly TestDb _db = new(Guid.NewGuid(), "ux-stock-intent-actor");

    [Fact]
    public async Task Positive_consumption_quantity_posts_one_equal_negative_ledger_effect()
    {
        await using var context = _db.CreateContext();
        var location = new Location { Name = "Kitchen" };
        var product = new Product { Name = "Rice", SellingPrice = 10m };
        context.AddRange(location, product);
        await context.SaveChangesAsync();
        var ledger = new StockLedger(context);
        await ledger.AppendAsync([new StockMovementRequest(MovementType.Adjustment, product.Id, location.Id, 8m)]);
        await context.SaveChangesAsync();
        var versionBeforeConsumption = (await context.StockLevels.SingleAsync()).RowVersion;

        await new RecordConsumptionCommandHandler(context, ledger).Handle(new RecordConsumptionCommand
        {
            LocationId = location.Id,
            ReasonCode = "PersonalUse",
            Lines = [new AdjustmentLineDto { ProductId = product.Id, QtyDelta = 3m }],
        }, CancellationToken.None);

        (await context.StockLevels.SingleAsync()).QtyOnHand.Should().Be(5m);
        (await context.StockLevels.SingleAsync()).RowVersion.Should().NotEqual(versionBeforeConsumption);
        var movement = await context.StockMovements.OrderByDescending(row => row.OccurredAt).FirstAsync();
        movement.QtyDelta.Should().Be(-3m);
        movement.ReasonCode.Should().Be("PersonalUse");
    }

    [Fact]
    public async Task Negative_consumption_intent_is_rejected_before_any_stock_effect()
    {
        await using var context = _db.CreateContext();
        var location = new Location { Name = "Kitchen" };
        var product = new Product { Name = "Rice", SellingPrice = 10m };
        context.AddRange(location, product);
        await context.SaveChangesAsync();
        var ledger = new StockLedger(context);

        var act = () => new RecordConsumptionCommandHandler(context, ledger).Handle(new RecordConsumptionCommand
        {
            LocationId = location.Id,
            ReasonCode = "PersonalUse",
            Lines = [new AdjustmentLineDto { ProductId = product.Id, QtyDelta = -3m }],
        }, CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>();
        (await context.StockMovements.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Consumption_cannot_read_or_mutate_another_tenants_location()
    {
        await using var ownerContext = _db.CreateContext();
        var location = new Location { Name = "Private location" };
        var product = new Product { Name = "Rice", SellingPrice = 10m };
        ownerContext.AddRange(location, product);
        await ownerContext.SaveChangesAsync();

        await using var otherTenantContext = _db.CreateContext(new TestTenantContext
        {
            TenantId = Guid.NewGuid(),
            UserId = "other-tenant-user",
        });
        var handler = new RecordConsumptionCommandHandler(otherTenantContext, new StockLedger(otherTenantContext));
        var act = () => handler.Handle(new RecordConsumptionCommand
        {
            LocationId = location.Id,
            ReasonCode = "PersonalUse",
            Lines = [new AdjustmentLineDto { ProductId = product.Id, QtyDelta = 1m }],
        }, CancellationToken.None);

        await act.Should().ThrowAsync<NotFoundException>();
        (await ownerContext.StockMovements.CountAsync()).Should().Be(0);
    }

    public void Dispose() => _db.Dispose();
}
