using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Repository;
using InventoryX.Domain.Models.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Services;

/// <summary>A durable, unique reservation saved with the ledger before any provider collection call.</summary>
public static class BillingCollectionReservation
{
    private static string Key(Guid subscriptionId) => $"__billing:collection:{subscriptionId:N}";

    public static Task<bool> IsHeldAsync(IAppDbContext context, Guid subscriptionId, CancellationToken cancellationToken) =>
        context.BillingIdempotencyRecords.AsNoTracking().AnyAsync(r => r.Key == Key(subscriptionId), cancellationToken);

    public static async Task AcquireAsync(IAppDbContext context, PaymentIntent intent, CancellationToken cancellationToken)
    {
        if (await IsHeldAsync(context, intent.SubscriptionId, cancellationToken))
            throw new ConflictException("A payment is already awaiting confirmation. Check billing status before retrying.");
        context.BillingIdempotencyRecords.Add(new BillingIdempotencyRecord
        {
            TenantId = intent.TenantId,
            Key = Key(intent.SubscriptionId),
            RequestHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(intent.Id.ToString("N")))),
            ResponseJson = JsonSerializer.Serialize(intent.Id),
            CompletedAt = DateTime.UtcNow,
        });
    }

    public static async Task ReleaseAsync(IAppDbContext context, PaymentIntent intent, CancellationToken cancellationToken)
    {
        var reservation = await context.BillingIdempotencyRecords.SingleOrDefaultAsync(
            r => r.Key == Key(intent.SubscriptionId), cancellationToken);
        // A delayed outcome for an older intent must never release a newer collection.
        if (reservation is not null && reservation.ResponseJson == JsonSerializer.Serialize(intent.Id))
            context.BillingIdempotencyRecords.Remove(reservation);
    }
}
