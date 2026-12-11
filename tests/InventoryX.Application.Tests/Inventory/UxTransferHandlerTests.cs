using FluentAssertions;
using FluentValidation;
using InventoryX.Application.Commands.RequestHandlers.Inventory;
using InventoryX.Application.Commands.Requests.Inventory;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Queries.RequestHandlers.Inventory;
using InventoryX.Application.Queries.Requests.Inventory;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Common;
using InventoryX.Domain.Models.Inventory;
using InventoryX.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Tests.Inventory;

public sealed class UxTransferHandlerTests : IDisposable
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _productId = Guid.NewGuid();
    private readonly Guid _sourceId = Guid.NewGuid();
    private readonly Guid _destinationId = Guid.NewGuid();
    private readonly TestDb _db;

    public UxTransferHandlerTests() => _db = new TestDb(_tenantId);

    [Fact]
    public async Task Duplicate_receipt_line_ids_are_rejected_without_stock_effects()
    {
        await using var context = _db.CreateContext();
        context.Locations.AddRange(
            new Location { Id = _sourceId, TenantId = _tenantId, Name = "Source" },
            new Location { Id = _destinationId, TenantId = _tenantId, Name = "Destination" });
        await context.SaveChangesAsync();
        var ledger = new StockLedger(context);
        await ledger.AppendAsync([new(MovementType.Adjustment, _productId, _sourceId, 10m)]);
        await context.SaveChangesAsync();
        var transfer = await new CreateStockTransferCommandHandler(context).Handle(new CreateStockTransferCommand
        {
            FromLocationId = _sourceId,
            ToLocationId = _destinationId,
            Lines = [new TransferLineInput(_productId, 4m)],
        }, CancellationToken.None);
        await new DispatchStockTransferCommandHandler(context, ledger).Handle(
            new DispatchStockTransferCommand { TransferId = transfer.Id }, CancellationToken.None);
        var lineId = await context.StockTransferLines.Select(line => line.Id).SingleAsync();

        var act = () => new ReceiveStockTransferCommandHandler(context, ledger).Handle(new ReceiveStockTransferCommand
        {
            TransferId = transfer.Id,
            Lines = [new ReceiveTransferLineInput(lineId, 2m), new ReceiveTransferLineInput(lineId, 2m)],
            DiscrepancyReason = "Duplicate line check",
        }, CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>();
        (await context.StockLevels.CountAsync(level => level.LocationId == _destinationId)).Should().Be(0);
        (await context.StockTransfers.SingleAsync(row => row.Id == transfer.Id)).Status
            .Should().Be(StockTransferStatus.Dispatched);
    }

    [Fact]
    public async Task Legacy_receive_is_terminal_and_cannot_post_a_second_effect()
    {
        await using var context = _db.CreateContext();
        context.Locations.AddRange(
            new Location { Id = _sourceId, TenantId = _tenantId, Name = "Source" },
            new Location { Id = _destinationId, TenantId = _tenantId, Name = "Destination" });
        await context.SaveChangesAsync();
        var ledger = new StockLedger(context);
        await ledger.AppendAsync([new(MovementType.Adjustment, _productId, _sourceId, 10m)]);
        await context.SaveChangesAsync();
        var transfer = await new CreateStockTransferCommandHandler(context).Handle(new CreateStockTransferCommand
        {
            FromLocationId = _sourceId,
            ToLocationId = _destinationId,
            Lines = [new TransferLineInput(_productId, 4m)],
        }, CancellationToken.None);
        await new DispatchStockTransferCommandHandler(context, ledger).Handle(
            new DispatchStockTransferCommand { TransferId = transfer.Id }, CancellationToken.None);
        var lineId = await context.StockTransferLines.Select(line => line.Id).SingleAsync();
        var receiver = new ReceiveStockTransferCommandHandler(context, ledger);
        var receipt = new ReceiveStockTransferCommand
        {
            TransferId = transfer.Id,
            Lines = [new ReceiveTransferLineInput(lineId, 4m)],
        };
        await receiver.Handle(receipt, CancellationToken.None);

        var retry = () => receiver.Handle(receipt, CancellationToken.None);

        await retry.Should().ThrowAsync<ConflictException>();
        (await context.StockLevels.SingleAsync(level => level.LocationId == _destinationId)).QtyOnHand.Should().Be(4m);
    }

    [Fact]
    public async Task V2_partial_receipt_preserves_the_remaining_in_transit_quantity()
    {
        await using var context = _db.CreateContext();
        context.Locations.AddRange(
            new Location { Id = _sourceId, TenantId = _tenantId, Name = "Source" },
            new Location { Id = _destinationId, TenantId = _tenantId, Name = "Destination" });
        await context.SaveChangesAsync();
        var ledger = new StockLedger(context);
        await ledger.AppendAsync([new(MovementType.Adjustment, _productId, _sourceId, 10m)]);
        await context.SaveChangesAsync();
        _db.TenantContext.LocationScope = "*";
        var transfer = await new CreateIncrementalTransferCommandHandler(context, _db.TenantContext).Handle(
            new CreateIncrementalTransferCommand(_sourceId, _destinationId, [new TransferLineInput(_productId, 4m)], "create-transfer"),
            CancellationToken.None);
        var detail = await new GetTransferDetailQueryHandler(context, _db.TenantContext).Handle(
            new GetTransferDetailQuery(transfer.Id), CancellationToken.None);
        detail.ProtocolVersion.Should().Be("IncrementalV2");
        detail.Lines.Should().ContainSingle(line => line.QuantityDispatched == 4m && line.OutstandingQuantity == 4m);
        var list = await new GetIncrementalTransfersQueryHandler(context, _db.TenantContext).Handle(
            new GetIncrementalTransfersQuery { Page = 1, PageSize = 10 }, CancellationToken.None);
        list.Items.Should().ContainSingle(item => item.Id == transfer.Id && item.TotalOutstanding == 4m);
        var dispatchedResult = await new DispatchIncrementalTransferCommandHandler(context, ledger, _db.TenantContext).Handle(
            new DispatchIncrementalTransferCommand(transfer.Id, transfer.Version, "dispatch-transfer"), CancellationToken.None);
        var lineId = await context.StockTransferLines.Select(line => line.Id).SingleAsync();
        var legacyReceive = () => new ReceiveStockTransferCommandHandler(context, ledger).Handle(
            new ReceiveStockTransferCommand { TransferId = transfer.Id, Lines = [new ReceiveTransferLineInput(lineId, 4m)] },
            CancellationToken.None);
        await legacyReceive.Should().ThrowAsync<ConflictException>();
        var dispatch = await context.StockTransfers.SingleAsync(row => row.Id == transfer.Id);
        var receipt = new ReceiveIncrementalTransferCommand(transfer.Id,
            Convert.ToBase64String(dispatch.RowVersion!), "receive-1",
            [new IncrementalReceiptLineInput(lineId, 2m)], false, null);
        context.OperationIdentities.Add(new OperationIdentity
        {
            TenantId = _tenantId,
            ActorId = _db.TenantContext.UserId!,
            OperationKind = receipt.OperationKind,
            Key = receipt.IdempotencyKey,
            PayloadHash = receipt.PayloadHash,
            State = OperationIdentityState.InProgress,
        });
        await context.SaveChangesAsync();
        var receiver = new ReceiveIncrementalTransferCommandHandler(context, ledger, _db.TenantContext);
        var partial = await receiver.Handle(receipt, CancellationToken.None);

        var savedTransfer = await context.StockTransfers.Include(row => row.Lines).SingleAsync(row => row.Id == transfer.Id);
        savedTransfer.Status.Should().Be(StockTransferStatus.Dispatched);
        savedTransfer.Lines.Single().CumulativeQtyReceived.Should().Be(2m);
        (await context.StockLevels.SingleAsync(level => level.LocationId == _sourceId)).QtyInTransit.Should().Be(2m);
        (await context.StockLevels.SingleAsync(level => level.LocationId == _destinationId)).QtyOnHand.Should().Be(2m);
        (await context.StockTransferReceipts.CountAsync(row => row.StockTransferId == transfer.Id)).Should().Be(1);

        var staleReceipt = new ReceiveIncrementalTransferCommand(transfer.Id, dispatchedResult.Version, "stale-receipt",
            [new IncrementalReceiptLineInput(lineId, 1m)], false, null);
        var staleWrite = () => receiver.Handle(staleReceipt, CancellationToken.None);
        await staleWrite.Should().ThrowAsync<StaleRecordVersionException>();
        (await context.StockTransferReceipts.CountAsync(row => row.StockTransferId == transfer.Id)).Should().Be(1);
        (await context.StockLevels.SingleAsync(level => level.LocationId == _destinationId)).QtyOnHand.Should().Be(2m);

        var finalReceipt = new ReceiveIncrementalTransferCommand(transfer.Id, partial.Version, "receive-2",
            [new IncrementalReceiptLineInput(lineId, 2m)], true, null);
        context.OperationIdentities.Add(new OperationIdentity
        {
            TenantId = _tenantId,
            ActorId = _db.TenantContext.UserId!,
            OperationKind = finalReceipt.OperationKind,
            Key = finalReceipt.IdempotencyKey,
            PayloadHash = finalReceipt.PayloadHash,
            State = OperationIdentityState.InProgress,
        });
        await context.SaveChangesAsync();
        var completed = await receiver.Handle(finalReceipt, CancellationToken.None);
        completed.Status.Should().Be(StockTransferStatus.Received.ToString());
        completed.FinalShortage.Should().BeFalse();
        (await context.StockLevels.SingleAsync(level => level.LocationId == _sourceId)).QtyInTransit.Should().Be(0m);
        (await context.StockLevels.SingleAsync(level => level.LocationId == _destinationId)).QtyOnHand.Should().Be(4m);
        (await context.StockTransferReceipts.CountAsync(row => row.StockTransferId == transfer.Id)).Should().Be(2);
    }

    [Fact]
    public async Task V2_create_rejects_a_destination_outside_the_users_location_scope()
    {
        await using var context = _db.CreateContext();
        _db.TenantContext.LocationScope = _sourceId.ToString("D");
        var command = new CreateIncrementalTransferCommand(_sourceId, _destinationId,
            [new TransferLineInput(_productId, 1m)], "out-of-scope");

        var act = () => new CreateIncrementalTransferCommandHandler(context, _db.TenantContext)
            .Handle(command, CancellationToken.None);

        await act.Should().ThrowAsync<NotFoundException>();
        (await context.StockTransfers.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task V2_receipt_rejects_duplicate_and_over_outstanding_lines_before_effects()
    {
        await using var context = _db.CreateContext();
        context.Locations.AddRange(
            new Location { Id = _sourceId, TenantId = _tenantId, Name = "Source" },
            new Location { Id = _destinationId, TenantId = _tenantId, Name = "Destination" });
        await context.SaveChangesAsync();
        _db.TenantContext.LocationScope = "*";
        var ledger = new StockLedger(context);
        await ledger.AppendAsync([new(MovementType.Adjustment, _productId, _sourceId, 8m)]);
        await context.SaveChangesAsync();
        var transfer = await new CreateIncrementalTransferCommandHandler(context, _db.TenantContext).Handle(
            new CreateIncrementalTransferCommand(_sourceId, _destinationId, [new TransferLineInput(_productId, 4m)], "create-bounds"),
            CancellationToken.None);
        var dispatched = await new DispatchIncrementalTransferCommandHandler(context, ledger, _db.TenantContext).Handle(
            new DispatchIncrementalTransferCommand(transfer.Id, transfer.Version, "dispatch-bounds"), CancellationToken.None);
        var lineId = await context.StockTransferLines.Select(line => line.Id).SingleAsync();
        var receiver = new ReceiveIncrementalTransferCommandHandler(context, ledger, _db.TenantContext);

        var duplicate = () => receiver.Handle(new ReceiveIncrementalTransferCommand(transfer.Id, dispatched.Version,
            "duplicate-lines", [new(lineId, 1m), new(lineId, 1m)], false, null), CancellationToken.None);
        await duplicate.Should().ThrowAsync<ValidationException>();
        var overOutstanding = () => receiver.Handle(new ReceiveIncrementalTransferCommand(transfer.Id, dispatched.Version,
            "over-outstanding", [new(lineId, 5m)], false, null), CancellationToken.None);
        await overOutstanding.Should().ThrowAsync<ValidationException>();

        (await context.StockMovements.CountAsync(movement => movement.CorrelationId == transfer.Id)).Should().Be(1);
        (await context.StockTransferReceipts.CountAsync()).Should().Be(0);
        (await context.StockLevels.CountAsync(level => level.LocationId == _destinationId)).Should().Be(0);
    }

    [Fact]
    public async Task V2_final_shortage_closes_transit_and_projects_zero_outstanding()
    {
        await using var context = _db.CreateContext();
        context.Locations.AddRange(
            new Location { Id = _sourceId, TenantId = _tenantId, Name = "Source" },
            new Location { Id = _destinationId, TenantId = _tenantId, Name = "Destination" });
        await context.SaveChangesAsync();
        _db.TenantContext.LocationScope = "*";
        var ledger = new StockLedger(context);
        await ledger.AppendAsync([new(MovementType.Adjustment, _productId, _sourceId, 8m)]);
        await context.SaveChangesAsync();
        var transfer = await new CreateIncrementalTransferCommandHandler(context, _db.TenantContext).Handle(
            new CreateIncrementalTransferCommand(_sourceId, _destinationId, [new TransferLineInput(_productId, 4m)], "create-final-shortage"),
            CancellationToken.None);
        var dispatched = await new DispatchIncrementalTransferCommandHandler(context, ledger, _db.TenantContext).Handle(
            new DispatchIncrementalTransferCommand(transfer.Id, transfer.Version, "dispatch-final-shortage"), CancellationToken.None);
        var lineId = await context.StockTransferLines.Select(line => line.Id).SingleAsync();
        var receipt = new ReceiveIncrementalTransferCommand(transfer.Id, dispatched.Version, "final-shortage",
            [new IncrementalReceiptLineInput(lineId, 3m)], true, "One unit was lost in transit");
        context.OperationIdentities.Add(new OperationIdentity
        {
            TenantId = _tenantId,
            ActorId = _db.TenantContext.UserId!,
            OperationKind = receipt.OperationKind,
            Key = receipt.IdempotencyKey,
            PayloadHash = receipt.PayloadHash,
            State = OperationIdentityState.InProgress,
        });
        await context.SaveChangesAsync();

        var result = await new ReceiveIncrementalTransferCommandHandler(context, ledger, _db.TenantContext)
            .Handle(receipt, CancellationToken.None);

        result.Status.Should().Be(StockTransferStatus.ReceivedWithDiscrepancy.ToString());
        result.FinalShortage.Should().BeTrue();
        (await context.StockLevels.SingleAsync(level => level.LocationId == _sourceId)).QtyInTransit.Should().Be(0m);
        (await context.StockLevels.SingleAsync(level => level.LocationId == _destinationId)).QtyOnHand.Should().Be(3m);
        var detail = await new GetTransferDetailQueryHandler(context, _db.TenantContext)
            .Handle(new GetTransferDetailQuery(transfer.Id), CancellationToken.None);
        detail.FinalShortage.Should().BeTrue();
        detail.Lines.Single().CumulativeQuantityReceived.Should().Be(3m);
        detail.Lines.Single().OutstandingQuantity.Should().Be(0m);
        var receipts = await new GetTransferReceiptsQueryHandler(context, _db.TenantContext)
            .Handle(new GetTransferReceiptsQuery(transfer.Id) { Page = 1, PageSize = 10 }, CancellationToken.None);
        receipts.Items.Single().FinalShortage.Should().BeTrue();
        receipts.Items.Single().Lines.Single().OutstandingQuantityAfter.Should().Be(0m);
    }

    public void Dispose() => _db.Dispose();
}
