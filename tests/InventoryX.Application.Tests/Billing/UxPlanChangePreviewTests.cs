using InventoryX.Application.Commands.RequestHandlers.Billing;
using InventoryX.Application.Commands.Requests.Billing;
using InventoryX.Application.Services;
using InventoryX.Application.Services.IServices;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Tenancy;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Tests.Billing;

public sealed class UxPlanChangePreviewTests
{
    [Fact]
    public async Task Owner_preview_uses_current_tenant_and_forwards_the_idempotency_key_to_quote_storage()
    {
        var tenantId = Guid.NewGuid();
        using var db = new TestDb(tenantId);
        var current = new PlanDefinition { Name = "Standard", Tier = PlanTier.Standard, MonthlyPrice = 50m };
        var target = new PlanDefinition { Name = "Professional", Tier = PlanTier.Professional, MonthlyPrice = 80m };
        await using (var seed = db.CreateContext())
        {
            seed.PlanDefinitions.AddRange(current, target);
            seed.Subscriptions.Add(new Subscription
            {
                TenantId = tenantId,
                PlanDefinitionId = current.Id,
                Status = SubscriptionStatus.Active,
                BillingCycle = BillingCycle.Monthly,
                CurrentPeriodStart = DateTime.UtcNow.AddDays(-10),
                CurrentPeriodEnd = DateTime.UtcNow.AddDays(20),
            });
            await seed.SaveChangesAsync();
        }

        db.TenantContext.Role = "Owner";
        QuoteBillingCommand? forwarded = null;
        var quote = new BillingQuoteDto(Guid.NewGuid(), DateTime.UtcNow.AddMinutes(15), "GHS",
            30m, 0m, 30m, 0m, DateTime.UtcNow, DateTime.UtcNow.AddDays(20), 80m, [], false);
        var sender = new Mock<IRequestHandler<QuoteBillingCommand, BillingQuoteDto>>(MockBehavior.Strict);
        sender.Setup(item => item.Handle(It.IsAny<QuoteBillingCommand>(), It.IsAny<CancellationToken>()))
            .Returns((QuoteBillingCommand request, CancellationToken _) =>
            {
                forwarded = request;
                return Task.FromResult(quote);
            });

        await using var context = db.CreateContext();
        var handler = new PreviewPlanChangeCommandHandler(context, db.TenantContext, sender.Object);
        var result = await handler.Handle(new PreviewPlanChangeCommand(target.Id, BillingCycle.Monthly, "selection-key-1"), CancellationToken.None);

        result.SelectionStatus.Should().Be("reviewable");
        result.CommitAction.Should().Be("pay");
        result.TotalAmount.Should().Be(30m);
        forwarded.Should().NotBeNull();
        forwarded!.IdempotencyKey.Should().Be("selection-key-1");
        forwarded.Purpose.Should().Be(PaymentIntentPurpose.Upgrade);
        sender.VerifyAll();
    }

    [Fact]
    public async Task Non_owner_preview_is_rejected_before_reading_subscription_or_creating_quote()
    {
        using var db = new TestDb(Guid.NewGuid());
        db.TenantContext.Role = "Manager";
        var sender = new Mock<IRequestHandler<QuoteBillingCommand, BillingQuoteDto>>(MockBehavior.Strict);
        await using var context = db.CreateContext();
        var handler = new PreviewPlanChangeCommandHandler(context, db.TenantContext, sender.Object);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => handler.Handle(
            new PreviewPlanChangeCommand(Guid.NewGuid(), BillingCycle.Monthly, "not-owner"), CancellationToken.None));

        sender.VerifyNoOtherCalls();
    }

    [Fact]
    public void Same_plan_and_cycle_are_no_change_without_a_quote()
    {
        var current = new PlanDefinition { Name = "Standard", Tier = PlanTier.Standard };
        var decision = PlanChangePreviewPolicy.Evaluate(current, BillingCycle.Monthly,
            current, BillingCycle.Monthly, SubscriptionStatus.Active);
        decision.SelectionStatus.Should().Be("no_change");
        decision.Purpose.Should().BeNull();
    }

    [Fact]
    public void Upgrade_with_a_different_cycle_is_blocked_with_existing_policy_alternatives()
    {
        var current = new PlanDefinition { Name = "Standard", Tier = PlanTier.Standard };
        var target = new PlanDefinition { Name = "Professional", Tier = PlanTier.Professional };
        var decision = PlanChangePreviewPolicy.Evaluate(current, BillingCycle.Monthly,
            target, BillingCycle.Annual, SubscriptionStatus.Active);
        decision.Should().Match<PlanChangePreviewDecision>(result =>
            result.SelectionStatus == "blocked" && result.ReasonCode == "combined_upgrade_cycle_unsupported" &&
            result.Alternatives!.Count == 2);
    }

    [Fact]
    public void Enterprise_selection_returns_contact_sales_without_checkout()
    {
        var current = new PlanDefinition { Name = "Standard", Tier = PlanTier.Standard };
        var enterprise = new PlanDefinition { Name = "Enterprise", Tier = PlanTier.Enterprise };
        var decision = PlanChangePreviewPolicy.Evaluate(current, BillingCycle.Monthly,
            enterprise, BillingCycle.Annual, SubscriptionStatus.Active);
        decision.SelectionStatus.Should().Be("contact_sales");
        decision.Purpose.Should().BeNull();
        decision.ContactAction.Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData(PlanTier.Standard, PlanTier.Professional, PaymentIntentPurpose.Upgrade)]
    [InlineData(PlanTier.Professional, PlanTier.Standard, PaymentIntentPurpose.Downgrade)]
    [InlineData(PlanTier.Standard, PlanTier.Standard, PaymentIntentPurpose.CycleSwitch)]
    public void Supported_paid_selection_resolves_to_existing_commit_purpose(
        PlanTier currentTier, PlanTier targetTier, PaymentIntentPurpose expected)
    {
        var current = new PlanDefinition { Name = "Current", Tier = currentTier };
        var target = new PlanDefinition
        {
            Name = "Target",
            Tier = targetTier,
            Id =
            currentTier == targetTier ? current.Id : Guid.NewGuid()
        };
        var targetCycle = expected == PaymentIntentPurpose.CycleSwitch ? BillingCycle.Annual : BillingCycle.Monthly;
        var decision = PlanChangePreviewPolicy.Evaluate(current, BillingCycle.Monthly,
            target, targetCycle, SubscriptionStatus.Active);
        decision.SelectionStatus.Should().Be("reviewable");
        decision.Purpose.Should().Be(expected);
    }
}
