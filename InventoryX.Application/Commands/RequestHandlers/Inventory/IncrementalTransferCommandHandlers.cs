using InventoryX.Application.Commands.Requests.Inventory;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Repository;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Inventory;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Commands.RequestHandlers.Inventory;

internal static class IncrementalTransferPolicy
{
    public static void RequireLocation(ITenantContext tenant, Guid locationId)
    {
        if (tenant.LocationScope == "*") return;
        var allowed = (tenant.LocationScope ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!allowed.Contains(locationId.ToString("D"), StringComparer.OrdinalIgnoreCase))
            throw new NotFoundException("Stock transfer not found.");
    }

    public static string Version(StockTransfer transfer) => Convert.ToBase64String(transfer.RowVersion ?? []);

    public static void EnsureVersion(StockTransfer transfer, string expected)
    {
        if (string.IsNullOrWhiteSpace(expected) || !string.Equals(Version(transfer), expected.Trim('"'), StringComparison.Ordinal))
            throw new StaleRecordVersionException();
    }

    public static async Task<StockTransfer> LoadAsync(IAppDbContext context, Guid id, CancellationToken ct) =>
        await context.StockTransfers.Include(x => x.Lines).SingleOrDefaultAsync(x => x.Id == id, ct)
        ?? throw new NotFoundException("Stock transfer not found.");

    public static void Advance(StockTransfer transfer) => transfer.AdvanceVersion();
}

public sealed class CreateIncrementalTransferCommandHandler(IAppDbContext context, ITenantContext tenant)
    : IRequestHandler<CreateIncrementalTransferCommand, CreateIncrementalTransferResult>
{
    public async Task<CreateIncrementalTransferResult> Handle(CreateIncrementalTransferCommand request, CancellationToken ct)
    {
        if (request.FromLocationId == request.ToLocationId || request.Lines.Count == 0 ||
            request.Lines.Any(line => line.Quantity <= 0) || request.Lines
                .GroupBy(line => (line.ProductId, line.VariantId, line.BatchId)).Any(group => group.Count() > 1))
            throw new FluentValidation.ValidationException("Transfers require distinct locations, unique item lines, and positive quantities.");
        IncrementalTransferPolicy.RequireLocation(tenant, request.FromLocationId);
        IncrementalTransferPolicy.RequireLocation(tenant, request.ToLocationId);
        var locations = await context.Locations.CountAsync(location =>
            (location.Id == request.FromLocationId || location.Id == request.ToLocationId) && !location.IsDeleted, ct);
        if (locations != 2) throw new NotFoundException("Transfer location not found.");

        var transfer = new StockTransfer
        {
            FromLocationId = request.FromLocationId,
            ToLocationId = request.ToLocationId,
            ProtocolVersion = StockTransferProtocolVersion.IncrementalV2,
            Lines = request.Lines.Select(line => new StockTransferLine
            {
                ProductId = line.ProductId,
                VariantId = line.VariantId,
                BatchId = line.BatchId,
                QtyDispatched = line.Quantity,
            }).ToList(),
        };
        context.StockTransfers.Add(transfer);
        await context.SaveChangesAsync(ct);
        return new CreateIncrementalTransferResult(transfer.Id, IncrementalTransferPolicy.Version(transfer), transfer.Status.ToString());
    }
}

