using InventoryX.Domain.Models.Tenancy;

namespace InventoryX.Application.Services;

public sealed record PlanChangePreviewDecision(
    string SelectionStatus,
    PaymentIntentPurpose? Purpose,
    string? ReasonCode = null,
    IReadOnlyList<string>? Alternatives = null,
    string? ContactAction = null);

public static class PlanChangePreviewPolicy
{
    public static PlanChangePreviewDecision Evaluate(
        PlanDefinition current,
        BillingCycle currentCycle,
        PlanDefinition target,
        BillingCycle targetCycle,
        SubscriptionStatus status)
    {
        if (!target.IsActive || !Enum.IsDefined(targetCycle))
            return new("blocked", null, "plan_unavailable", ["Choose an active published plan."]);
        if (target.Id == current.Id && targetCycle == currentCycle)
            return new("no_change", null);
        if (target.Tier == PlanTier.Enterprise)
            return new("contact_sales", null, ContactAction: "Contact sales to review a suitable plan.");

        if (status is SubscriptionStatus.PastDue or SubscriptionStatus.ReadOnly)
            return new("blocked", null, "billing_recovery_required", ["Recover the outstanding subscription balance."]);

        if (status is SubscriptionStatus.Trialing or SubscriptionStatus.Cancelled or SubscriptionStatus.PurgePending ||
            (status == SubscriptionStatus.Active && current.Tier == PlanTier.Free))
            return new("reviewable", PaymentIntentPurpose.Initial);

        if ((int)target.Tier > (int)current.Tier)
        {
            if (targetCycle != currentCycle)
                return new("blocked", null, "combined_upgrade_cycle_unsupported",
                    ["Review an upgrade on the current billing cycle.", "Review the billing-cycle change after the upgrade."]);
            return new("reviewable", PaymentIntentPurpose.Upgrade);
        }

        if ((int)target.Tier < (int)current.Tier)
            return new("reviewable", PaymentIntentPurpose.Downgrade);

        if (target.Id == current.Id && targetCycle != currentCycle)
            return new("reviewable", PaymentIntentPurpose.CycleSwitch);

        return new("blocked", null, "unsupported_plan_change", ["Choose a different published plan or billing cycle."]);
    }
}
