using InventoryX.Domain.Models.Common;

namespace InventoryX.Application.Services.IServices;

/// <summary>Persists and resolves durable identity for guarded mutations.</summary>
public interface IOperationIdentityStore
{
    Task<OperationIdentity?> FindAsync(Guid tenantId, string actorId, string operationKind,
        string key, CancellationToken cancellationToken = default);

    Task<OperationIdentity?> FindByIdAsync(Guid tenantId, string actorId, Guid operationId,
        CancellationToken cancellationToken = default);

    /// <summary>Creates the in-progress identity, or returns the concurrent winner.</summary>
    Task<OperationIdentity> BeginAsync(OperationIdentity identity,
        CancellationToken cancellationToken = default);

    Task CompleteAsync(Guid operationId, string resultJson, int statusCode,
        CancellationToken cancellationToken = default);

    Task CompleteWithReferenceAsync(Guid operationId, string resultJson, int statusCode,
        string resultReferenceType, string resultReferenceId,
        CancellationToken cancellationToken = default);

    Task MarkFailedNoEffectAsync(Guid operationId, string safeErrorCode,
        CancellationToken cancellationToken = default);

    Task MarkUnresolvedAsync(Guid operationId, int nextPollDelayMs,
        CancellationToken cancellationToken = default);

    Task MarkAwaitingApprovalAsync(Guid operationId, int nextPollDelayMs,
        CancellationToken cancellationToken = default);
}
