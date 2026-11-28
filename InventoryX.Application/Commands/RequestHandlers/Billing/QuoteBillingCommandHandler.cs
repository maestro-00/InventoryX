using InventoryX.Application.Commands.Requests.Billing;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Repository;
using InventoryX.Application.Services;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Tenancy;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Commands.RequestHandlers.Billing;

public sealed class QuoteBillingCommandHandler(IAppDbContext context, ITenantContext tenantContext)
    : IRequestHandler<QuoteBillingCommand, BillingQuoteDto>
{
    public async Task<BillingQuoteDto> Handle(QuoteBillingCommand request, CancellationToken cancellationToken)
    {
        if (tenantContext.TenantId is null || tenantContext.Role != "Owner")
            throw new UnauthorizedAccessException("Only the business owner can quote billing changes.");
        var subscription = await context.Subscriptions.SingleOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException("Subscription not found.");
        var plan = await context.PlanDefinitions.SingleOrDefaultAsync(p => p.Id == request.TargetPlanId && p.IsActive,
            cancellationToken) ?? throw new NotFoundException("Published plan not found.");
        var price = request.BillingCycle == BillingCycle.Annual ? plan.AnnualPrice : plan.MonthlyPrice;
        if (price <= 0 && !(plan.Tier == PlanTier.Free && request.Purpose == PaymentIntentPurpose.Downgrade))
            throw new ConflictException("The selected plan has no published price.");
        var now = DateTime.UtcNow;
        var prepaid = request.Purpose == PaymentIntentPurpose.Upgrade
            ? await BillingCoverageReader.PrepaidRenewalAsync(context, subscription, now, cancellationToken) : null;
        var upgradeEnd = prepaid?.StartAt ?? subscription.CurrentPeriodEnd;
        var prepaidPlan = prepaid is null ? null : await context.PlanDefinitions.SingleAsync(
            item => item.Id == prepaid.PlanDefinitionId, cancellationToken);
        var isScheduled = request.Purpose is PaymentIntentPurpose.Downgrade or PaymentIntentPurpose.CycleSwitch;
        var currentPlan = subscription.Plan ?? await context.PlanDefinitions.SingleAsync(p => p.Id == subscription.PlanDefinitionId, cancellationToken);
        BillingQuotePolicy.Validate(subscription, currentPlan, plan, request.BillingCycle, request.Purpose, now);
        var currentPrice = subscription.BillingCycle == BillingCycle.Annual ? currentPlan.AnnualPrice : currentPlan.MonthlyPrice;
        var nextRenewal = request.Purpose == PaymentIntentPurpose.Upgrade || isScheduled
            ? subscription.CurrentPeriodEnd
            : BillingPeriodService.Boundary(new DateTimeOffset(now), request.BillingCycle, 1).UtcDateTime;
        var effectiveAt = isScheduled ? subscription.CurrentPeriodEnd : now;
        var remainingRatio = upgradeEnd > subscription.CurrentPeriodStart
            ? Math.Clamp((decimal)(upgradeEnd - now).TotalSeconds /
                (decimal)(upgradeEnd - subscription.CurrentPeriodStart).TotalSeconds, 0m, 1m) : 0m;
        var prorationCredit = request.Purpose == PaymentIntentPurpose.Upgrade
            ? Math.Max(0m, currentPrice - price) * remainingRatio : 0m;
        var prorationCharge = request.Purpose == PaymentIntentPurpose.Upgrade
            ? Math.Max(0m, price - currentPrice) * remainingRatio : price;
        prorationCredit = BillingQuotePolicy.Money(prorationCredit);
        prorationCharge = BillingQuotePolicy.Money(prorationCharge);
        if (request.Purpose == PaymentIntentPurpose.Upgrade && prorationCharge <= 0)
            throw new ConflictException("The remaining upgrade charge is below one pesewa. Request the change after renewal.");
        var exceeded = request.Purpose == PaymentIntentPurpose.Downgrade
            ? await BillingQuotePolicy.ExceededLimitsAsync(context, subscription.TenantId, plan, cancellationToken)
            : [];
        // The catalogue currently has no billing-tax rate. Keep the explicit snapshot at zero
        // until a configured billing tax policy can supply an applicable rate.
        const decimal tax = 0m;
        var quote = new BillingQuote
        {
            TenantId = tenantContext.TenantId.Value,
            SubscriptionId = subscription.Id,
            TargetPlanDefinitionId = plan.Id,
            TargetCycle = request.BillingCycle,
            Purpose = request.Purpose,
            PriceVersion = BillingQuotePolicy.SnapshotVersion(subscription, currentPlan, plan, request.BillingCycle, request.Purpose),
            BaseAmount = prorationCharge,
            TaxAmount = tax,
            TotalAmount = prorationCharge + tax,
            ProrationCredit = prorationCredit,
            EffectiveAt = effectiveAt,
            NextRenewalAt = nextRenewal,
            NextRenewalTotal = BillingQuotePolicy.Money(prepaidPlan is null ? price + tax :
                prepaid!.Cycle == BillingCycle.Annual ? prepaidPlan.AnnualPrice : prepaidPlan.MonthlyPrice),
            ExpiresAt = now.AddMinutes(15),
            ExceededLimits = System.Text.Json.JsonSerializer.Serialize(exceeded),
            RequiresAcknowledgement = exceeded.Count > 0,
        };
        context.BillingQuotes.Add(quote);
        await context.SaveChangesAsync(cancellationToken);
        return new BillingQuoteDto(quote.Id, quote.ExpiresAt, quote.Currency, quote.BaseAmount,
            quote.TaxAmount, quote.TotalAmount, quote.ProrationCredit, quote.EffectiveAt, quote.NextRenewalAt,
            quote.NextRenewalTotal, exceeded, quote.RequiresAcknowledgement,
            request.Purpose == PaymentIntentPurpose.Upgrade ? upgradeEnd : null,
            prepaidPlan?.Name, prepaid?.Cycle.ToString());
    }

}
