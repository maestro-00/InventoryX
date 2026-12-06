using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Repository;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Common;
using InventoryX.Domain.Models.Purchasing;
using InventoryX.Domain.Models.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Presentation.Contracts;

public sealed record GuardedPurchasingWriteResult<T>(T Result, string Version, Guid OperationId);

public static class GuardedPurchasingOperationExecutor
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<GuardedPurchasingWriteResult<T>> ExecuteAsync<T>(
        IAppDbContext context, ITenantContext tenant, HttpRequest request, HttpResponse response,
        string operationKind, string idempotencyKey, object payload, Guid parentId, bool receiptParent,
        Func<Task<T>> effect, bool touchParent = false, CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                return await ExecuteOnceAsync(context, tenant, request, response, operationKind, idempotencyKey,
                    payload, parentId, receiptParent, effect, touchParent, cancellationToken);
            }
            catch (Exception error) when (attempt < 2 && IsTransientDatabaseContention(error))
            {
                // A concurrent request may have inserted and committed this same key
                // after our initial lookup. Drop rolled-back tracked state, back off,
                // and retry so the next transaction can replay the saved result.
                context.DiscardChanges();
                await Task.Delay(TimeSpan.FromMilliseconds(25 * (1 << attempt)), cancellationToken);
            }
        }

        throw new InvalidOperationException("The purchasing operation retry loop ended unexpectedly.");
    }

    private static async Task<GuardedPurchasingWriteResult<T>> ExecuteOnceAsync<T>(
        IAppDbContext context, ITenantContext tenant, HttpRequest request, HttpResponse response,
        string operationKind, string idempotencyKey, object payload, Guid parentId, bool receiptParent,
        Func<Task<T>> effect, bool touchParent, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 200)
            throw new FluentValidation.ValidationException("A valid Idempotency-Key is required.");
        var expectedVersion = ConcurrencyHeaders.RequireExpectedVersion(request);
        var tenantId = tenant.TenantId ?? throw new ConflictException("A tenant is required for purchasing writes.");
        var actorId = tenant.UserId;
        if (string.IsNullOrWhiteSpace(actorId)) throw new ConflictException("An authenticated actor is required.");
        var payloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new { parentId, payload }, JsonOptions))));

        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var existing = await context.OperationIdentities.SingleOrDefaultAsync(item =>
            item.TenantId == tenantId && item.ActorId == actorId && item.OperationKind == operationKind && item.Key == idempotencyKey,
            cancellationToken);
        if (existing is not null)
        {
            if (existing.PayloadHash != payloadHash)
                throw new OperationIdentityConflictException("The Idempotency-Key was already used for a different purchasing request.");
            if (existing.State != OperationIdentityState.Completed || existing.ResultJson is null)
                throw new ConflictException("The purchasing operation is still being resolved. Check operation status before retrying.");
            var replay = JsonSerializer.Deserialize<GuardedPurchasingWriteResult<T>>(existing.ResultJson, JsonOptions)
                ?? throw new ConflictException("The saved purchasing operation result is unavailable.");
            await transaction.CommitAsync(cancellationToken);
            ConcurrencyHeaders.SetResponseVersion(response, replay.Version);
            response.Headers.Location = $"/api/v2/operations/{replay.OperationId:D}";
            return replay;
        }

        var identity = new OperationIdentity
        {
            ActorId = actorId,
            OperationKind = operationKind,
            Key = idempotencyKey,
            PayloadHash = payloadHash,
            State = OperationIdentityState.InProgress,
            NextPollDelayMs = 750,
        };
        context.OperationIdentities.Add(identity);
        await context.SaveChangesAsync(cancellationToken);

        var currentVersion = await ReadVersionAsync(context, parentId, receiptParent, cancellationToken);
        ConcurrencyHeaders.EnsureCurrentVersion(expectedVersion, currentVersion);
        var result = await effect();

        if (touchParent)
        {
            if (receiptParent)
            {
                var receipt = await context.GoodsReceipts.SingleAsync(item => item.Id == parentId, cancellationToken);
                receipt.UpdatedAt = DateTime.UtcNow;
            }
            else
            {
                var order = await context.PurchaseOrders.SingleAsync(item => item.Id == parentId, cancellationToken);
                order.UpdatedAt = DateTime.UtcNow;
            }
            await context.SaveChangesAsync(cancellationToken);
        }

        var nextVersion = await ReadVersionAsync(context, parentId, receiptParent, cancellationToken);
        var responseBody = new GuardedPurchasingWriteResult<T>(result, nextVersion, identity.Id);
        identity.State = OperationIdentityState.Completed;
        identity.ResultReferenceType = receiptParent ? "GoodsReceipt" : "PurchaseOrder";
        identity.ResultReferenceId = parentId.ToString("D");
        identity.ResultJson = JsonSerializer.Serialize(responseBody, JsonOptions);
        identity.ResultStatusCode = StatusCodes.Status200OK;
        identity.NextPollDelayMs = null;
        identity.UpdatedAtUtc = DateTime.UtcNow;
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        ConcurrencyHeaders.SetResponseVersion(response, nextVersion);
        response.Headers.Location = $"/api/v2/operations/{identity.Id:D}";
        return responseBody;
    }

    private static bool IsTransientDatabaseContention(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            var typeName = current.GetType().Name;
            var sqlState = current.GetType().GetProperty("SqlState")?.GetValue(current) as string;
            if (typeName == "PostgresException" && sqlState is "23505" or "40001" or "40P01")
                return true;
            if (typeName == "NpgsqlException" && current.GetType().GetProperty("IsTransient")?.GetValue(current) is true)
                return true;
            if (typeName == "SqliteException" &&
                current.GetType().GetProperty("SqliteErrorCode")?.GetValue(current) is int sqliteCode && sqliteCode is 5 or 6 or 19)
                return true;
        }
        return false;
    }

    private static async Task<string> ReadVersionAsync(IAppDbContext context, Guid id, bool receiptParent, CancellationToken ct)
    {
        var rowVersion = receiptParent
            ? await context.GoodsReceipts.AsNoTracking().Where(item => item.Id == id).Select(item => item.RowVersion).SingleOrDefaultAsync(ct)
            : await context.PurchaseOrders.AsNoTracking().Where(item => item.Id == id).Select(item => item.RowVersion).SingleOrDefaultAsync(ct);
        if (rowVersion is null || rowVersion.Length == 0)
            throw new ConflictException("The purchasing record has no current version token. Reload it before retrying.");
        return Convert.ToBase64String(rowVersion);
    }
}
