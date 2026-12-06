using System.Text.Json;
using InventoryX.Application.Commands.Requests.Sync;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Repository;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Inventory;
using InventoryX.Domain.Models.Sync;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Commands.RequestHandlers.Sync;

public sealed class ResolveRejectedOfflineSaleCommandHandler(
    IAppDbContext context,
    ITenantContext tenantContext) : IRequestHandler<ResolveRejectedOfflineSaleCommand, ResolveRejectedOfflineSaleResult>
{
    public async Task<ResolveRejectedOfflineSaleResult> Handle(
        ResolveRejectedOfflineSaleCommand request,
        CancellationToken cancellationToken)
    {
        OfflineResolutionAccess.RequireManager(tenantContext);
        var rejected = await context.RejectedOfflineSales
            .SingleOrDefaultAsync(r => r.Id == request.RejectedSaleId, cancellationToken)
            ?? throw new NotFoundException("Rejected offline sale not found.");

        var locationId = await context.Registers.AsNoTracking()
            .Where(register => register.Id == rejected.RegisterId)
            .Select(register => (Guid?)register.LocationId)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException("Rejected offline sale not found.");
        OfflineResolutionAccess.RequireLocation(tenantContext, locationId);

        if (rejected.Status != RejectedOfflineSaleStatus.Open)
            throw new ConflictException("The rejected sale has already been resolved.");

        var resolution = request.Resolution.Trim().ToLowerInvariant();
        if (resolution is "retryrelease" or "releaseretry")
        {
            rejected.Status = RejectedOfflineSaleStatus.ReleasedForRetry;
            rejected.ResolutionNote = request.Note;
            rejected.ResolvedBy = tenantContext.UserId;
            rejected.ResolvedAt = DateTime.UtcNow;
        }
        else if (resolution is "reconcilelinked" or "linkreconciliation")
        {
            if (request.LinkedReconciliationSaleId is null || request.LinkedReconciliationSaleId == Guid.Empty)
                throw new FluentValidation.ValidationException(
                    "Linked reconciliation requires LinkedReconciliationSaleId.");
            var linked = await context.Sales.AsNoTracking()
                .AnyAsync(s => s.Id == request.LinkedReconciliationSaleId, cancellationToken);
            if (!linked)
                throw new NotFoundException("Linked reconciliation sale not found.");
            rejected.Status = RejectedOfflineSaleStatus.Reconciled;
            rejected.LinkedReconciliationSaleId = request.LinkedReconciliationSaleId;
            rejected.ResolutionNote = request.Note;
            rejected.ResolvedBy = tenantContext.UserId;
            rejected.ResolvedAt = DateTime.UtcNow;
        }
        else
        {
            throw new FluentValidation.ValidationException(
                "Resolution must be retryRelease or reconcileLinked.");
        }

        await context.SaveChangesAsync(cancellationToken);
        return new ResolveRejectedOfflineSaleResult(
            rejected.Id,
            rejected.ClientSaleId,
            rejected.Status.ToString(),
            rejected.LinkedReconciliationSaleId);
    }
}

public sealed class ListRejectedOfflineSalesQueryHandler(IAppDbContext context, ITenantContext tenantContext)
    : IRequestHandler<ListRejectedOfflineSalesQuery, List<RejectedOfflineSaleDto>>
{
    public async Task<List<RejectedOfflineSaleDto>> Handle(
        ListRejectedOfflineSalesQuery request,
        CancellationToken cancellationToken)
    {
        OfflineResolutionAccess.RequireManager(tenantContext);
        var query =
                from rejected in context.RejectedOfflineSales.AsNoTracking()
                join register in context.Registers.AsNoTracking() on rejected.RegisterId equals register.Id
                where rejected.Status == RejectedOfflineSaleStatus.Open
                select new { Rejected = rejected, register.LocationId };
        var scopedLocationIds = OfflineResolutionAccess.ScopeIds(tenantContext);
        if (scopedLocationIds is not null)
            query = query.Where(row => scopedLocationIds.Contains(row.LocationId));
        var rows = await query.OrderByDescending(row => row.Rejected.CreatedAt)
            .ToListAsync(cancellationToken);
        return rows.Select(row => new RejectedOfflineSaleDto(
            row.Rejected.Id,
            row.Rejected.ClientSaleId,
            row.Rejected.RegisterId,
            row.LocationId,
            OfflineResolutionAccess.OriginalAmount(row.Rejected.PayloadJson),
            row.Rejected.RejectionReason,
            OfflineResolutionAccess.Cause(row.Rejected.RejectionReason),
            OfflineResolutionAccess.Impact,
            ["retryRelease", "reconcileLinked"],
            row.Rejected.TraceId,
            row.Rejected.Status.ToString(),
            row.Rejected.LinkedReconciliationSaleId,
            row.Rejected.PayloadHash)).ToList();
    }
}