public sealed class DispatchIncrementalTransferCommandHandler(IAppDbContext context, IStockLedger ledger, ITenantContext tenant)
    : IRequestHandler<DispatchIncrementalTransferCommand, IncrementalTransferResult>
{
    public async Task<IncrementalTransferResult> Handle(DispatchIncrementalTransferCommand request, CancellationToken ct)
    {
        var transfer = await IncrementalTransferPolicy.LoadAsync(context, request.TransferId, ct);
        IncrementalTransferPolicy.RequireLocation(tenant, transfer.FromLocationId);
        IncrementalTransferPolicy.RequireLocation(tenant, transfer.ToLocationId);
        IncrementalTransferPolicy.EnsureVersion(transfer, request.ExpectedVersion);
        if (transfer.ProtocolVersion != StockTransferProtocolVersion.IncrementalV2 || transfer.Status != StockTransferStatus.Draft)
            throw new ConflictException("Only a v2 draft transfer can be dispatched.");

        await ledger.AppendAsync(transfer.Lines.Select(line => new StockMovementRequest(MovementType.TransferOut,
            line.ProductId, transfer.FromLocationId, -line.QtyDispatched, line.VariantId, line.BatchId,
            CorrelationId: transfer.Id)).ToList(), ct);
        foreach (var line in transfer.Lines)
        {
            var level = await context.StockLevels.SingleAsync(stock => stock.ProductId == line.ProductId &&
                stock.VariantId == line.VariantId && stock.BatchId == line.BatchId && stock.LocationId == transfer.FromLocationId, ct);
            level.QtyInTransit += line.QtyDispatched;
        }
        transfer.Status = StockTransferStatus.Dispatched;
        IncrementalTransferPolicy.Advance(transfer);
        await context.SaveChangesAsync(ct);
        return new IncrementalTransferResult(transfer.Id, IncrementalTransferPolicy.Version(transfer), transfer.Status.ToString(), false);
    }
}

public sealed class CancelIncrementalTransferCommandHandler(IAppDbContext context, ITenantContext tenant)
    : IRequestHandler<CancelIncrementalTransferCommand, IncrementalTransferResult>
{
    public async Task<IncrementalTransferResult> Handle(CancelIncrementalTransferCommand request, CancellationToken ct)
    {
        var transfer = await IncrementalTransferPolicy.LoadAsync(context, request.TransferId, ct);
        IncrementalTransferPolicy.RequireLocation(tenant, transfer.FromLocationId);
        IncrementalTransferPolicy.RequireLocation(tenant, transfer.ToLocationId);
        IncrementalTransferPolicy.EnsureVersion(transfer, request.ExpectedVersion);
        if (transfer.ProtocolVersion != StockTransferProtocolVersion.IncrementalV2 || transfer.Status != StockTransferStatus.Draft)
            throw new ConflictException("Only a v2 draft transfer can be cancelled.");
        transfer.Status = StockTransferStatus.Cancelled;
        IncrementalTransferPolicy.Advance(transfer);
        await context.SaveChangesAsync(ct);
        return new IncrementalTransferResult(transfer.Id, IncrementalTransferPolicy.Version(transfer), transfer.Status.ToString(), false);
    }
}

