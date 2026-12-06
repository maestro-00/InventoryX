using System.Text.Json;
using FluentValidation;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Common;
using MediatR;

namespace InventoryX.Application.Behaviors;

/// <summary>Provides durable idempotency for explicitly guarded effect-bearing requests.</summary>
public sealed class OperationIdentityBehavior<TRequest, TResponse>(
    IOperationIdentityStore store, ITenantContext tenantContext) : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<TResponse> Handle(
        TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        if (request is not IGuardedOperationRequest guarded)
            return await next(cancellationToken);

        if (string.IsNullOrWhiteSpace(guarded.OperationKind) || guarded.OperationKind.Length > 120 ||
            string.IsNullOrWhiteSpace(guarded.IdempotencyKey) || guarded.IdempotencyKey.Length > 200 ||
            string.IsNullOrWhiteSpace(guarded.PayloadHash) || guarded.PayloadHash.Length > 128)
            throw new OperationIdentityConflictException("A valid operation kind, key, and payload identity are required.");

        var tenantId = tenantContext.TenantId
            ?? throw new InvalidOperationException("A tenant context is required for guarded operations.");
        var actorId = tenantContext.UserId;
        if (string.IsNullOrWhiteSpace(actorId))
            throw new InvalidOperationException("An authenticated actor is required for guarded operations.");

        var prior = await store.FindAsync(tenantId, actorId, guarded.OperationKind,
            guarded.IdempotencyKey, cancellationToken);
        if (prior is not null)
            return ResolveExisting<TResponse>(prior, guarded.PayloadHash);

        var newIdentity = new OperationIdentity
        {
            TenantId = tenantId,
            ActorId = actorId,
            OperationKind = guarded.OperationKind,
            Key = guarded.IdempotencyKey,
            PayloadHash = guarded.PayloadHash,
            AggregateIds = guarded.AggregateIds,
            State = OperationIdentityState.InProgress,
            NextPollDelayMs = 750,
        };
        var identity = await store.BeginAsync(newIdentity, cancellationToken);

        // A concurrent request may have inserted the same key between lookup and insert.
        if (identity.PayloadHash != guarded.PayloadHash)
            throw new OperationIdentityConflictException("The operation key was already used with a different payload.");
        if (identity.Id != newIdentity.Id)
            return ResolveExisting<TResponse>(identity, guarded.PayloadHash);

        try
        {
            var result = await next(cancellationToken);
            var resultJson = JsonSerializer.Serialize(result, JsonOptions);
            if (result is IOperationResultReference reference)
                await store.CompleteWithReferenceAsync(identity.Id, resultJson, 200,
                    reference.ResultReferenceType, reference.ResultReferenceId, cancellationToken);
            else
                await store.CompleteAsync(identity.Id, resultJson, 200, cancellationToken);
            return result;
        }
        catch (ValidationException)
        {
            await store.MarkFailedNoEffectAsync(identity.Id, "validation_failed", cancellationToken);
            throw;
        }
        catch (ApprovalRequiredException)
        {
            await store.MarkAwaitingApprovalAsync(identity.Id, 1000, cancellationToken);
            throw;
        }
        catch (ConflictException conflict)
        {
            await store.MarkFailedNoEffectAsync(identity.Id, SafeCode(conflict), cancellationToken);
            throw;
        }
        catch
        {
            // The handler may have committed an effect before a transport/store failure.
            // Keep its identity retry-safe and visible as unresolved; never issue a fresh key.
            try { await store.MarkUnresolvedAsync(identity.Id, 750, cancellationToken); }
            catch { /* preserve the original failure if the identity store is itself unavailable */ }
            throw;
        }
    }

    private static string SafeCode(ConflictException exception) =>
        exception is OperationIdentityConflictException ? "idempotency_conflict" : "operation_conflict";

    private static T ResolveExisting<T>(OperationIdentity identity, string payloadHash)
    {
        if (!string.Equals(identity.PayloadHash, payloadHash, StringComparison.Ordinal))
            throw new OperationIdentityConflictException("The operation key was already used with a different payload.");

        return identity.State switch
        {
            OperationIdentityState.Completed when identity.ResultJson is not null =>
                JsonSerializer.Deserialize<T>(identity.ResultJson, JsonOptions)
                ?? throw new InvalidOperationException("The saved operation result could not be restored."),
            OperationIdentityState.InProgress or OperationIdentityState.Unresolved =>
                throw new OperationInProgressException(identity.Id, identity.NextPollDelayMs ?? 750),
            OperationIdentityState.FailedNoEffect =>
                throw new OperationIdentityConflictException(identity.SafeErrorCode ?? "The operation failed without an effect."),
            _ => throw new InvalidOperationException("The operation identity is in an unsupported state."),
        };
    }
}