internal static class OfflineResolutionAccess
{
    public const string Impact = "The original device-saved sale is retained; retry uses its original sale identity.";

    public static void RequireManager(ITenantContext tenantContext)
    {
        if (tenantContext.Role is not ("Owner" or "Administrator" or "Manager"))
            throw new CustomException("You are not permitted to review rejected offline sales.", 403);
    }

    public static void RequireLocation(ITenantContext tenantContext, Guid locationId)
    {
        if (!AllowsLocation(tenantContext, locationId))
            throw new NotFoundException("Rejected offline sale not found.");
    }

    public static bool AllowsLocation(ITenantContext tenantContext, Guid locationId)
    {
        var allowed = ScopeIds(tenantContext);
        return allowed is null || allowed.Contains(locationId);
    }

    public static Guid[]? ScopeIds(ITenantContext tenantContext)
    {
        if (tenantContext.LocationScope == "*") return null;
        return (tenantContext.LocationScope ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => Guid.TryParse(value, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .ToArray();
    }

    public static string Cause(string reason)
    {
        if (reason.Contains("stock", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("product", StringComparison.OrdinalIgnoreCase))
            return "The sale could not be synchronized with the current product or stock data.";
        if (reason.Contains("shift", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("register", StringComparison.OrdinalIgnoreCase))
            return "The original till or shift is no longer available for synchronization.";
        return "The sale could not be synchronized.";
    }

    public static decimal? OriginalAmount(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var root = document.RootElement;
            if (TryDecimal(root, "grandTotal", out var total)) return total;
            if (!TryProperty(root, "lines", out var lines) || lines.ValueKind != JsonValueKind.Array)
                return null;

            decimal sum = 0;
            foreach (var line in lines.EnumerateArray())
            {
                if (TryDecimal(line, "lineTotal", out var lineTotal))
                {
                    sum += lineTotal;
                    continue;
                }
                if (!TryDecimal(line, "qty", out var qty) || !TryDecimal(line, "unitPrice", out var unitPrice))
                    return null;
                TryDecimal(line, "lineDiscount", out var discount);
                sum += qty * unitPrice - discount + TaxAmount(line);
            }
            return sum;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static decimal TaxAmount(JsonElement line)
    {
        if (!TryProperty(line, "taxComponentsJson", out var raw) || raw.ValueKind != JsonValueKind.String)
            return 0;
        try
        {
            using var components = JsonDocument.Parse(raw.GetString() ?? "[]");
            if (components.RootElement.ValueKind != JsonValueKind.Array) return 0;
            return components.RootElement.EnumerateArray()
                .Sum(component => TryDecimal(component, "amount", out var amount) ? amount : 0);
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    private static bool TryDecimal(JsonElement element, string property, out decimal value)
    {
        value = 0;
        if (!TryProperty(element, property, out var propertyValue)) return false;
        if (propertyValue.ValueKind == JsonValueKind.Number) return propertyValue.TryGetDecimal(out value);
        return propertyValue.ValueKind == JsonValueKind.String &&
               decimal.TryParse(propertyValue.GetString(), System.Globalization.NumberStyles.Number,
                   System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private static bool TryProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            value = default;
            return false;
        }
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }
}
