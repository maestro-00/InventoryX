using InventoryX.Application.DTOs.Common;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Queries.Requests.Inventory;
using InventoryX.Application.Repository;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Inventory;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Queries.RequestHandlers.Inventory;

internal static class IncrementalTransferProjection
{
    public static string Version(StockTransfer transfer) => Convert.ToBase64String(transfer.RowVersion ?? []);
    public static IQueryable<StockTransfer> V2(IAppDbContext context) => context.StockTransfers
        .Where(transfer => transfer.ProtocolVersion == StockTransferProtocolVersion.IncrementalV2);
    public static async Task<StockTransfer> LoadAsync(IAppDbContext context, Guid id, CancellationToken ct) =>
        await V2(context).AsNoTracking().Include(transfer => transfer.Lines)
            .SingleOrDefaultAsync(transfer => transfer.Id == id, ct)
        ?? throw new NotFoundException("Stock transfer not found.");

    public static Guid[]? AllowedLocations(ITenantContext tenant) => tenant.LocationScope == "*" ? null :
        (tenant.LocationScope ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => Guid.TryParse(value, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToArray();

    public static bool Allows(ITenantContext tenant, StockTransfer transfer)
    {
        var ids = AllowedLocations(tenant);
        return ids is null || ids.Contains(transfer.FromLocationId) || ids.Contains(transfer.ToLocationId);
    }
}

public sealed class GetTransferDetailQueryHandler(IAppDbContext context, ITenantContext tenant)
    : IRequestHandler<GetTransferDetailQuery, IncrementalTransferDetailDto>
{
    public async Task<IncrementalTransferDetailDto> Handle(GetTransferDetailQuery request, CancellationToken ct)
    {
        var transfer = await IncrementalTransferProjection.LoadAsync(context, request.TransferId, ct);
        if (!IncrementalTransferProjection.Allows(tenant, transfer)) throw new NotFoundException("Stock transfer not found.");
        return new IncrementalTransferDetailDto(transfer.Id, transfer.FromLocationId, transfer.ToLocationId,
            transfer.Status.ToString(), transfer.ProtocolVersion.ToString(), IncrementalTransferProjection.Version(transfer),
            transfer.DiscrepancyReason, transfer.FinalShortage,
            transfer.LegacySummary, transfer.CreatedAt, transfer.Lines.OrderBy(line => line.CreatedAt).Select(line =>
                new IncrementalTransferLineDto(line.Id, line.ProductId, line.VariantId, line.BatchId,
                    line.QtyDispatched, line.CumulativeQtyReceived,
                    transfer.FinalizedAt.HasValue ? 0m : line.OutstandingQuantity)).ToList());
    }
}

public sealed class GetIncrementalTransfersQueryHandler(IAppDbContext context, ITenantContext tenant)
    : IRequestHandler<GetIncrementalTransfersQuery, PagedResult<IncrementalTransferSummaryDto>>
{
    public async Task<PagedResult<IncrementalTransferSummaryDto>> Handle(GetIncrementalTransfersQuery request, CancellationToken ct)
    {
        var query = IncrementalTransferProjection.V2(context).AsNoTracking();
        var locations = IncrementalTransferProjection.AllowedLocations(tenant);
        if (locations is not null)
            query = query.Where(transfer => locations.Contains(transfer.FromLocationId) || locations.Contains(transfer.ToLocationId));
        if (!string.IsNullOrWhiteSpace(request.Status) &&
            !Enum.TryParse<StockTransferStatus>(request.Status, true, out _))
            throw new FluentValidation.ValidationException("Unknown transfer status.");
        if (Enum.TryParse<StockTransferStatus>(request.Status, true, out var status))
            query = query.Where(transfer => transfer.Status == status);
        var total = await query.LongCountAsync(ct);
        var transfers = await query.Include(transfer => transfer.Lines)
            .OrderByDescending(transfer => transfer.CreatedAt).ThenBy(transfer => transfer.Id)
            .Skip(request.Skip).Take(request.PageSize).ToListAsync(ct);
        var rows = transfers.Select(transfer => new IncrementalTransferSummaryDto(transfer.Id,
            transfer.FromLocationId, transfer.ToLocationId, transfer.Status.ToString(),
            transfer.ProtocolVersion.ToString(), IncrementalTransferProjection.Version(transfer), transfer.FinalShortage, transfer.CreatedAt,
            transfer.Lines.Count, transfer.Lines.Sum(line => line.QtyDispatched),
            transfer.Lines.Sum(line => line.CumulativeQtyReceived),
            transfer.FinalizedAt.HasValue ? 0m : transfer.Lines.Sum(line => line.OutstandingQuantity))).ToList();
        return PagedResult<IncrementalTransferSummaryDto>.Create(rows, request.Page, request.PageSize, total);
    }
}

public sealed class GetTransferReceiptsQueryHandler(IAppDbContext context, ITenantContext tenant)
    : IRequestHandler<GetTransferReceiptsQuery, PagedResult<IncrementalReceiptDto>>
{
    public async Task<PagedResult<IncrementalReceiptDto>> Handle(GetTransferReceiptsQuery request, CancellationToken ct)
    {
        var allowedLocations = IncrementalTransferProjection.AllowedLocations(tenant);
        if (!await IncrementalTransferProjection.V2(context).AnyAsync(transfer => transfer.Id == request.TransferId &&
                (allowedLocations == null || allowedLocations.Contains(transfer.FromLocationId) ||
                 allowedLocations.Contains(transfer.ToLocationId)), ct))
            throw new NotFoundException("Stock transfer not found.");
        var query = context.StockTransferReceipts.AsNoTracking()
            .Where(receipt => receipt.StockTransferId == request.TransferId);
        var total = await query.LongCountAsync(ct);
        var receipts = await query.Include(receipt => receipt.Lines)
            .OrderByDescending(receipt => receipt.ReceivedAt).ThenBy(receipt => receipt.Id)
            .Skip(request.Skip).Take(request.PageSize).ToListAsync(ct);
        var rows = receipts.Select(receipt => new IncrementalReceiptDto(receipt.Id, receipt.OperationId,
            receipt.ClientOperationId, receipt.ReceivedAt, receipt.ReceivedBy, receipt.DiscrepancyReason,
            receipt.IsFinal, receipt.FinalShortage, receipt.ExpectedTransferVersion, receipt.ResultingTransferVersion,
            receipt.Lines.Select(line => new IncrementalReceiptLineDto(line.StockTransferLineId, line.ProductId,
                line.VariantId, line.BatchId, line.QuantityReceived, line.OutstandingQuantityAfter,
                line.DiscrepancyReason)).ToList())).ToList();
        return PagedResult<IncrementalReceiptDto>.Create(rows, request.Page, request.PageSize, total);
    }
}
