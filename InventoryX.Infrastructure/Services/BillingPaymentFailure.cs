using InventoryX.Application.Services;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Infrastructure.Services;

/// <summary>Applies only a matching provider-confirmed failure; unknown outcomes remain collectible.</summary>
internal static class BillingPaymentFailure
{
    public static async Task ApplyAsync(AppDbContext context, PaymentAttempt attempt, DateTime now, CancellationToken cancellationToken)
    {
        var intent = await context.PaymentIntents.SingleAsync(i => i.Id == attempt.PaymentIntentId, cancellationToken);
        if (intent.Status is PaymentIntentStatus.Succeeded or PaymentIntentStatus.Superseded or PaymentIntentStatus.Cancelled
            || attempt.Status is PaymentAttemptStatus.Succeeded or PaymentAttemptStatus.Failed) return;
        var subscription = await context.Subscriptions.SingleAsync(s => s.Id == intent.SubscriptionId, cancellationToken);
        var wasUnpaid = subscription.Status is SubscriptionStatus.PastDue or SubscriptionStatus.ReadOnly;
        attempt.MarkFailed(now, "provider_failed");
        intent.MarkFailed();
        await BillingCollectionReservation.ReleaseAsync(context, intent, cancellationToken);
        if (attempt.PaymentMethodId is { } methodId)
        {
            var method = await context.PaymentMethods.SingleAsync(m => m.Id == methodId, cancellationToken);
            // A declined charge does not revoke an already verified reusable method.
            if (method.Status == PaymentMethodStatus.Pending) method.Invalidate();
        }
        if (intent.Purpose == PaymentIntentPurpose.Renewal && intent.BillingPeriodId is { } periodId)
        {
            var period = await context.BillingPeriods.SingleAsync(p => p.Id == periodId, cancellationToken);
            if (period.Status is not (BillingPeriodStatus.Paid or BillingPeriodStatus.Waived)
                && period.StartAt <= now && period.EndAt > subscription.CurrentPeriodEnd
                && subscription.Status is SubscriptionStatus.Active or SubscriptionStatus.PastDue
                && !(subscription.CancelledAt <= now))
            {
                period.MarkPastDue();
                SubscriptionStateMachine.RecordChargeFailure(subscription, period.StartAt);
                subscription.LastChargeAttemptAt = now;
                SubscriptionStateMachine.ExhaustGrace(subscription, now);
            }
        }
        var noticeKey = intent.Purpose == PaymentIntentPurpose.Renewal
            ? $"billing:failure:{subscription.Id:N}:{subscription.GraceExpiresAt:O}" : $"billing:failure:{intent.Id:N}";
        await BillingNoticeDelivery.QueueAsync(context, subscription, noticeKey,
            "Payment recovery required", $"Payment of {intent.TotalAmount} {intent.Currency} failed. " +
            $"Deadline: {subscription.GraceExpiresAt:O}. Review payment and recover at /settings/billing.", now, cancellationToken);
        if (wasUnpaid && intent.Purpose == PaymentIntentPurpose.Renewal)
            await BillingNoticeDelivery.QueueAsync(context, subscription, $"billing:retry:{attempt.Id:N}",
                "Billing retry update", $"The retry of {intent.TotalAmount} {intent.Currency} failed. " +
                $"Deadline: {subscription.GraceExpiresAt:O}. Recover at /settings/billing.", now, cancellationToken);
    }
}
