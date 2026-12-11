using InventoryX.Application.Repository;
using InventoryX.Domain.Models.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Services;

internal sealed record BillingRecoveryTerms(
    DateTime Anchor, DateTime StartAt, DateTime EndAt, decimal PlanPrice, BillingPeriod? Period)
{
    public decimal TotalAmount => Period?.Status is BillingPeriodStatus.Paid or BillingPeriodStatus.Waived
        ? 0m : Period?.TotalAmount ?? PlanPrice;

    public static async Task<BillingRecoveryTerms> ReadAsync(
        IAppDbContext context, Subscription subscription, PlanDefinition plan, DateTime now,
        CancellationToken cancellationToken)
    {
        var anchor = subscription.BillingAnchor == default ? subscription.CurrentPeriodStart : subscription.BillingAnchor;
        var bounds = BillingPeriodService.Containing(new DateTimeOffset(DateTime.SpecifyKind(anchor, DateTimeKind.Utc)),
            subscription.BillingCycle, new DateTimeOffset(now));
        var period = await context.BillingPeriods.AsNoTracking().SingleOrDefaultAsync(p =>
            p.SubscriptionId == subscription.Id && p.StartAt == bounds.StartAt.UtcDateTime &&
            p.Cycle == subscription.BillingCycle, cancellationToken);
        var price = BillingQuotePolicy.Money(subscription.BillingCycle == BillingCycle.Annual ? plan.AnnualPrice : plan.MonthlyPrice);
        return new BillingRecoveryTerms(anchor, bounds.StartAt.UtcDateTime, bounds.EndAt.UtcDateTime, price, period);
    }
}
