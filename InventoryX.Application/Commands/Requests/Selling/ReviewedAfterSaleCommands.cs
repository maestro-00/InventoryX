using InventoryX.Application.DTOs.Selling;
using MediatR;

namespace InventoryX.Application.Commands.Requests.Selling;

/// <summary>Versioned, idempotent return commit following a protected financial review.</summary>
public sealed class CommitReviewedReturnCommand : IRequest<ReturnTransactionDto>
{
    public string ReviewToken { get; init; } = string.Empty;
    public AfterSaleReviewRequest Review { get; init; } = new();
    public string IfMatch { get; init; } = string.Empty;
    public string IdempotencyKey { get; init; } = string.Empty;
    public Guid? ApprovalId { get; init; }
    public string RefundTender { get; init; } = "Original";
    public string? Reason { get; init; }
}

/// <summary>Versioned, idempotent sale void following a protected financial review.</summary>
public sealed class CommitReviewedVoidCommand : IRequest<SaleDto>
{
    public string ReviewToken { get; init; } = string.Empty;
    public AfterSaleReviewRequest Review { get; init; } = new();
    public string IfMatch { get; init; } = string.Empty;
    public string IdempotencyKey { get; init; } = string.Empty;
    public Guid? ApprovalId { get; init; }
}
