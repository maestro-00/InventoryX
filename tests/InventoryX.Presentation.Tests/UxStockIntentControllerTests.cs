using FluentAssertions;
using InventoryX.Application.Commands.Requests.Inventory;
using InventoryX.Application.DTOs.Inventory;
using InventoryX.Application.Services.IServices;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Catalog;
using InventoryX.Domain.Models.Inventory;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.Services;
using InventoryX.Presentation.Controllers.v2;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace InventoryX.Presentation.Tests;

public sealed class UxStockIntentControllerTests : IDisposable
{
    private readonly TestDb _db = new(Guid.NewGuid(), "stock-intent-manager");

    [Fact]
    public async Task Adjustment_replay_returns_saved_result_without_running_effect_twice()
    {
        await using var context = _db.CreateContext();
        var location = new Location { Name = "Main" };
        var product = new Product { Name = "Rice", SellingPrice = 10m };
        context.AddRange(location, product);
        await context.SaveChangesAsync();
        var ledger = new StockLedger(context);
        await ledger.AppendAsync([new StockMovementRequest(MovementType.Adjustment, product.Id, location.Id, 8m)]);
        await context.SaveChangesAsync();
        var level = await context.StockLevels.SingleAsync();
        var version = Convert.ToBase64String(level.RowVersion!);
        var sender = new Mock<ISender>();
        sender.Setup(mock => mock.Send(It.IsAny<IRequest<RecordStockAdjustmentResult>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RecordStockAdjustmentResult("Applied", [product.Id]));
        var access = new Mock<IPosAccess>();
        access.Setup(mock => mock.RequireAsync(Permission.ManageStock, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var controller = CreateController(sender.Object, context, access.Object);
        controller.Request.Headers["If-Match"] = $"\"{version}\"";
        var body = new StockController.AdjustmentBody
        {
            LocationId = location.Id,
            ReasonCode = "Correction",
            Lines = [new StockController.QuantityLine { ProductId = product.Id, Quantity = 2m, Direction = "Increase" }],
        };

        var first = await controller.Adjust(body, $"\"{version}\"", "stock-adjustment-1", CancellationToken.None);
        var replay = await controller.Adjust(body, $"\"{version}\"", "stock-adjustment-1", CancellationToken.None);

        (first.Result as OkObjectResult)!.Value.Should().BeOfType<StockController.StockWriteResult<RecordStockAdjustmentResult>>();
        (replay.Result as OkObjectResult)!.Value.Should().BeOfType<StockController.StockWriteResult<RecordStockAdjustmentResult>>();
        sender.Verify(mock => mock.Send(It.IsAny<IRequest<RecordStockAdjustmentResult>>(), It.IsAny<CancellationToken>()), Times.Once);
        context.OperationIdentities.Count().Should().Be(1);
    }

    [Fact]
    public async Task Adjustment_rejects_a_stale_stock_version_before_sending_the_effect()
    {
        await using var context = _db.CreateContext();
        var location = new Location { Name = "Main" };
        var product = new Product { Name = "Rice", SellingPrice = 10m };
        context.AddRange(location, product);
        await context.SaveChangesAsync();
        var ledger = new StockLedger(context);
        await ledger.AppendAsync([new StockMovementRequest(MovementType.Adjustment, product.Id, location.Id, 8m)]);
        await context.SaveChangesAsync();
        var staleVersion = Convert.ToBase64String((await context.StockLevels.SingleAsync()).RowVersion!);
        var level = await context.StockLevels.SingleAsync();
        level.QtyOnHand = 9m;
        level.RowVersion = Guid.NewGuid().ToByteArray();
        await context.SaveChangesAsync();
        var sender = new Mock<ISender>();
        var access = new Mock<IPosAccess>();
        access.Setup(mock => mock.RequireAsync(Permission.ManageStock, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var controller = CreateController(sender.Object, context, access.Object);
        controller.Request.Headers["If-Match"] = $"\"{staleVersion}\"";
        var body = new StockController.AdjustmentBody
        {
            LocationId = location.Id,
            ReasonCode = "Correction",
            Lines = [new StockController.QuantityLine { ProductId = product.Id, Quantity = 2m, Direction = "Increase" }],
        };

        var act = () => controller.Adjust(body, $"\"{staleVersion}\"", "stale-stock-adjustment", CancellationToken.None);

        await act.Should().ThrowAsync<InventoryX.Application.Exceptions.StaleRecordVersionException>();
        sender.Verify(mock => mock.Send(It.IsAny<IRequest<RecordStockAdjustmentResult>>(), It.IsAny<CancellationToken>()), Times.Never);
        (await context.OperationIdentities.CountAsync()).Should().Be(0);
    }

    private StockController CreateController(ISender sender, InventoryX.Infrastructure.Data.AppDbContext context, IPosAccess access)
    {
        var controller = new StockController(sender, context, access, _db.TenantContext)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        return controller;
    }

    public void Dispose() => _db.Dispose();
}
