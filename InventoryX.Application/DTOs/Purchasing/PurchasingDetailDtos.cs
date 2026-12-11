namespace InventoryX.Application.DTOs.Purchasing;

public sealed record PurchaseOrderDetailLineDto(
    Guid Id, Guid ProductId, Guid? VariantId, string Description,
    decimal OrderedQty, decimal ReceivedQty, decimal DamagedQty, decimal OutstandingQty, decimal UnitCost, decimal LineTotal);

public sealed record PurchasingRecordReferenceDto(Guid Id, string Number, DateTime OccurredAt, string Status);

public sealed record PurchaseOrderDetailDto(
    Guid Id, Guid SupplierId, string SupplierName, Guid DeliverToLocationId, string LocationName,
    string Status, string Origin, Guid? OriginReferenceId, DateTime? RequiredBy, string? Notes,
    decimal Total, string Version, IReadOnlyList<PurchaseOrderDetailLineDto> Lines,
    IReadOnlyList<string> History, IReadOnlyList<string> AllowedActions,
    IReadOnlyList<PurchasingRecordReferenceDto> Receipts, IReadOnlyList<PurchasingRecordReferenceDto> Invoices);

public sealed record GoodsReceiptDetailLineDto(
    Guid Id, Guid PurchaseOrderLineId, Guid ProductId, string ProductName, Guid? VariantId,
    Guid? BatchId, string? BatchNumber, DateTime? ExpiresAt,
    decimal ReceivedQty, decimal DamagedQty, decimal AcceptedQty, decimal UnitCost);

public sealed record GoodsReceiptDetailDto(
    Guid Id, string ReceiptNumber, Guid PurchaseOrderId, string PurchaseOrderNumber,
    Guid SupplierId, string SupplierName, Guid LocationId, string LocationName,
    DateTime ReceivedAt, string? ReceivedBy, string? Notes, string Version,
    IReadOnlyList<GoodsReceiptDetailLineDto> Lines,
    IReadOnlyList<PurchasingRecordReferenceDto> Invoices);

public sealed record SupplierInvoiceDetailLineDto(
    Guid Id, Guid ProductId, string ProductName, Guid? VariantId, decimal Quantity,
    decimal UnitPrice, decimal? OrderedUnitCost, decimal VarianceAmount, bool HasVariance);

public sealed record SupplierInvoiceDetailDto(
    Guid Id, Guid SupplierId, string SupplierName, Guid? PurchaseOrderId,
    string? PurchaseOrderNumber, string InvoiceNumber, DateTime InvoiceDate,
    decimal TotalAmount, bool HasPriceVariance, string? Notes, string Version,
    IReadOnlyList<SupplierInvoiceDetailLineDto> Lines);

public sealed record LandedCostHistoryLineDto(
    Guid Id, Guid GoodsReceiptLineId, Guid ProductId, decimal AllocatedAmount,
    decimal UnitCostBefore, decimal UnitCostAfter);

public sealed record LandedCostHistoryDto(
    Guid Id, Guid GoodsReceiptId, string CostType, decimal TotalAmount,
    string? Notes, string? AllocatedBy, DateTime AllocatedAt, string Version,
    IReadOnlyList<LandedCostHistoryLineDto> Lines);
