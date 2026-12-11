using InventoryX.Application.Commands.Requests.Billing;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Repository;
using InventoryX.Application.Services;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Tenancy;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Commands.RequestHandlers.Billing;

public sealed class PreviewPlanChangeCommandHandler(
    IAppDbContext context,
    ITenantContext tenantContext,
    IRequestHandler<QuoteBillingCommand, BillingQuoteDto> quoteHandler) : IRequestHandler<PreviewPlanChangeCommand, PlanChangePreviewDto>
{
    public async Task<PlanChangePreviewDto> Handle(PreviewPlanChangeCommand request, CancellationToken cancellationToken)
    {
        if (tenantContext.TenantId is null || tenantContext.Role != "Owner")
            throw new UnauthorizedAccessException("Only the business owner can preview billing changes.");
        var subscription = await context.Subscriptions.SingleOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException("Subscription not found.");
        var current = subscription.Plan ?? await context.PlanDefinitions.SingleAsync(
            plan => plan.Id == subscription.PlanDefinitionId, cancellationToken);
        var target = await context.PlanDefinitions.SingleOrDefaultAsync(
            plan => plan.Id == request.TargetPlanId, cancellationToken)
            ?? throw new NotFoundException("Published plan not found.");

        var decision = PlanChangePreviewPolicy.Evaluate(current, subscription.BillingCycle, target,
            request.BillingCycle, subscription.Status);
        var currentTerms = Terms(current, subscription.BillingCycle);
        var targetTerms = Terms(target, request.BillingCycle);

        if (decision.SelectionStatus != "reviewable" || decision.Purpose is null)
            return new PlanChangePreviewDto(decision.SelectionStatus, null, currentTerms, targetTerms,
                ReasonCode: decision.ReasonCode, Alternatives: decision.Alternatives,
                ContactAction: decision.ContactAction);

        try
        {
            // Invoke the quote handler inside the preview idempotency transaction. Sending
            // another idempotent request with the same key would create a nested ledger row.
            var quote = await quoteHandler.Handle(new QuoteBillingCommand(target.Id, request.BillingCycle,
                decision.Purpose.Value, request.IdempotencyKey), cancellationToken);
            var scheduled = decision.Purpose is PaymentIntentPurpose.Downgrade or PaymentIntentPurpose.CycleSwitch;
            return new PlanChangePreviewDto("reviewable", decision.Purpose.Value.ToString(), currentTerms,
                targetTerms, quote.QuoteId, quote.ExpiresAt, quote.BaseAmount, quote.TaxAmount,
                quote.ProrationCredit, quote.TotalAmount, quote.EffectiveAt, quote.NextRenewalAt,
                quote.NextRenewalTotal, quote.ExceededLimits, quote.RequiresAcknowledgement,
                scheduled ? "schedule" : "pay", scheduled ? "POST /api/v2/billing/changes" : "POST /api/v2/billing/purchase");
        }
        catch (ConflictException)
        {
            return new PlanChangePreviewDto("blocked", null, currentTerms, targetTerms,
                ReasonCode: "selection_not_supported", Alternatives: ["Refresh billing and choose a currently supported plan change."]);
        }
    }

    private static PlanChangeTermsDto Terms(PlanDefinition plan, BillingCycle cycle) => new(
        plan.Id, plan.Name, plan.Tier.ToString(), cycle.ToString(),
        BillingQuotePolicy.Money(cycle == BillingCycle.Annual ? plan.AnnualPrice : plan.MonthlyPrice), "GHS",
        new Dictionary<string, bool>
        {
            ["purchaseOrders"] = plan.PurchaseOrders,
            ["batchExpiry"] = plan.BatchExpiry,
            ["serials"] = plan.Serials,
            ["multiCurrency"] = plan.MultiCurrency,
            ["customRoles"] = plan.CustomRoles,
            ["advancedReports"] = plan.AdvancedReports,
            ["integrations"] = plan.Integrations,
        });
}
