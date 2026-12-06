using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InventoryX.Application.Commands.RequestHandlers.Selling;
using InventoryX.Application.DTOs.Selling;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Repository;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Selling;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Services;

public sealed class AfterSaleReviewService(
    IAppDbContext context,
    ITenantContext tenantContext,
    IAfterSaleReviewTokenService tokenService,
    ITaxCalculator taxCalculator) : IAfterSaleReviewService
{
    private static readonly TimeSpan ReviewLifetime = TimeSpan.FromMinutes(5);

    public async Task<AfterSaleReviewDto> ReviewAsync(AfterSaleReviewRequest request, CancellationToken cancellationToken)
    {
        var sale = await context.Sales.Include(s => s.Lines).Include(s => s.Payments)
            .FirstOrDefaultAsync(s => s.Id == request.SaleId, cancellationToken)
            ?? throw new NotFoundException("Sale not found.");
        if (sale.Status is SaleStatus.Voided or SaleStatus.Held)
            throw new ConflictException("This sale cannot be reviewed for an after-sale action.");
        var action = request.Action.Trim().ToLowerInvariant();
        if (action is not ("return" or "exchange" or "void"))
            throw new FluentValidation.ValidationException("Unsupported after-sale action.");
        if (action == "void" && string.IsNullOrWhiteSpace(request.Reason))
            throw new FluentValidation.ValidationException("A reason is required to void a sale.");
        if (action != "void" && request.Lines.Count == 0)
            throw new FluentValidation.ValidationException("Select at least one sale line.");
        if (action == "void" && request.Lines.Count != 0)
            throw new FluentValidation.ValidationException("Void reviews use all remaining sale quantities; do not select individual lines.");
        if (action == "exchange" && request.ReplacementLines.Count == 0)
            throw new FluentValidation.ValidationException("Select replacement items to review an exchange.");
        if (action != "exchange" && request.ReplacementLines.Count != 0)
            throw new FluentValidation.ValidationException("Replacement items are only valid for exchange reviews.");

        var lines = new List<AfterSaleReviewLineDto>();
        var requestedLines = action == "void"
            ? sale.Lines.Where(line => line.Qty > line.QtyReturned)
                .Select(line => new AfterSaleReviewLineRequest(line.Id, line.Qty - line.QtyReturned, "ToStock"))
            : request.Lines;
        foreach (var requested in requestedLines)
        {
            if (requested.Quantity <= 0) throw new FluentValidation.ValidationException("Quantity must be positive.");
            var line = sale.Lines.FirstOrDefault(candidate => candidate.Id == requested.SaleLineId)
                ?? throw new NotFoundException("Sale line not found.");
            var returnable = Math.Max(0m, line.Qty - line.QtyReturned);
            if (requested.Quantity > returnable) throw new ConflictException("The selected quantity is no longer returnable.");
            var tax = line.Qty == 0 ? 0m : Math.Round(line.TaxAmount * requested.Quantity / line.Qty, 4);
            var discount = line.Qty == 0 ? 0m : line.LineDiscount * requested.Quantity / line.Qty;
            var refund = Math.Round(requested.Quantity * line.UnitPrice - discount + tax, 2);
            lines.Add(new AfterSaleReviewLineDto
            {
                SaleLineId = line.Id,
                ProductId = line.ProductId,
                VariantId = line.VariantId,
                ProductName = line.ProductName,
                Quantity = requested.Quantity,
                QuantityReturnable = returnable,
                OriginalUnitPrice = line.UnitPrice,
                OriginalTaxAmount = tax,
                LineRefund = refund,
                Disposition = requested.Disposition,
            });
        }
        if (lines.Select(line => line.SaleLineId).Distinct().Count() != lines.Count)
            throw new FluentValidation.ValidationException("Each sale line may appear only once in a review.");

        var total = lines.Sum(line => line.LineRefund);
        var replacementLines = new List<AfterSaleReplacementLineDto>();
        if (action == "exchange")
        {
            var productIds = request.ReplacementLines.Select(line => line.ProductId).Distinct().ToList();
            var products = await context.Products.Include(product => product.TaxTreatment).Include(product => product.Variants)
                .Where(product => productIds.Contains(product.Id) && !product.IsDeleted)
                .ToDictionaryAsync(product => product.Id, cancellationToken);
            foreach (var requestLine in request.ReplacementLines)
            {
                if (requestLine.Quantity <= 0) throw new FluentValidation.ValidationException("Replacement quantity must be positive.");
                if (!products.TryGetValue(requestLine.ProductId, out var product)) throw new NotFoundException("Replacement product not found.");
                var variant = requestLine.VariantId is null ? null : product.Variants.FirstOrDefault(item => item.Id == requestLine.VariantId && !item.IsDeleted)
                    ?? throw new NotFoundException("Replacement variant not found.");
                var price = variant?.SellingPrice ?? product.SellingPrice;
                var net = requestLine.Quantity * price;
                var taxComponents = taxCalculator.Calculate(net, product.TaxTreatment?.ComponentsJson ?? "[]");
                var tax = taxComponents.Sum(component => component.Amount);
                replacementLines.Add(new AfterSaleReplacementLineDto
                {
                    ProductId = product.Id,
                    VariantId = variant?.Id,
                    ProductName = product.Name,
                    Quantity = requestLine.Quantity,
                    UnitPrice = price,
                    TaxAmount = tax,
                    LineTotal = net + tax,
                    TaxComponentsJson = JsonSerializer.Serialize(taxComponents),
                });
            }
        }
        var replacementTotal = replacementLines.Sum(line => line.LineTotal);
        var balanceDue = action == "exchange" ? Math.Round(replacementTotal - total, 2) : 0m;
        var tenant = await context.Tenants.FirstOrDefaultAsync(t => t.Id == sale.TenantId, cancellationToken);
        var refundAmount = action == "void" ? 0m : Math.Max(0m, total - replacementTotal);
        // Approval covers the value being returned, even when an exchange makes
        // the net refund zero or converts it into a balance due.
        var requiresApproval = action == "void"
            || tenant?.ReturnAuthorizationThreshold is decimal threshold && total > threshold;
        var expires = DateTime.UtcNow.Add(ReviewLifetime);
        var sourceVersion = SaleMapping.CreateVersionToken(sale);
        var reviewDigest = CreateReviewDigest(action, refundAmount, total, replacementTotal, balanceDue,
            requiresApproval, lines, replacementLines);
        var payload = new AfterSaleReviewTokenPayload(sale.TenantId, tenantContext.UserId ?? string.Empty, request.SaleId,
            sourceVersion, action, PayloadDigest(request), expires)
        { ReviewDigest = reviewDigest };
        return new AfterSaleReviewDto
        {
            SaleId = sale.Id,
            SourceVersion = sourceVersion,
            Action = action,
            ExpiresAtUtc = expires,
            ReviewToken = tokenService.Protect(JsonSerializer.Serialize(payload)),
            ReviewDigest = reviewDigest,
            RefundTotal = refundAmount,
            AffectedTotal = total,
            ReplacementTotal = replacementTotal,
            BalanceDue = balanceDue,
            ApprovalRequired = requiresApproval,
            Lines = lines,
            ReplacementLines = replacementLines,
        };
    }

    public async Task<AfterSaleReviewTokenPayload> ValidateReviewAsync(string reviewToken, AfterSaleReviewRequest request, CancellationToken cancellationToken)
    {
        AfterSaleReviewTokenPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<AfterSaleReviewTokenPayload>(tokenService.Unprotect(reviewToken));
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or FormatException or ArgumentException)
        {
            throw new ConflictException("The after-sale review token is invalid or expired.");
        }

        if (payload is null || payload.ExpiresAtUtc <= DateTime.UtcNow)
            throw new ConflictException("The after-sale review has expired. Review the sale again.");
        var tenantId = tenantContext.TenantId;
        var actorId = tenantContext.UserId ?? string.Empty;
        if (tenantId is null || payload.TenantId != tenantId || payload.ActorId != actorId
            || payload.SaleId != request.SaleId
            || !string.Equals(payload.Action, request.Action.Trim(), StringComparison.OrdinalIgnoreCase)
            || payload.PayloadDigest != PayloadDigest(request))
            throw new ConflictException("The after-sale review does not match this actor or action.");

        var sale = await context.Sales.Include(item => item.Lines).Include(item => item.Payments)
            .FirstOrDefaultAsync(item => item.Id == request.SaleId, cancellationToken)
            ?? throw new NotFoundException("Sale not found.");
        if (sale.TenantId != tenantId || SaleMapping.CreateVersionToken(sale) != payload.SourceVersion)
            throw new ConflictException("The sale changed after review. Review the latest sale details again.");
        return payload;
    }

    private static string PayloadDigest(AfterSaleReviewRequest request)
    {
        var terms = string.Join("\n", request.SaleId.ToString("D"), request.Action.ToLowerInvariant(),
            request.RefundTender.ToLowerInvariant(), request.Reason ?? string.Empty,
            request.RegisterId?.ToString("D") ?? string.Empty, request.ShiftId?.ToString("D") ?? string.Empty,
            string.Join(";", request.Payments.Select(payment => string.Join(":", payment.Tender.ToLowerInvariant(),
                payment.Amount.ToString(CultureInfo.InvariantCulture), payment.Reference ?? string.Empty))),
            string.Join(";", request.Lines.OrderBy(line => line.SaleLineId).Select(line => string.Join(":",
                line.SaleLineId.ToString("D"), line.Quantity.ToString(CultureInfo.InvariantCulture), line.Disposition.ToLowerInvariant()))),
            string.Join(";", request.ReplacementLines.OrderBy(line => line.ProductId).ThenBy(line => line.VariantId)
                .Select(line => string.Join(":", line.ProductId.ToString("D"), line.VariantId?.ToString("D") ?? string.Empty,
                    line.Quantity.ToString(CultureInfo.InvariantCulture)))));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(terms)));
    }

    private static string CreateReviewDigest(string action, decimal refundTotal, decimal affectedTotal,
        decimal replacementTotal, decimal balanceDue, bool approvalRequired,
        IEnumerable<AfterSaleReviewLineDto> lines, IEnumerable<AfterSaleReplacementLineDto> replacements)
    {
        var canonical = JsonSerializer.SerializeToUtf8Bytes(new
        {
            action,
            refundTotal,
            affectedTotal,
            replacementTotal,
            balanceDue,
            approvalRequired,
            lines = lines.OrderBy(line => line.SaleLineId).Select(line => new
            {
                line.SaleLineId,
                line.ProductId,
                line.VariantId,
                line.ProductName,
                line.Quantity,
                line.QuantityReturnable,
                line.OriginalUnitPrice,
                line.OriginalTaxAmount,
                line.LineRefund,
                line.Disposition,
            }),
            replacements = replacements.OrderBy(line => line.ProductId).ThenBy(line => line.VariantId).Select(line => new
            {
                line.ProductId,
                line.VariantId,
                line.ProductName,
                line.Quantity,
                line.UnitPrice,
                line.TaxAmount,
                line.LineTotal,
                line.TaxComponentsJson,
            }),
        });
        return Convert.ToHexString(SHA256.HashData(canonical));
    }

}
