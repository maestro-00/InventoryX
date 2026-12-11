using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Infrastructure.Services;

internal static class BillingRetentionPolicy
{
    public static async Task ProcessAsync(AppDbContext context, Subscription subscription, DateTime now, CancellationToken cancellationToken)
    {
        if (subscription.CancelledAt is not { } ended || ended > now || subscription.PurgeAt is not { } deadline) return;
        var originalDeadline = deadline;
        var previouslyAccepted = subscription.RetentionWarningAcceptedAt is not null;
        var floor = ended.AddDays(90);
        if (deadline < floor)
        {
            subscription.PurgeAt = deadline = floor;
            subscription.RetentionWarningAcceptedAt = null;
        }
        var accepted = subscription.RetentionWarningAcceptedAt;
        if (accepted is { } acceptedAt && deadline < acceptedAt.AddDays(7))
        {
            subscription.PurgeAt = deadline = acceptedAt.AddDays(8);
            subscription.RetentionWarningAcceptedAt = accepted = null;
            BillingMetrics.RetentionPostponements.Add(1);

        }
        if (accepted is null && deadline <= now.AddDays(7))
        {
            // Leave a delivery buffer. No deletion is eligible until this exact deadline's owner warning is accepted.
            subscription.PurgeAt = deadline = new[] { floor, now.AddDays(8), deadline }.Max();
            BillingMetrics.RetentionPostponements.Add(1);
        }
        if (deadline != originalDeadline && previouslyAccepted)
            await BillingNoticeDelivery.QueueAsync(context, subscription,
                $"billing:retention-corrected:{subscription.Id:N}:{Utc(deadline):O}", "Data deletion deadline postponed",
                $"Your corrected UTC deletion deadline is {Utc(deadline):O}. Export retained data at /settings/billing.",
                now, cancellationToken, includeBillingContact: false);
        if (accepted is null && deadline <= now.AddDays(8))
            await BillingNoticeDelivery.QueueAsync(context, subscription,
                $"billing:retention-warning:{subscription.Id:N}:{Utc(deadline):O}", "Your InventoryX data retention deadline",
                $"Export your retained data before the UTC deletion deadline {Utc(deadline):O} at /settings/billing. " +
                "A late warning postpones deletion so you always have at least seven days after delivery acceptance.",
                now, cancellationToken, includeBillingContact: false);
        if (subscription.Status != SubscriptionStatus.PurgePending || deadline > now || accepted is null || accepted.Value.AddDays(7) > now) return;
        var key = $"billing:purge:{subscription.Id:N}:{Utc(deadline):O}";
        if (!context.OutboxMessages.Local.Any(m => m.IdempotencyKey == key) &&
            !await context.OutboxMessages.AnyAsync(m => m.IdempotencyKey == key, cancellationToken))
            context.OutboxMessages.Add(new OutboxMessage
            {
                TenantId = subscription.TenantId,
                Type = "tenant.purge.requested",
                IdempotencyKey = key,
                Payload = "{}",
                OccurredAt = now,
                AvailableAt = now
            });
    }

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
