namespace InventoryX.Application.DTOs.Common;

/// <summary>Safe, actor-scoped state for recovering one guarded mutation.</summary>
public sealed record OperationStatusDto(
    Guid OperationId,
    string OperationKind,
    string State,
    string? SafeErrorCode,
    string? ResultReferenceType,
    string? ResultReferenceId,
    int? ResultStatusCode,
    int PollAfterSeconds,
    DateTime UpdatedAt);
