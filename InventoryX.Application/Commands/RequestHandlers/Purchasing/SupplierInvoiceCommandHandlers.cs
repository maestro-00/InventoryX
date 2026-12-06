using InventoryX.Application.Commands.Requests.Purchasing;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Repository;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Purchasing;
using InventoryX.Domain.Models.Tenancy;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Commands.RequestHandlers.Purchasing;

public sealed class RecordSupplierInvoiceCommandHandler(IAppDbContext context, ITenantContext tenantContext, IPosAccess purchasingAccess)
    : IRequestHandler<RecordSupplierInvoiceCommand, SupplierInvoiceDto>
{
    public async Task<SupplierInvoiceDto> Handle(RecordSupplierInvoiceCommand request, CancellationToken cancellationToken)
    {
        PurchasingAccessPolicy.RequirePurchasingRole(tenantContext);
        await purchasingAccess.RequireAsync(Permission.ManagePurchasing, cancellationToken);
        if (request.Lines.Count == 0)
            throw new FluentValidation.ValidationException("At least one invoice line is required.");
        if (string.IsNullOrWhiteSpace(request.InvoiceNumber) || request.Lines.Any(line => line.Qty <= 0 || line.UnitPrice < 0) ||
            request.Lines.GroupBy(line => (line.ProductId, line.VariantId)).Any(group => group.Count() > 1))
            throw new FluentValidation.ValidationException("Invoice number and unique lines with positive quantities and non-negative prices are required.");
        if (!await context.Suppliers.AnyAsync(s => s.Id == request.SupplierId, cancellationToken))
            throw new NotFoundException("Supplier not found.");

        // Load PO lines for variance comparison if PO is provided
        Dictionary<(Guid ProductId, Guid? VariantId), decimal> poLineCosts = [];
        if (request.PurchaseOrderId.HasValue)
        {
            var order = await context.PurchaseOrders.AsNoTracking()
                .Include(item => item.Lines)
                .SingleOrDefaultAsync(item => item.Id == request.PurchaseOrderId.Value, cancellationToken)
                ?? throw new NotFoundException("Purchase order not found.");
            if (order.SupplierId != request.SupplierId)
                throw new FluentValidation.ValidationException("Invoice supplier must match the purchase order supplier.");
            PurchasingAccessPolicy.RequireLocation(tenantContext, order.DeliverToLocationId);
            var poLines = await context.PurchaseOrderLines
                .Where(l => l.PurchaseOrderId == request.PurchaseOrderId.Value)
                .ToListAsync(cancellationToken);
            poLineCosts = poLines.ToDictionary(l => (l.ProductId, l.VariantId), l => l.UnitCost);
            if (request.Lines.Any(line => !poLineCosts.ContainsKey((line.ProductId, line.VariantId))))
                throw new FluentValidation.ValidationException("Every invoice line must match a product and variant on the purchase order.");
        }

        var invoiceLines = request.Lines.Select(input =>
        {
            var orderedCost = poLineCosts.TryGetValue((input.ProductId, input.VariantId), out var cost) ? cost : (decimal?)null;
            return new SupplierInvoiceLine
            {
                ProductId = input.ProductId,
                VariantId = input.VariantId,
                Qty = input.Qty,
                UnitPrice = input.UnitPrice,
                OrderedUnitCost = orderedCost,
            };
        }).ToList();

        var invoice = new SupplierInvoice
        {
            SupplierId = request.SupplierId,
            PurchaseOrderId = request.PurchaseOrderId,
            InvoiceNumber = request.InvoiceNumber.Trim(),
            InvoiceDate = request.InvoiceDate,
            HasPriceVariance = invoiceLines.Any(l => l.HasVariance),
            Notes = request.Notes,
            Lines = invoiceLines,
        };

        context.SupplierInvoices.Add(invoice);
        await context.SaveChangesAsync(cancellationToken);
        return MapDto(invoice);
    }

    internal static SupplierInvoiceDto MapDto(SupplierInvoice invoice) => new(
        invoice.Id, invoice.SupplierId, invoice.PurchaseOrderId, invoice.InvoiceNumber,
        invoice.InvoiceDate, invoice.HasPriceVariance, invoice.Notes,
        invoice.Lines.Select(l => new SupplierInvoiceLineDto(
            l.Id, l.ProductId, l.VariantId, l.Qty, l.UnitPrice, l.OrderedUnitCost, l.HasVariance)).ToList());
}

public sealed class AllocateLandedCostsCommandHandler(IAppDbContext context, ITenantContext tenantContext, IPosAccess purchasingAccess)
    : IRequestHandler<AllocateLandedCostsCommand, LandedCostAllocationDto>
{
    public async Task<LandedCostAllocationDto> Handle(AllocateLandedCostsCommand request, CancellationToken cancellationToken)
    {
        PurchasingAccessPolicy.RequirePurchasingRole(tenantContext);
        await purchasingAccess.RequireAsync(Permission.ManagePurchasing, cancellationToken);
        if (request.TotalAmount <= 0)
            throw new FluentValidation.ValidationException("Landed cost amount must be positive.");

        var receipt = await context.GoodsReceipts
            .Include(r => r.Lines)
            .SingleOrDefaultAsync(r => r.Id == request.GoodsReceiptId, cancellationToken)
            ?? throw new NotFoundException("Goods receipt not found.");

        if (receipt.Lines.Count == 0)
            throw new FluentValidation.ValidationException("Goods receipt has no lines to allocate costs to.");
        PurchasingAccessPolicy.RequireLocation(tenantContext, receipt.LocationId);

        // Allocate by value (line value / total value)
        var totalLineValue = receipt.Lines.Sum(l => l.QtyAccepted * l.UnitCost);
        if (totalLineValue <= 0)
            throw new FluentValidation.ValidationException("Cannot allocate landed costs: total receipt value is zero.");

        var allocations = new List<LandedCostLineAllocationDto>();
        var allocationRecord = new LandedCostAllocation
        {
            GoodsReceiptId = receipt.Id,
            CostType = request.CostType,
            TotalAmount = request.TotalAmount,
            Notes = request.Notes,
            AllocatedBy = tenantContext.UserId,
            AllocatedAt = DateTime.UtcNow,
        };
        var remainingAmount = request.TotalAmount;
        for (var index = 0; index < receipt.Lines.Count; index++)
        {
            var line = receipt.Lines[index];
            var lineValue = line.QtyAccepted * line.UnitCost;
            var allocated = index == receipt.Lines.Count - 1
                ? remainingAmount
                : Math.Round(request.TotalAmount * (lineValue / totalLineValue), 4, MidpointRounding.AwayFromZero);
            remainingAmount -= allocated;
            var costBefore = line.UnitCost;
            var newUnitCost = line.QtyAccepted > 0
                ? line.UnitCost + (allocated / line.QtyAccepted)
                : line.UnitCost;

            // Update the unit cost on the receipt line
            line.UnitCost = newUnitCost;

            allocations.Add(new LandedCostLineAllocationDto(
                line.Id, line.ProductId, Math.Round(allocated, 4), Math.Round(newUnitCost, 4)));
            allocationRecord.Lines.Add(new LandedCostAllocationLine
            {
                GoodsReceiptLineId = line.Id,
                ProductId = line.ProductId,
                AllocatedAmount = allocated,
                UnitCostBefore = costBefore,
                UnitCostAfter = newUnitCost,
            });
        }

        context.LandedCostAllocations.Add(allocationRecord);
        await context.SaveChangesAsync(cancellationToken);
        return new LandedCostAllocationDto(receipt.Id, allocations);
    }
}
