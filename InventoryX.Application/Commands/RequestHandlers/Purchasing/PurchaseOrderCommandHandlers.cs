using InventoryX.Application.Commands.Requests.Purchasing;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Repository;
using InventoryX.Application.Services;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Catalog;
using InventoryX.Domain.Models.Purchasing;
using InventoryX.Domain.Models.Tenancy;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Commands.RequestHandlers.Purchasing;

public sealed class PurchaseOrderCommandHandler(IAppDbContext context, ITenantContext tenantContext, IPosAccess purchasingAccess)
    : IRequestHandler<CreatePurchaseOrderCommand, PurchaseOrderDto>, IRequestHandler<UpdatePurchaseOrderCommand, PurchaseOrderDto>
{
    public async Task<PurchaseOrderDto> Handle(CreatePurchaseOrderCommand request, CancellationToken cancellationToken)
    {
        PurchasingAccessPolicy.RequirePurchasingRole(tenantContext);
        await purchasingAccess.RequireAsync(Permission.ManagePurchasing, cancellationToken);
        PurchasingAccessPolicy.RequireLocation(tenantContext, request.DeliverToLocationId);
        ValidateLines(request.Lines);
        await ValidateCatalogLinesAsync(context, request.Lines, cancellationToken);
        if (!await context.Suppliers.AnyAsync(s => s.Id == request.SupplierId, cancellationToken))
            throw new NotFoundException("Supplier not found.");
        if (!await context.Locations.AnyAsync(location => location.Id == request.DeliverToLocationId && !location.IsDeleted, cancellationToken))
            throw new NotFoundException("Delivery location not found.");
        var order = new PurchaseOrder
        {
            SupplierId = request.SupplierId,
            DeliverToLocationId = request.DeliverToLocationId,
            Origin = request.Origin,
            OriginReferenceId = request.OriginReferenceId,
            RequiredBy = request.RequiredBy,
            Notes = request.Notes,
            Lines = MapLines(request.Lines),
        };
        context.PurchaseOrders.Add(order);
        await context.SaveChangesAsync(cancellationToken);
        return Map(order);
    }

    public async Task<PurchaseOrderDto> Handle(UpdatePurchaseOrderCommand request, CancellationToken cancellationToken)
    {
        PurchasingAccessPolicy.RequirePurchasingRole(tenantContext);
        await purchasingAccess.RequireAsync(Permission.ManagePurchasing, cancellationToken);
        var order = await LoadAsync(context, request.Id, cancellationToken);
        PurchasingAccessPolicy.RequireLocation(tenantContext, order.DeliverToLocationId);
        if (order.Status != PurchaseOrderStatus.Draft) throw new ConflictException("Only draft purchase orders can be edited.");
        RowVersionGuard.EnsureMatch(order.RowVersion, request.ExpectedRowVersion);
        ValidateLines(request.Lines);
        await ValidateCatalogLinesAsync(context, request.Lines, cancellationToken);
        if (request.SupplierId != Guid.Empty && !await context.Suppliers.AnyAsync(s => s.Id == request.SupplierId, cancellationToken))
            throw new NotFoundException("Supplier not found.");
        if (request.DeliverToLocationId != Guid.Empty)
            PurchasingAccessPolicy.RequireLocation(tenantContext, request.DeliverToLocationId);
        context.PurchaseOrderLines.RemoveRange(order.Lines);
        order.Lines = MapLines(request.Lines);
        if (request.SupplierId != Guid.Empty) order.SupplierId = request.SupplierId;
        order.RequiredBy = request.RequiredBy;
        if (request.DeliverToLocationId != Guid.Empty) order.DeliverToLocationId = request.DeliverToLocationId;
        order.Notes = request.Notes;
        await context.SaveChangesAsync(cancellationToken);
        return Map(order);
    }

    internal static async Task<PurchaseOrder> LoadAsync(IAppDbContext context, Guid id, CancellationToken cancellationToken) =>
        await context.PurchaseOrders.Include(order => order.Lines).SingleOrDefaultAsync(order => order.Id == id, cancellationToken)
        ?? throw new NotFoundException("Purchase order not found.");

    internal static PurchaseOrderDto Map(PurchaseOrder order) => new(order.Id, order.SupplierId, order.DeliverToLocationId, order.Status, order.Origin,
        order.OriginReferenceId, order.RequiredBy, order.Notes, order.Total,
        order.Lines.Select(line => new PurchaseOrderLineDto(line.Id, line.ProductId, line.VariantId, line.Description,
            line.OrderedQty, line.ReceivedQty, line.DamagedQty, line.UnitCost)).ToList(),
        order.RowVersion);

    private static List<PurchaseOrderLine> MapLines(IEnumerable<PurchaseOrderLineInput> lines) => lines.Select(line => new PurchaseOrderLine
    { ProductId = line.ProductId, VariantId = line.VariantId, Description = line.Description.Trim(), OrderedQty = line.OrderedQty, UnitCost = line.UnitCost }).ToList();

    private static void ValidateLines(IReadOnlyCollection<PurchaseOrderLineInput> lines)
    {
        if (lines.Count == 0 || lines.Any(line => line.ProductId == Guid.Empty || string.IsNullOrWhiteSpace(line.Description) || line.OrderedQty <= 0 || line.UnitCost < 0))
            throw new FluentValidation.ValidationException("At least one valid line with a positive quantity is required.");
    }

    private static async Task ValidateCatalogLinesAsync(IAppDbContext context, IReadOnlyCollection<PurchaseOrderLineInput> lines,
        CancellationToken cancellationToken)
    {
        var productIds = lines.Select(line => line.ProductId).Distinct().ToArray();
        var existingProductIds = await context.Products.Where(product => productIds.Contains(product.Id) && !product.IsDeleted)
            .Select(product => product.Id).ToArrayAsync(cancellationToken);
        if (existingProductIds.Length != productIds.Length)
            throw new NotFoundException("One or more purchase-order products were not found.");

        var requestedVariants = lines.Where(line => line.VariantId.HasValue)
            .Select(line => new { ProductId = line.ProductId, VariantId = line.VariantId!.Value }).ToArray();
        if (requestedVariants.Length == 0) return;
        var variantIds = requestedVariants.Select(item => item.VariantId).Distinct().ToArray();
        var variants = await context.ProductVariants.Where(variant => variantIds.Contains(variant.Id) && !variant.IsDeleted)
            .Select(variant => new { variant.Id, variant.ProductId }).ToListAsync(cancellationToken);
        if (requestedVariants.Any(requested => variants.All(variant =>
                variant.Id != requested.VariantId || variant.ProductId != requested.ProductId)))
            throw new FluentValidation.ValidationException("Every purchase-order variant must belong to its selected product.");
    }
}