public sealed class ReceiveIncrementalTransferCommandHandler(IAppDbContext context, IStockLedger ledger, ITenantContext tenant)
    : IRequestHandler<ReceiveIncrementalTransferCommand, IncrementalTransferResult>
{
    public async Task<IncrementalTransferResult> Handle(ReceiveIncrementalTransferCommand request, CancellationToken ct)
    {
        var transfer = await IncrementalTransferPolicy.LoadAsync(context, request.TransferId, ct);
        IncrementalTransferPolicy.RequireLocation(tenant, transfer.FromLocationId);
        IncrementalTransferPolicy.RequireLocation(tenant, transfer.ToLocationId);
        IncrementalTransferPolicy.EnsureVersion(transfer, request.ExpectedVersion);
        if (transfer.ProtocolVersion != StockTransferProtocolVersion.IncrementalV2 || transfer.Status != StockTransferStatus.Dispatched)
            throw new ConflictException("Only a dispatched v2 transfer can receive quantities.");
        if (request.Lines.Count == 0 || request.Lines.Select(line => line.LineId).Distinct().Count() != request.Lines.Count)
            throw new FluentValidation.ValidationException("A receipt needs unique transfer line identifiers.");

        var byId = transfer.Lines.ToDictionary(line => line.Id);
        foreach (var input in request.Lines)
        {
            if (!byId.TryGetValue(input.LineId, out var line)) throw new NotFoundException("Transfer line not found.");
            if (input.QuantityReceived < 0 || input.QuantityReceived > line.OutstandingQuantity)
                throw new FluentValidation.ValidationException("Received quantity must be between zero and the outstanding quantity.");
        }
        var received = request.Lines.ToDictionary(input => input.LineId);
        var hasShortage = transfer.Lines.Any(line =>
            line.OutstandingQuantity - (received.TryGetValue(line.Id, out var input) ? input.QuantityReceived : 0m) > 0m);
        if (request.IsFinal && hasShortage && string.IsNullOrWhiteSpace(request.DiscrepancyReason))
            throw new FluentValidation.ValidationException("A final shortage requires a discrepancy reason.");

        var operation = await context.OperationIdentities.SingleOrDefaultAsync(identity =>
            identity.ActorId == tenant.UserId && identity.OperationKind == "inventory.transfer.receive.v2" &&
            identity.Key == request.IdempotencyKey, ct)
            ?? throw new InvalidOperationException("The guarded receipt operation identity was not created.");
        var receiptLines = new List<StockTransferReceiptLine>();
        var movements = new List<StockMovementRequest>();
        foreach (var line in transfer.Lines)
        {
            received.TryGetValue(line.Id, out var input);
            var quantity = input?.QuantityReceived ?? 0m;
            var outstandingAfter = line.OutstandingQuantity - quantity;
            var reason = input?.DiscrepancyReason?.Trim();
            if (quantity > 0)
                movements.Add(new StockMovementRequest(MovementType.TransferIn, line.ProductId, transfer.ToLocationId,
                    quantity, line.VariantId, line.BatchId, CorrelationId: operation.Id, AllowNegative: true));
            line.CumulativeQtyReceived += quantity;
            if (request.IsFinal && outstandingAfter > 0)
            {
                var source = await context.StockLevels.SingleAsync(stock => stock.ProductId == line.ProductId &&
                    stock.VariantId == line.VariantId && stock.BatchId == line.BatchId && stock.LocationId == transfer.FromLocationId, ct);
                source.QtyInTransit -= outstandingAfter;
            }
            if (quantity > 0 || (request.IsFinal && outstandingAfter > 0))
                receiptLines.Add(new StockTransferReceiptLine(line.Id, line.ProductId, line.VariantId, line.BatchId,
                    quantity, request.IsFinal ? 0m : outstandingAfter,
                    string.IsNullOrWhiteSpace(reason) ? (request.IsFinal && outstandingAfter > 0 ? request.DiscrepancyReason?.Trim() : null) : reason));
        }
        if (movements.Count > 0) await ledger.AppendAsync(movements, ct);
        foreach (var line in transfer.Lines)
        {
            received.TryGetValue(line.Id, out var input);
            var quantity = input?.QuantityReceived ?? 0m;
            if (quantity <= 0) continue;
            var source = await context.StockLevels.SingleAsync(stock => stock.ProductId == line.ProductId &&
                stock.VariantId == line.VariantId && stock.BatchId == line.BatchId && stock.LocationId == transfer.FromLocationId, ct);
            source.QtyInTransit -= quantity;
        }

        var nextVersion = Convert.ToBase64String(Guid.NewGuid().ToByteArray());
        var shortage = request.IsFinal && hasShortage;
        context.StockTransferReceipts.Add(new StockTransferReceipt(transfer.Id, operation.Id, request.IdempotencyKey,
            tenant.UserId, request.DiscrepancyReason?.Trim(), request.IsFinal, shortage,
            request.ExpectedVersion.Trim('"'), nextVersion, null, receiptLines));
        if (request.IsFinal)
        {
            transfer.Status = shortage ? StockTransferStatus.ReceivedWithDiscrepancy : StockTransferStatus.Received;
            transfer.FinalShortage = shortage;
            transfer.FinalizedAt = DateTime.UtcNow;
        }
        transfer.DiscrepancyReason = hasShortage ? request.DiscrepancyReason?.Trim() : null;
        transfer.RowVersion = Convert.FromBase64String(nextVersion);
        transfer.UpdatedAt = DateTime.UtcNow;
        await context.SaveChangesAsync(ct);
        return new IncrementalTransferResult(transfer.Id, IncrementalTransferPolicy.Version(transfer), transfer.Status.ToString(), transfer.FinalShortage);
    }
}
