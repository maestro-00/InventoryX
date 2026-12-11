using InventoryX.Application.DTOs.Common;
using InventoryX.Application.DTOs.Inventory;
using MediatR;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace InventoryX.Application.Queries.Requests.Inventory;

public sealed record GetStockCountsQuery : PageRequest, IRequest<PagedResult<StockCountSummaryDto>>
{
    public Guid? LocationId { get; init; }
    public string? Status { get; init; }
}

public sealed record GetStockCountDetailQuery(Guid CountId) : IRequest<StockCountDetailDto>;

public sealed record GetStockCountLinesQuery : PageRequest, IRequest<PagedResult<StockCountLineDto>>
{
    [BindNever]
    public Guid CountId { get; init; }
    public string? Search { get; init; }
    public string? Barcode { get; init; }
}