public sealed class SubmitPurchaseOrderCommandHandler(IAppDbContext context, ITenantContext tenantContext, IPosAccess purchasingAccess) : IRequestHandler<SubmitPurchaseOrderCommand, PurchaseOrderDto>
{
    public async Task<PurchaseOrderDto> Handle(SubmitPurchaseOrderCommand request, CancellationToken cancellationToken)
    {
        PurchasingAccessPolicy.RequirePurchasingRole(tenantContext);
        await purchasingAccess.RequireAsync(Permission.ManagePurchasing, cancellationToken);
        var order = await PurchaseOrderCommandHandler.LoadAsync(context, request.Id, cancellationToken);
        PurchasingAccessPolicy.RequireLocation(tenantContext, order.DeliverToLocationId);
        var tenantId = tenantContext.TenantId ?? throw new InvalidOperationException("Tenant context is required.");
        var threshold = await context.Tenants.Where(t => t.Id == tenantId).Select(t => t.PoApprovalThreshold).SingleOrDefaultAsync(cancellationToken);
        var requiresApproval = threshold is decimal value && order.Total >= value;
        TryTransition(() => order.Submit(requiresApproval, DateTime.UtcNow));
        await context.SaveChangesAsync(cancellationToken);
        if (requiresApproval) throw new ApprovalRequiredException("Purchase order requires manager approval before it can be sent.", order.Id);
        return PurchaseOrderCommandHandler.Map(order);
    }
    internal static void TryTransition(Action transition) { try { transition(); } catch (InvalidOperationException error) { throw new ConflictException(error.Message); } }
}

