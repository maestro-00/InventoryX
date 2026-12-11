namespace InventoryX.Domain.Models.Common;

/// <summary>
/// Durable identity for one effect-bearing mutation. The key remains linked to
/// its result so retry protection does not depend on a bounded response cache.
/// </summary>
public sealed class OperationIdentity : BaseModel
{
    public string ActorId { get; set; } = string.Empty;
    public string OperationKind { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public string PayloadHash { get; set; } = string.Empty;
    public string? AggregateIds { get; set; }
    public OperationIdentityState State { get; set; }
    public string? ResultReferenceType { get; set; }
    public string? ResultReferenceId { get; set; }
    public string? ResultJson { get; set; }
    public int? ResultStatusCode { get; set; }
    public string? SafeErrorCode { get; set; }
    public int? NextPollDelayMs { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public enum OperationIdentityState
{
    InProgress = 0,
    Completed = 1,
    FailedNoEffect = 2,
    Unresolved = 3,
}
