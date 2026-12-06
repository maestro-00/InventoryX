using InventoryX.Application.DTOs.Common;
using InventoryX.Application.DTOs.Purchasing;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Queries.Requests.Purchasing;
using InventoryX.Application.Repository;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Purchasing;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Queries.RequestHandlers.Purchasing;

internal static class PurchasingQueryAccess
{
    public static void RequireLocation(ITenantContext tenant, Guid locationId)
    {
        if (tenant.LocationScope == "*") return;
        var allowed = (tenant.LocationScope ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!allowed.Contains(locationId.ToString("D"), StringComparer.OrdinalIgnoreCase))
            throw new CustomException("You do not have access to this purchasing location.", 403);
    }

    public static IQueryable<PurchaseOrder> ScopedOrders(IQueryable<PurchaseOrder> query, ITenantContext tenant)
    {
        if (tenant.LocationScope == "*") return query;
        var ids = (tenant.LocationScope ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => Guid.TryParse(value, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToArray();
        return query.Where(order => ids.Contains(order.DeliverToLocationId));
    }
}

public sealed class GetPurchaseOrderDetailQueryHandler(IAppDbContext context, ITenantContext tenant)
    : IRequestHandler<GetPurchaseOrderDetailQuery, PurchaseOrderDetailDto>
{
    public async Task<PurchaseOrderDetailDto> Handle(GetPurchaseOrderDetailQuery request, CancellationToken ct)
    {
        var order = await context.PurchaseOrders.AsNoTracking().Include(item => item.Supplier).Include(item => item.Lines)
            .SingleOrDefaultAsync(item => item.Id == request.Id, ct)
            ?? throw new NotFoundException("Purchase order not found.");
        PurchasingQueryAccess.RequireLocation(tenant, order.DeliverToLocationId);
        var location = await context.Locations.AsNoTracking().Where(item => item.Id == order.DeliverToLocationId)
            .Select(item => item.Name).SingleOrDefaultAsync(ct) ?? "Unknown location";
        var receipts = await context.GoodsReceipts.AsNoTracking().Where(item => item.PurchaseOrderId == order.Id)
            .OrderByDescending(item => item.ReceivedAt)
            .Select(item => new PurchasingRecordReferenceDto(item.Id, item.ReceiptNumber, item.ReceivedAt, "Recorded"))
            .ToListAsync(ct);
        var invoices = await context.SupplierInvoices.AsNoTracking().Where(item => item.PurchaseOrderId == order.Id)
            .OrderByDescending(item => item.InvoiceDate)
            .Select(item => new PurchasingRecordReferenceDto(item.Id, item.InvoiceNumber, item.InvoiceDate, item.HasPriceVariance ? "PriceVariance" : "Recorded"))
            .ToListAsync(ct);
        var history = new List<string> { $"Created {order.CreatedAt:O}" };
        if (order.ApprovedAt is not null) history.Add($"Approved {order.ApprovedAt:O}");
        if (order.SentAt is not null) history.Add($"Sent {order.SentAt:O}");
        if (order.ClosedAt is not null) history.Add($"Closed {order.ClosedAt:O}");
        if (!string.IsNullOrWhiteSpace(order.ClosedShortReason)) history.Add($"Closed short: {order.ClosedShortReason}");
        if (!string.IsNullOrWhiteSpace(order.CancellationReason)) history.Add($"Cancelled: {order.CancellationReason}");

        return new PurchaseOrderDetailDto(order.Id, order.SupplierId, order.Supplier?.Name ?? "Unknown supplier",
            order.DeliverToLocationId, location, order.Status.ToString(), order.Origin.ToString(), order.OriginReferenceId,
            order.RequiredBy, order.Notes, order.Total, Convert.ToBase64String(order.RowVersion ?? []),
            order.Lines.OrderBy(line => line.CreatedAt).Select(line => new PurchaseOrderDetailLineDto(
                line.Id, line.ProductId, line.VariantId, line.Description, line.OrderedQty, line.ReceivedQty,
                line.DamagedQty, Math.Max(0, line.OrderedQty - line.ReceivedQty - line.DamagedQty),
                line.UnitCost, line.OrderedQty * line.UnitCost)).ToArray(),
            history, AllowedActions(order.Status), receipts, invoices);
    }

    private static IReadOnlyList<string> AllowedActions(PurchaseOrderStatus status) => status switch
    {
        PurchaseOrderStatus.Draft => ["edit", "submit", "cancel"],
        PurchaseOrderStatus.AwaitingApproval => ["approve", "reject"],
        PurchaseOrderStatus.Sent => ["receive", "cancel"],
        PurchaseOrderStatus.PartiallyReceived => ["receive", "closeShort"],
        PurchaseOrderStatus.FullyReceived => ["close"],
        _ => [],
    };
}

public sealed class GetPurchaseOrderReceiptsQueryHandler(IAppDbContext context, ITenantContext tenant)
    : IRequestHandler<GetPurchaseOrderReceiptsQuery, PagedResult<PurchasingRecordReferenceDto>>
{
    public async Task<PagedResult<PurchasingRecordReferenceDto>> Handle(GetPurchaseOrderReceiptsQuery request, CancellationToken ct)
    {
        var order = await context.PurchaseOrders.AsNoTracking().SingleOrDefaultAsync(item => item.Id == request.PurchaseOrderId, ct)
            ?? throw new NotFoundException("Purchase order not found.");
        PurchasingQueryAccess.RequireLocation(tenant, order.DeliverToLocationId);
        var query = context.GoodsReceipts.AsNoTracking().Where(item => item.PurchaseOrderId == order.Id);
        var total = await query.LongCountAsync(ct);
        var items = await query.OrderByDescending(item => item.ReceivedAt).ThenBy(item => item.Id)
            .Skip(request.Skip).Take(request.PageSize)
            .Select(item => new PurchasingRecordReferenceDto(item.Id, item.ReceiptNumber, item.ReceivedAt, "Recorded"))
            .ToListAsync(ct);
        return PagedResult<PurchasingRecordReferenceDto>.Create(items, request.Page, request.PageSize, total);
    }
}

public sealed class GetGoodsReceiptDetailQueryHandler(IAppDbContext context, ITenantContext tenant)
    : IRequestHandler<GetGoodsReceiptDetailQuery, GoodsReceiptDetailDto>
{
    public async Task<GoodsReceiptDetailDto> Handle(GetGoodsReceiptDetailQuery request, CancellationToken ct)
    {
        var receipt = await context.GoodsReceipts.AsNoTracking().Include(item => item.Lines)
            .SingleOrDefaultAsync(item => item.Id == request.Id, ct)
            ?? throw new NotFoundException("Goods receipt not found.");
        PurchasingQueryAccess.RequireLocation(tenant, receipt.LocationId);
        var order = await context.PurchaseOrders.AsNoTracking().Include(item => item.Supplier)
            .SingleOrDefaultAsync(item => item.Id == receipt.PurchaseOrderId, ct)
            ?? throw new NotFoundException("Purchase order not found.");
        var locationName = await context.Locations.AsNoTracking().Where(item => item.Id == receipt.LocationId)
            .Select(item => item.Name).SingleOrDefaultAsync(ct) ?? "Unknown location";
        var products = await context.Products.AsNoTracking().Where(item => receipt.Lines.Select(line => line.ProductId).Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, item => item.Name, ct);
        var batchIds = receipt.Lines.Where(line => line.BatchId != null).Select(line => line.BatchId!.Value).ToArray();
        var batches = await context.Batches.AsNoTracking().Where(item => batchIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, ct);
        var invoiceRefs = await context.SupplierInvoices.AsNoTracking().Where(item => item.PurchaseOrderId == order.Id)
            .OrderByDescending(item => item.InvoiceDate)
            .Select(item => new PurchasingRecordReferenceDto(item.Id, item.InvoiceNumber, item.InvoiceDate, item.HasPriceVariance ? "PriceVariance" : "Recorded"))
            .ToListAsync(ct);
        return new GoodsReceiptDetailDto(receipt.Id, receipt.ReceiptNumber, order.Id, $"PO-{order.Id.ToString("N")[..8].ToUpperInvariant()}",
            receipt.SupplierId, order.Supplier?.Name ?? "Unknown supplier", receipt.LocationId, locationName,
            receipt.ReceivedAt, receipt.ReceivedBy, receipt.Notes, Convert.ToBase64String(receipt.RowVersion ?? []),
            receipt.Lines.Select(line =>
            {
                batches.TryGetValue(line.BatchId ?? Guid.Empty, out var batch);
                return new GoodsReceiptDetailLineDto(line.Id, line.PurchaseOrderLineId, line.ProductId,
                    products.GetValueOrDefault(line.ProductId, "Unknown product"), line.VariantId, line.BatchId,
                    batch?.BatchNumber, batch?.ExpiresAt, line.QtyReceived, line.QtyDamaged, line.QtyAccepted, line.UnitCost);
            }).ToArray(), invoiceRefs);
    }
}

public sealed class GetSupplierInvoicesQueryHandler(IAppDbContext context, ITenantContext tenant)
    : IRequestHandler<GetSupplierInvoicesQuery, PagedResult<SupplierInvoiceDetailDto>>
{
    public async Task<PagedResult<SupplierInvoiceDetailDto>> Handle(GetSupplierInvoicesQuery request, CancellationToken ct)
    {
        var query = context.SupplierInvoices.AsNoTracking().Include(item => item.Supplier).Include(item => item.PurchaseOrder).Include(item => item.Lines).AsQueryable();
        if (request.PurchaseOrderId is Guid orderId) query = query.Where(item => item.PurchaseOrderId == orderId);
        if (request.SupplierId is Guid supplierId) query = query.Where(item => item.SupplierId == supplierId);
        if (tenant.LocationScope != "*")
        {
            var ids = (tenant.LocationScope ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(value => Guid.TryParse(value, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToArray();
            query = query.Where(invoice => invoice.PurchaseOrder != null && ids.Contains(invoice.PurchaseOrder.DeliverToLocationId));
        }
        var total = await query.LongCountAsync(ct);
        var rows = await query.OrderByDescending(item => item.InvoiceDate).ThenBy(item => item.Id)
            .Skip(request.Skip).Take(request.PageSize).ToListAsync(ct);
        var productIds = rows.SelectMany(row => row.Lines).Select(line => line.ProductId).Distinct().ToArray();
        var products = await context.Products.AsNoTracking().Where(item => productIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, item => item.Name, ct);
        var items = rows.Select(row => GetSupplierInvoiceDetailQueryHandler.Map(row, products)).ToArray();
        return PagedResult<SupplierInvoiceDetailDto>.Create(items, request.Page, request.PageSize, total);
    }
}

public sealed class GetSupplierInvoiceDetailQueryHandler(IAppDbContext context, ITenantContext tenant)
    : IRequestHandler<GetSupplierInvoiceDetailQuery, SupplierInvoiceDetailDto>
{
    public async Task<SupplierInvoiceDetailDto> Handle(GetSupplierInvoiceDetailQuery request, CancellationToken ct)
    {
        var invoice = await context.SupplierInvoices.AsNoTracking().Include(item => item.Supplier).Include(item => item.PurchaseOrder).Include(item => item.Lines)
            .SingleOrDefaultAsync(item => item.Id == request.Id, ct)
            ?? throw new NotFoundException("Supplier invoice not found.");
        if (invoice.PurchaseOrder is not null) PurchasingQueryAccess.RequireLocation(tenant, invoice.PurchaseOrder.DeliverToLocationId);
        else if (tenant.LocationScope != "*") throw new CustomException("You do not have access to this supplier invoice.", 403);
        return await MapAsync(context, invoice, ct);
    }

    internal static async Task<SupplierInvoiceDetailDto> MapAsync(IAppDbContext context, SupplierInvoice invoice, CancellationToken ct)
    {
        var productIds = invoice.Lines.Select(line => line.ProductId).Distinct().ToArray();
        var products = await context.Products.AsNoTracking().Where(item => productIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, item => item.Name, ct);
        return Map(invoice, products);
    }

    internal static SupplierInvoiceDetailDto Map(SupplierInvoice invoice, IReadOnlyDictionary<Guid, string> products)
    {
        return new SupplierInvoiceDetailDto(invoice.Id, invoice.SupplierId, invoice.Supplier?.Name ?? "Unknown supplier",
            invoice.PurchaseOrderId, invoice.PurchaseOrder is null ? null : $"PO-{invoice.PurchaseOrder.Id.ToString("N")[..8].ToUpperInvariant()}",
            invoice.InvoiceNumber, invoice.InvoiceDate, invoice.TotalAmount, invoice.HasPriceVariance, invoice.Notes,
            Convert.ToBase64String(invoice.RowVersion ?? []), invoice.Lines.Select(line => new SupplierInvoiceDetailLineDto(
                line.Id, line.ProductId, products.GetValueOrDefault(line.ProductId, "Unknown product"), line.VariantId,
                line.Qty, line.UnitPrice, line.OrderedUnitCost, line.OrderedUnitCost is decimal ordered ? line.UnitPrice - ordered : 0,
                line.HasVariance)).ToArray());
    }
}

public sealed class GetLandedCostHistoryQueryHandler(IAppDbContext context, ITenantContext tenant)
    : IRequestHandler<GetLandedCostHistoryQuery, PagedResult<LandedCostHistoryDto>>
{
    public async Task<PagedResult<LandedCostHistoryDto>> Handle(GetLandedCostHistoryQuery request, CancellationToken ct)
    {
        var receipt = await context.GoodsReceipts.AsNoTracking().SingleOrDefaultAsync(item => item.Id == request.GoodsReceiptId, ct)
            ?? throw new NotFoundException("Goods receipt not found.");
        PurchasingQueryAccess.RequireLocation(tenant, receipt.LocationId);
        var query = context.LandedCostAllocations.AsNoTracking().Include(item => item.Lines).Where(item => item.GoodsReceiptId == receipt.Id);
        var total = await query.LongCountAsync(ct);
        var rows = await query.OrderByDescending(item => item.AllocatedAt).ThenBy(item => item.Id)
            .Skip(request.Skip).Take(request.PageSize).ToListAsync(ct);
        var items = rows.Select(item => new LandedCostHistoryDto(item.Id, item.GoodsReceiptId, item.CostType, item.TotalAmount,
            item.Notes, item.AllocatedBy, item.AllocatedAt, Convert.ToBase64String(item.RowVersion ?? []),
            item.Lines.OrderBy(line => line.Id).Select(line => new LandedCostHistoryLineDto(line.Id,
                line.GoodsReceiptLineId, line.ProductId, line.AllocatedAmount, line.UnitCostBefore, line.UnitCostAfter)).ToArray())).ToArray();
        return PagedResult<LandedCostHistoryDto>.Create(items, request.Page, request.PageSize, total);
    }
}