public sealed class ApprovePurchaseOrderCommandHandler(IAppDbContext context, ITenantContext tenantContext, IPosAccess purchasingAccess) : IRequestHandler<ApprovePurchaseOrderCommand, PurchaseOrderDto>
{
    public async Task<PurchaseOrderDto> Handle(ApprovePurchaseOrderCommand request, CancellationToken cancellationToken)
    {
        PurchasingAccessPolicy.RequirePurchasingRole(tenantContext);
        await purchasingAccess.RequireAsync(Permission.ManagePurchasing, cancellationToken);
        var order = await PurchaseOrderCommandHandler.LoadAsync(context, request.Id, cancellationToken);
        PurchasingAccessPolicy.RequireLocation(tenantContext, order.DeliverToLocationId);
        SubmitPurchaseOrderCommandHandler.TryTransition(() => order.Approve(tenantContext.UserId ?? "unknown", DateTime.UtcNow));
        await context.SaveChangesAsync(cancellationToken); return PurchaseOrderCommandHandler.Map(order);
    }
}

public sealed class RejectPurchaseOrderCommandHandler(IAppDbContext context, ITenantContext tenantContext, IPosAccess purchasingAccess) : IRequestHandler<RejectPurchaseOrderCommand, PurchaseOrderDto>
{
    public async Task<PurchaseOrderDto> Handle(RejectPurchaseOrderCommand request, CancellationToken cancellationToken)
    {
        PurchasingAccessPolicy.RequirePurchasingRole(tenantContext);
        await purchasingAccess.RequireAsync(Permission.ManagePurchasing, cancellationToken);
        var order = await PurchaseOrderCommandHandler.LoadAsync(context, request.Id, cancellationToken);
        PurchasingAccessPolicy.RequireLocation(tenantContext, order.DeliverToLocationId);
        SubmitPurchaseOrderCommandHandler.TryTransition(order.Reject);
        await context.SaveChangesAsync(cancellationToken); return PurchaseOrderCommandHandler.Map(order);
    }
}

public sealed class CancelPurchaseOrderCommandHandler(IAppDbContext context, ITenantContext tenantContext, IPosAccess purchasingAccess) : IRequestHandler<CancelPurchaseOrderCommand, PurchaseOrderDto>
{
    public async Task<PurchaseOrderDto> Handle(CancelPurchaseOrderCommand request, CancellationToken cancellationToken)
    {
        PurchasingAccessPolicy.RequirePurchasingRole(tenantContext);
        await purchasingAccess.RequireAsync(Permission.ManagePurchasing, cancellationToken);
        var order = await PurchaseOrderCommandHandler.LoadAsync(context, request.Id, cancellationToken);
        PurchasingAccessPolicy.RequireLocation(tenantContext, order.DeliverToLocationId);
        SubmitPurchaseOrderCommandHandler.TryTransition(() => order.Cancel(request.Reason, DateTime.UtcNow));
        await context.SaveChangesAsync(cancellationToken); return PurchaseOrderCommandHandler.Map(order);
    }
}

public sealed class SendPurchaseOrderCommandHandler(IPurchaseOrderPdfService documents, IAppDbContext context, ITenantContext tenantContext, IPosAccess purchasingAccess) : IRequestHandler<SendPurchaseOrderCommand, PurchaseOrderEmailResult>
{
    public async Task<PurchaseOrderEmailResult> Handle(SendPurchaseOrderCommand request, CancellationToken cancellationToken)
    {
        PurchasingAccessPolicy.RequirePurchasingRole(tenantContext);
        await purchasingAccess.RequireAsync(Permission.ManagePurchasing, cancellationToken);
        var order = await PurchaseOrderCommandHandler.LoadAsync(context, request.Id, cancellationToken);
        PurchasingAccessPolicy.RequireLocation(tenantContext, order.DeliverToLocationId);
        return await documents.EmailAsync(request.Id, cancellationToken);
    }
}
