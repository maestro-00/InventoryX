using InventoryX.Application.Repository;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Common;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Infrastructure.Services;

/// <summary>EF-backed storage for durable scoped mutation identity.</summary>
public sealed class OperationIdentityStore(IAppDbContext context) : IOperationIdentityStore
{
    public Task<OperationIdentity?> FindAsync(Guid tenantId, string actorId, string operationKind,
        string key, CancellationToken cancellationToken = default) =>
        context.OperationIdentities.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == tenantId && item.ActorId == actorId &&
                    item.OperationKind == operationKind && item.Key == key,
            cancellationToken);

    public Task<OperationIdentity?> FindByIdAsync(Guid tenantId, string actorId, Guid operationId,
        CancellationToken cancellationToken = default) =>
        context.OperationIdentities.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == tenantId && item.ActorId == actorId && item.Id == operationId,
            cancellationToken);

    public async Task<OperationIdentity> BeginAsync(OperationIdentity identity,
        CancellationToken cancellationToken = default)
    {
        identity.State = OperationIdentityState.InProgress;
        identity.UpdatedAtUtc = DateTime.UtcNow;
        context.OperationIdentities.Add(identity);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return identity;
        }
        catch (DbUpdateException)
        {
            if (context is DbContext dbContext)
                dbContext.Entry(identity).State = EntityState.Detached;
            var winner = await FindAsync(identity.TenantId, identity.ActorId,
                identity.OperationKind, identity.Key, cancellationToken);
            if (winner is null) throw;
            return winner;
        }
    }

    public async Task CompleteAsync(Guid operationId, string resultJson, int statusCode,
        CancellationToken cancellationToken = default)
    {
        await CompleteCoreAsync(operationId, resultJson, statusCode, null, null, cancellationToken);
    }

    public Task CompleteWithReferenceAsync(Guid operationId, string resultJson, int statusCode,
        string resultReferenceType, string resultReferenceId,
        CancellationToken cancellationToken = default) =>
        CompleteCoreAsync(operationId, resultJson, statusCode,
            resultReferenceType, resultReferenceId, cancellationToken);

    private async Task CompleteCoreAsync(Guid operationId, string resultJson, int statusCode,
        string? resultReferenceType, string? resultReferenceId, CancellationToken cancellationToken)
    {
        var identity = await context.OperationIdentities.SingleAsync(x => x.Id == operationId, cancellationToken);
        identity.State = OperationIdentityState.Completed;
        identity.ResultJson = resultJson;
        identity.ResultStatusCode = statusCode;
        identity.ResultReferenceType = resultReferenceType;
        identity.ResultReferenceId = resultReferenceId;
        identity.SafeErrorCode = null;
        identity.UpdatedAtUtc = DateTime.UtcNow;
        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task MarkFailedNoEffectAsync(Guid operationId, string safeErrorCode,
        CancellationToken cancellationToken = default)
    {
        var identity = await context.OperationIdentities.SingleAsync(x => x.Id == operationId, cancellationToken);
        identity.State = OperationIdentityState.FailedNoEffect;
        identity.SafeErrorCode = safeErrorCode;
        identity.UpdatedAtUtc = DateTime.UtcNow;
        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task MarkUnresolvedAsync(Guid operationId, int nextPollDelayMs,
        CancellationToken cancellationToken = default)
    {
        var identity = await context.OperationIdentities.SingleAsync(x => x.Id == operationId, cancellationToken);
        identity.State = OperationIdentityState.Unresolved;
        identity.NextPollDelayMs = Math.Clamp(nextPollDelayMs, 250, 30_000);
        identity.UpdatedAtUtc = DateTime.UtcNow;
        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task MarkAwaitingApprovalAsync(Guid operationId, int nextPollDelayMs,
        CancellationToken cancellationToken = default)
    {
        var identity = await context.OperationIdentities.SingleAsync(x => x.Id == operationId, cancellationToken);
        identity.State = OperationIdentityState.Unresolved;
        identity.SafeErrorCode = "approval_required";
        identity.NextPollDelayMs = Math.Clamp(nextPollDelayMs, 250, 30_000);
        identity.UpdatedAtUtc = DateTime.UtcNow;
        await context.SaveChangesAsync(cancellationToken);
    }
}
