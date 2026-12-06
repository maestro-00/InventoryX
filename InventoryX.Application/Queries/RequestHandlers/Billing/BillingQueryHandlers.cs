using InventoryX.Application.Exceptions;
using InventoryX.Application.Queries.Requests.Billing;
using InventoryX.Application.Repository;
using InventoryX.Application.Services;
using InventoryX.Domain.Models.Tenancy;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Queries.RequestHandlers.Billing;

public sealed class GetBillingPlansQueryHandler(IAppDbContext context)
    : IRequestHandler<GetBillingPlansQuery, List<BillingPlanDto>>
{
    public async Task<List<BillingPlanDto>> Handle(GetBillingPlansQuery request, CancellationToken cancellationToken) =>
        (await context.PlanDefinitions.AsNoTracking().Where(plan => plan.IsActive)
            .ToListAsync(cancellationToken)).OrderBy(plan => plan.MonthlyPrice).Select(ToDto).ToList();

    internal static BillingPlanDto ToDto(PlanDefinition plan) => new(
        plan.Id, plan.Tier.ToString(), plan.Name, plan.MonthlyPrice, plan.AnnualPrice,
        plan.MaxLocations, plan.MaxUsers, plan.MaxProducts, plan.MaxRegisters, plan.MonthlySaleCap,
        new Dictionary<string, bool>
        {
            ["purchaseOrders"] = plan.PurchaseOrders,
            ["batchExpiry"] = plan.BatchExpiry,
            ["serials"] = plan.Serials,
            ["multiCurrency"] = plan.MultiCurrency,
            ["customRoles"] = plan.CustomRoles,
            ["advancedReports"] = plan.AdvancedReports,
            ["integrations"] = plan.Integrations,
        }, "GHS", Math.Max(0m, plan.MonthlyPrice * 12m - plan.AnnualPrice),
        plan.Tier == PlanTier.Enterprise);
}

public sealed class GetBillingPaymentIntentsQueryHandler(IAppDbContext context)
    : IRequestHandler<GetBillingPaymentIntentsQuery, List<BillingPaymentIntentDto>>
{
    public async Task<List<BillingPaymentIntentDto>> Handle(
        GetBillingPaymentIntentsQuery request, CancellationToken cancellationToken)
    {
        var cutoff = DateTime.UtcNow.AddDays(-30);
        var pending = await context.PaymentIntents.AsNoTracking()
            .Where(intent => intent.Status == PaymentIntentStatus.Pending)
            .ToListAsync(cancellationToken);
        var recentTerminal = await context.PaymentIntents.AsNoTracking()
            .Where(intent => intent.CreatedAt >= cutoff && intent.Status != PaymentIntentStatus.Pending)
            .OrderByDescending(intent => intent.CreatedAt)
            .Take(100)
            .ToListAsync(cancellationToken);
        var intents = pending.Concat(recentTerminal)
            .OrderByDescending(intent => intent.CreatedAt)
            .ToList();
        var ids = intents.Select(intent => intent.Id).ToArray();
        var attempts = await context.PaymentAttempts.AsNoTracking()
            .Where(attempt => ids.Contains(attempt.PaymentIntentId))
            .OrderByDescending(attempt => attempt.InitiatedAt)
            .ToListAsync(cancellationToken);
        var latestByIntent = attempts.GroupBy(attempt => attempt.PaymentIntentId)
            .ToDictionary(group => group.Key, group => group.First());
        return intents.Select(intent => new BillingPaymentIntentDto(
            intent.Id,
            intent.Purpose.ToString(),
            intent.Status switch
            {
                PaymentIntentStatus.Pending when latestByIntent.GetValueOrDefault(intent.Id)?.Status ==
                    PaymentAttemptStatus.AwaitingApproval => "awaiting_approval",
                PaymentIntentStatus.Pending when latestByIntent.GetValueOrDefault(intent.Id)?.Status ==
                    PaymentAttemptStatus.Unknown => "unknown",
                PaymentIntentStatus.Pending => "pending",
                PaymentIntentStatus.Succeeded => "succeeded",
                PaymentIntentStatus.Failed => "failed",
                PaymentIntentStatus.Cancelled => "cancelled",
                PaymentIntentStatus.Superseded => "superseded",
                _ => "pending",
            },
            intent.TotalAmount,
            intent.Currency,
            intent.CreatedAt,
            intent.SettledAt))
            .ToList();
    }
}

