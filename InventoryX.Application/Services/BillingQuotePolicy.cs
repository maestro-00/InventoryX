using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Repository;
using InventoryX.Domain.Models.Tenancy;

namespace InventoryX.Application.Services;

/// <summary>Validates a quoted owner action against the authoritative paid state.</summary>
public static class BillingQuotePolicy
{
    public static decimal Money(decimal amount) => decimal.Round(amount, 2, MidpointRounding.AwayFromZero);

    public static void Validate(Subscription subscription, PlanDefinition current, PlanDefinition target,
        BillingCycle cycle, PaymentIntentPurpose purpose, DateTime now)
    {
        if (!Enum.IsDefined(cycle) || !target.IsActive || target.Tier == PlanTier.Enterprise)
            throw new ConflictException("Choose a published self-service plan and billing cycle.");
        if (purpose == PaymentIntentPurpose.Initial)
        {
            if (SubscriptionAccessPolicy.EffectiveStatus(subscription, now) is
                SubscriptionStatus.PastDue or SubscriptionStatus.ReadOnly)
                throw new ConflictException("Recover the outstanding subscription balance before choosing a plan.");

            var retained = SubscriptionAccessPolicy.EffectiveStatus(subscription, now) is SubscriptionStatus.Cancelled or SubscriptionStatus.PurgePending;
            if (target.Tier == PlanTier.Free || (retained && (subscription.PurgeAt is null || subscription.PurgeAt <= now)) ||
                !(subscription.Status == SubscriptionStatus.Trialing || retained ||
                  (subscription.Status == SubscriptionStatus.Active && current.Tier == PlanTier.Free)))
                throw new ConflictException("This purchase quote no longer matches your subscription. Refresh billing and request a new quote.");
            return;
        }
        if (purpose is not (PaymentIntentPurpose.Upgrade or PaymentIntentPurpose.Downgrade or PaymentIntentPurpose.CycleSwitch) ||
            subscription.Status != SubscriptionStatus.Active || current.Tier == PlanTier.Free ||
            subscription.CurrentPeriodEnd <= now || subscription.CurrentPeriodStart >= subscription.CurrentPeriodEnd)
            throw new ConflictException("Recover or activate your paid subscription before requesting this change.");
        if (subscription.CancelledAt is not null)
            throw new ConflictException("Reverse the scheduled cancellation before requesting a plan change.");
        var valid = purpose switch
        {
            PaymentIntentPurpose.Upgrade => (int)target.Tier > (int)current.Tier && cycle == subscription.BillingCycle,
            PaymentIntentPurpose.Downgrade => (int)target.Tier < (int)current.Tier,
            PaymentIntentPurpose.CycleSwitch => target.Id == current.Id && cycle != subscription.BillingCycle,
            _ => false,
        };
        if (!valid)
            throw new ConflictException("The requested change does not match your current plan or cycle. Request the appropriate change quote.");
    }

    public static string SnapshotVersion(Subscription subscription, PlanDefinition current, PlanDefinition target,
        BillingCycle cycle, PaymentIntentPurpose purpose)
    {
        var snapshot = JsonSerializer.Serialize(new
        {
            source = new
            {
                subscription.PlanDefinitionId,
                subscription.BillingCycle,
                subscription.Status,
                start = subscription.CurrentPeriodStart.Ticks,
                end = subscription.CurrentPeriodEnd.Ticks,
                cancelled = subscription.CancelledAt?.Ticks,
                purge = subscription.PurgeAt?.Ticks,
                subscription.PendingPlanDefinitionId,
                current.MonthlyPrice,
                current.AnnualPrice
            },
            target = new
            {
                target.Id,
                target.Tier,
                cycle,
                target.MonthlyPrice,
                target.AnnualPrice,
                target.MaxProducts,
                target.MaxUsers,
                target.MaxLocations,
                target.MaxRegisters,
                target.MonthlySaleCap,
                target.PurchaseOrders,
                target.BatchExpiry,
                target.Serials,
                target.MultiCurrency,
                target.CustomRoles,
                target.AdvancedReports,
                target.Integrations
            },
            purpose,
        });
        return "v2:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(snapshot)));
    }

    public static async Task<List<string>> ExceededLimitsAsync(IAppDbContext context, Guid tenantId,
        PlanDefinition target, CancellationToken cancellationToken)
    {
        var limits = new (string Name, UsageMetric Metric, int? Limit)[]
        {
            ("products", UsageMetric.Products, target.MaxProducts),
            ("locations", UsageMetric.Locations, target.MaxLocations),
            ("users", UsageMetric.Users, target.MaxUsers),
            ("registers", UsageMetric.Registers, target.MaxRegisters),
            ("salesThisMonth", UsageMetric.SalesThisMonth, target.MonthlySaleCap),
        };
        var exceeded = new List<string>();
        foreach (var (name, metric, limit) in limits)
            if (limit is not null && await BillingUsageReader.CurrentAsync(context, metric, tenantId, cancellationToken) > limit)
                exceeded.Add(name);
        return exceeded;
    }
}
