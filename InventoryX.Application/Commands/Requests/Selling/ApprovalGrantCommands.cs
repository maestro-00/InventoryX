using InventoryX.Application.DTOs.Selling;
using MediatR;

namespace InventoryX.Application.Commands.Requests.Selling;

public sealed class RequestApprovalCommand : IRequest<ApprovalGrantResponse>
{
    public string ReviewToken { get; init; } = string.Empty;
    public AfterSaleReviewRequest Review { get; init; } = new();
    public string OperationKind { get; init; } = string.Empty;
    public string OperationKey { get; init; } = string.Empty;
    public string ManagerIdentifier { get; init; } = string.Empty;
    public string Password { get; init; } = string.Empty;
    public string? TwoFactorCode { get; init; }
}

public sealed class VerifyApprovalCommand : IRequest<ApprovalGrantResponse>
{
    public Guid ChallengeId { get; init; }
    public string TwoFactorCode { get; init; } = string.Empty;
}
