namespace InventoryX.Application.DTOs.Selling;

using System.Text.Json.Serialization;

public enum ApprovalAuthenticationStatus
{
    Approved,
    TwoFactorRequired,
    InvalidCredentials,
    LockedOut,
}

public sealed record ApprovalAuthenticationResult(ApprovalAuthenticationStatus Status, string? ManagerUserId = null);

public sealed record ApprovalGrantResponse(
    string Status,
    Guid? ChallengeId = null,
    Guid? ApprovalId = null,
    [property: JsonPropertyName("expiresAt")] DateTime? ExpiresAtUtc = null);

public sealed record ApprovalChallengeReviewPayload(string ReviewToken, AfterSaleReviewRequest Review);
