using InventoryX.Application.DTOs.Common;
using InventoryX.Application.DTOs.Purchasing;
using MediatR;

namespace InventoryX.Application.Queries.Requests.Purchasing;

public sealed record GetPurchaseOrderDetailQuery(Guid Id) : IRequest<PurchaseOrderDetailDto>;

public sealed record GetPurchaseOrderReceiptsQuery : PageRequest, IRequest<PagedResult<PurchasingRecordReferenceDto>>
{
    public Guid PurchaseOrderId { get; init; }
}

public sealed record GetGoodsReceiptDetailQuery(Guid Id) : IRequest<GoodsReceiptDetailDto>;

public sealed record GetSupplierInvoicesQuery : PageRequest, IRequest<PagedResult<SupplierInvoiceDetailDto>>
{
    public Guid? PurchaseOrderId { get; init; }
    public Guid? SupplierId { get; init; }
}

public sealed record GetSupplierInvoiceDetailQuery(Guid Id) : IRequest<SupplierInvoiceDetailDto>;

public sealed record GetLandedCostHistoryQuery : PageRequest, IRequest<PagedResult<LandedCostHistoryDto>>
{
    public Guid GoodsReceiptId { get; init; }
}
