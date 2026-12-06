using InventoryX.Domain.Models.Common;

namespace InventoryX.Domain.Models.Selling;

public enum ApprovalChallengeStatus { PendingTwoFactor, Verified, Consumed, Expired, Denied }

/// <summary>Short-lived manager authentication challenge; credentials and OTP values are never persisted.</summary>
public sealed class ApprovalChallenge : BaseModel
{
    public required string RequesterUserId { get; set; }
    public required string ManagerUserId { get; set; }
    public required string Action { get; set; }
    public required string ReviewDigest { get; set; }
    public required string SourceVersion { get; set; }
    public required string OperationKey { get; set; }
    /// <summary>Data-Protection-encrypted review request needed to revalidate during code verification.</summary>
    public required string ProtectedReviewPayload { get; set; }
    public decimal Amount { get; set; }
    public DateTime ReviewExpiresAtUtc { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
    public int FailedAttempts { get; set; }
    public ApprovalChallengeStatus Status { get; set; } = ApprovalChallengeStatus.PendingTwoFactor;
    public DateTime? VerifiedAtUtc { get; set; }
    public DateTime? ConsumedAtUtc { get; set; }
}

/// <summary>Single-operation manager consent bound to an exact after-sale review and requester.</summary>
public sealed class ApprovalGrant : BaseModel
{
    public Guid? ChallengeId { get; set; }
    public required string RequesterUserId { get; set; }
    public required string ApproverUserId { get; set; }
    public required string Action { get; set; }
    public required string ReviewDigest { get; set; }
    public required string SourceVersion { get; set; }
    public required string OperationKey { get; set; }
    public decimal Amount { get; set; }
    public DateTime ReviewExpiresAtUtc { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime? ConsumedAtUtc { get; set; }
    public string? ConsumedOperationKey { get; set; }
}