public sealed class GetCurrentBillingSubscriptionQueryHandler(IAppDbContext context)
    : IRequestHandler<GetCurrentBillingSubscriptionQuery, BillingSubscriptionDto>
{
    public async Task<BillingSubscriptionDto> Handle(GetCurrentBillingSubscriptionQuery request, CancellationToken cancellationToken)
    {
        var subscription = await context.Subscriptions.AsNoTracking().Include(item => item.Plan)
            .OrderByDescending(item => item.CreatedAt).FirstOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException("Subscription not found.");
        var sales = await BillingUsageReader.CurrentAsync(context, UsageMetric.SalesThisMonth, subscription.TenantId, cancellationToken);
        var locations = await BillingUsageReader.CurrentAsync(context, UsageMetric.Locations, subscription.TenantId, cancellationToken);
        var users = await BillingUsageReader.CurrentAsync(context, UsageMetric.Users, subscription.TenantId, cancellationToken);
        var products = await BillingUsageReader.CurrentAsync(context, UsageMetric.Products, subscription.TenantId, cancellationToken);
        var registers = await BillingUsageReader.CurrentAsync(context, UsageMetric.Registers, subscription.TenantId, cancellationToken);
        var plan = subscription.Plan ?? throw new NotFoundException("Subscription plan not found.");
        var activeMethod = subscription.CurrentPaymentMethodId is { } methodId
            ? await context.PaymentMethods.AsNoTracking().SingleOrDefaultAsync(method =>
                method.Id == methodId && method.Status == PaymentMethodStatus.Active, cancellationToken)
            : null;
        var scheduled = await context.ScheduledSubscriptionChanges.AsNoTracking()
            .Where(change => change.SubscriptionId == subscription.Id && change.Status == ScheduledChangeStatus.Scheduled)
            .OrderByDescending(change => change.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        var now = DateTime.UtcNow;
        var effectiveStatus = SubscriptionAccessPolicy.EffectiveStatus(subscription, now);
        var nextRenewalAt = subscription.CancelledAt is null && effectiveStatus is SubscriptionStatus.Active or SubscriptionStatus.PastDue
            ? subscription.CurrentPeriodEnd : (DateTime?)null;
        decimal? nextRenewalAmount = nextRenewalAt is null ? null :
            subscription.BillingCycle == BillingCycle.Annual ? plan.AnnualPrice : plan.MonthlyPrice;
        var prepaid = await context.BillingPeriods.AsNoTracking().Where(period =>
                period.SubscriptionId == subscription.Id && period.Status == BillingPeriodStatus.Paid &&
                period.EndAt == subscription.CurrentPeriodEnd && period.StartAt > subscription.CurrentPeriodStart)
            .OrderByDescending(period => period.StartAt).FirstOrDefaultAsync(cancellationToken);
        if (nextRenewalAt is not null && prepaid is not null)
        {
            var renewalPlan = await context.PlanDefinitions.AsNoTracking()
                .SingleAsync(item => item.Id == prepaid.PlanDefinitionId, cancellationToken);
            nextRenewalAmount = prepaid.Cycle == BillingCycle.Annual ? renewalPlan.AnnualPrice : renewalPlan.MonthlyPrice;
        }
        if (nextRenewalAt is not null && scheduled is not null && scheduled.Kind != ScheduledChangeKind.Cancel &&
            scheduled.EffectiveAt == subscription.CurrentPeriodEnd)
            nextRenewalAmount = scheduled.QuotedNextPeriodAmount;
        return new BillingSubscriptionDto(subscription.Id, plan.Name, effectiveStatus.ToString(), subscription.BillingCycle.ToString(),
            subscription.CurrentPeriodStart, subscription.CurrentPeriodEnd, subscription.TrialEndsAt, subscription.GraceExpiresAt,
            subscription.CancelledAt, subscription.PurgeAt,
            [
                new UsageVsLimitDto("salesThisMonth", sales, plan.MonthlySaleCap),
                new UsageVsLimitDto("locations", locations, plan.MaxLocations),
                new UsageVsLimitDto("users", users, plan.MaxUsers),
                new UsageVsLimitDto("products", products, plan.MaxProducts),
                new UsageVsLimitDto("registers", registers, plan.MaxRegisters),
            ], nextRenewalAt, nextRenewalAmount,
            activeMethod is null ? null : new BillingMethodSummaryDto(activeMethod.Id,
                activeMethod.Kind == PaymentMethodKind.Card ? "card" : "mobile_money",
                activeMethod.Provider, activeMethod.MaskedIdentifier, activeMethod.Brand,
                activeMethod.ExpiryMonth, activeMethod.ExpiryYear, activeMethod.RenewalMode.ToString()),
            SubscriptionAccessPolicy.CanPerformPaidMutations(subscription, now),
            SubscriptionAccessPolicy.WriteBlockReason(subscription, now),
            scheduled?.Id, scheduled?.Kind.ToString(), scheduled?.EffectiveAt,
            effectiveStatus is SubscriptionStatus.PastDue or SubscriptionStatus.ReadOnly
                ? (await context.BillingPeriods.AsNoTracking().Where(p => p.SubscriptionId == subscription.Id &&
                    p.Status != BillingPeriodStatus.Paid && p.Status != BillingPeriodStatus.Waived)
                    .OrderByDescending(p => p.StartAt).Select(p => (decimal?)p.TotalAmount).FirstOrDefaultAsync(cancellationToken)
                    ?? (subscription.BillingCycle == BillingCycle.Annual ? plan.AnnualPrice : plan.MonthlyPrice)) : null,
            subscription.LastChargeAttemptAt, subscription.FailedChargeAttempts,
            effectiveStatus == SubscriptionStatus.PastDue ? "retrying" : effectiveStatus == SubscriptionStatus.ReadOnly ? "locked" : null);
    }
}

public sealed class GetBillingPaymentMethodsQueryHandler(IAppDbContext context)
    : IRequestHandler<GetBillingPaymentMethodsQuery, List<BillingPaymentMethodDto>>
{
    public async Task<List<BillingPaymentMethodDto>> Handle(GetBillingPaymentMethodsQuery request,
        CancellationToken cancellationToken) =>
        await context.PaymentMethods.AsNoTracking()
            .Where(method => method.Status == PaymentMethodStatus.Active ||
                method.Status == PaymentMethodStatus.Pending)
            .OrderByDescending(method => method.CreatedAt)
            .Select(method => new BillingPaymentMethodDto(method.Id,
                method.Kind == PaymentMethodKind.Card ? "card" : "mobile_money",
                method.Status.ToString(), method.Provider, method.MaskedIdentifier,
                method.Brand, method.ExpiryMonth, method.ExpiryYear,
                method.RenewalMode.ToString()))
            .ToListAsync(cancellationToken);
}
