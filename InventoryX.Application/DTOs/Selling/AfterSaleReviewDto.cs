namespace InventoryX.Application.DTOs.Selling;

public sealed record AfterSaleReviewTokenPayload(Guid TenantId, string ActorId, Guid SaleId,
    string SourceVersion, string Action, string PayloadDigest, DateTime ExpiresAtUtc)
{
    public string ReviewDigest { get; init; } = string.Empty;
}

public sealed record AfterSaleReviewLineRequest(Guid SaleLineId, decimal Quantity, string Disposition);
public sealed record AfterSaleReplacementLineRequest(Guid ProductId, Guid? VariantId, decimal Quantity);
public sealed record AfterSaleReviewPaymentRequest(string Tender, decimal Amount, string? Reference = null);

public sealed class AfterSaleReviewRequest
{
    public Guid SaleId { get; init; }
    public string Action { get; init; } = "return";
    public string RefundTender { get; init; } = "Original";
    public string? Reason { get; init; }
    public Guid? RegisterId { get; init; }
    public Guid? ShiftId { get; init; }
    public IReadOnlyList<AfterSaleReviewLineRequest> Lines { get; init; } = [];
    public IReadOnlyList<AfterSaleReplacementLineRequest> ReplacementLines { get; init; } = [];
    public IReadOnlyList<AfterSaleReviewPaymentRequest> Payments { get; init; } = [];
}

public sealed class AfterSaleReviewLineDto
{
    public Guid SaleLineId { get; init; }
    public Guid ProductId { get; init; }
    public Guid? VariantId { get; init; }
    public string ProductName { get; init; } = string.Empty;
    public decimal Quantity { get; init; }
    public decimal QuantityReturnable { get; init; }
    public decimal OriginalUnitPrice { get; init; }
    public decimal OriginalTaxAmount { get; init; }
    public decimal LineRefund { get; init; }
    public string Disposition { get; init; } = string.Empty;
}

public sealed class AfterSaleReviewDto
{
    public Guid SaleId { get; init; }
    public string SourceVersion { get; init; } = string.Empty;
    public string Action { get; init; } = string.Empty;
    public DateTime ExpiresAtUtc { get; init; }
    public string ReviewToken { get; init; } = string.Empty;
    public string ReviewDigest { get; init; } = string.Empty;
    public decimal RefundTotal { get; init; }
    public decimal AffectedTotal { get; init; }
    public decimal ReplacementTotal { get; init; }
    public decimal BalanceDue { get; init; }
    public List<AfterSaleReplacementLineDto> ReplacementLines { get; init; } = [];
    public bool ApprovalRequired { get; init; }
    public List<AfterSaleReviewLineDto> Lines { get; init; } = [];
}

public sealed class AfterSaleReplacementLineDto
{
    public Guid ProductId { get; init; }
    public Guid? VariantId { get; init; }
    public string ProductName { get; init; } = string.Empty;
    public decimal Quantity { get; init; }
    public decimal UnitPrice { get; init; }
    public decimal TaxAmount { get; init; }
    public decimal LineTotal { get; init; }
    public string TaxComponentsJson { get; init; } = "[]";
}
