namespace InventoryX.Domain.Models.Tenancy;

/// <summary>Evaluates billing deadlines at the instant access is requested, independently of worker timing.</summary>
public static class SubscriptionAccessPolicy
{
    public static SubscriptionStatus EffectiveStatus(Subscription subscription, DateTime now)
    {
        if (subscription.Status is SubscriptionStatus.Cancelled or SubscriptionStatus.PurgePending)
            return subscription.Status;
        if (subscription.CancelledAt is { } cancelledAt && cancelledAt <= now)
            return SubscriptionStatus.Cancelled;
        if (subscription.Status == SubscriptionStatus.PastDue &&
            (subscription.GraceExpiresAt is null || subscription.GraceExpiresAt <= now))
            return SubscriptionStatus.ReadOnly;
        return subscription.Status;
    }

    public static bool CanPerformPaidMutations(Subscription subscription, DateTime now) =>
        EffectiveStatus(subscription, now) is not (SubscriptionStatus.ReadOnly or SubscriptionStatus.Cancelled or SubscriptionStatus.PurgePending);

    public static string? WriteBlockReason(Subscription subscription, DateTime now) =>
        EffectiveStatus(subscription, now) switch
        {
            SubscriptionStatus.ReadOnly => "Paid mutations are locked because payment recovery is required. Billing, invoices, viewing, and export remain available.",
            SubscriptionStatus.Cancelled or SubscriptionStatus.PurgePending => "Paid access has ended. Retained data remains viewable and exportable; the owner can reactivate through billing.",
            _ => null,
        };

    public static DateTime? AuthorizationDeadline(Subscription subscription)
    {
        DateTime? deadline = subscription.CancelledAt;
        void Include(DateTime? candidate)
        {
            if (candidate is not null && (deadline is null || candidate < deadline)) deadline = candidate;
        }
        if (subscription.Status == SubscriptionStatus.PastDue) Include(subscription.GraceExpiresAt);
        if (subscription.Status == SubscriptionStatus.Trialing) Include(subscription.TrialEndsAt);
        return deadline;
    }
}
