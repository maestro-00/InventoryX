using InventoryX.Application.DTOs.Common;
using MediatR;

namespace InventoryX.Application.Queries.Requests.Inventory;

public sealed record IncrementalTransferLineDto(Guid Id, Guid ProductId, Guid? VariantId, Guid? BatchId,
    decimal QuantityDispatched, decimal CumulativeQuantityReceived, decimal OutstandingQuantity);
public sealed record IncrementalTransferDetailDto(Guid Id, Guid FromLocationId, Guid ToLocationId, string Status,
    string ProtocolVersion, string Version, string? DiscrepancyReason, bool FinalShortage, bool LegacySummary, DateTime CreatedAt,
    IReadOnlyList<IncrementalTransferLineDto> Lines);
public sealed record IncrementalTransferSummaryDto(Guid Id, Guid FromLocationId, Guid ToLocationId,
    string Status, string ProtocolVersion, string Version, bool FinalShortage, DateTime CreatedAt, int LineCount,
    decimal TotalDispatched, decimal TotalReceived, decimal TotalOutstanding);
public sealed record IncrementalReceiptLineDto(Guid TransferLineId, Guid ProductId, Guid? VariantId, Guid? BatchId,
    decimal QuantityReceived, decimal OutstandingQuantityAfter, string? DiscrepancyReason);
public sealed record IncrementalReceiptDto(Guid Id, Guid OperationId, string ClientOperationId, DateTime ReceivedAt,
    string? ReceivedBy, string? DiscrepancyReason, bool IsFinal, bool FinalShortage,
    string ExpectedTransferVersion, string ResultingTransferVersion, IReadOnlyList<IncrementalReceiptLineDto> Lines);

public sealed record GetIncrementalTransfersQuery : PageRequest, IRequest<PagedResult<IncrementalTransferSummaryDto>>
{
    public string? Status { get; init; }
}
public sealed record GetTransferDetailQuery(Guid TransferId) : IRequest<IncrementalTransferDetailDto>;
public sealed record GetTransferReceiptsQuery(Guid TransferId) : PageRequest, IRequest<PagedResult<IncrementalReceiptDto>>;
