using FluentAssertions;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Infrastructure.Tests.Services;

public sealed class BillingDelayedSettlementTests
{
    [Theory]
    [InlineData("expired-renewal")]
    [InlineData("expired-recovery")]
    [InlineData("newer-period")]
    [InlineData("cancelled")]
    [InlineData("expired-upgrade")]
    public async Task Late_verified_payment_records_history_without_replacing_current_access(string scenario)
    {
        var now = DateTime.UtcNow;
        using var db = new TestDb(Guid.NewGuid(), "owner");
        await using var context = db.CreateContext();
        var tenantId = db.TenantContext.TenantId!.Value;
        var currentPlan = new PlanDefinition { Name = "Standard", Tier = PlanTier.Standard, MonthlyPrice = 30m };
        var targetPlan = new PlanDefinition { Name = "Professional", Tier = PlanTier.Professional, MonthlyPrice = 60m };
        var start = now.AddDays(-60);
        var end = now.AddDays(-30);
        var subscription = new Subscription
        {
            TenantId = tenantId,
            PlanDefinitionId = currentPlan.Id,
            Status = SubscriptionStatus.ReadOnly,
            BillingCycle = BillingCycle.Monthly,
            BillingAnchor = start.AddMonths(-1),
            CurrentPeriodStart = start.AddMonths(-1),
            CurrentPeriodEnd = start,
            GraceExpiresAt = start.AddDays(7)
        };
        var purpose = scenario == "expired-recovery" ? PaymentIntentPurpose.Recovery : PaymentIntentPurpose.Renewal;
        if (scenario == "newer-period")
        {
            start = now.AddDays(-20); end = now.AddDays(10);
            subscription.CurrentPeriodStart = end;
            subscription.CurrentPeriodEnd = end.AddMonths(1);
            subscription.Status = SubscriptionStatus.Active;
            subscription.GraceExpiresAt = null;
        }
        if (scenario == "cancelled")
        {
            start = now.AddDays(-10); end = now.AddDays(20);
            subscription.Status = SubscriptionStatus.PurgePending;
            subscription.CancelledAt = start;
            subscription.PurgeAt = start.AddDays(90);
        }
        if (scenario == "expired-upgrade")
        {
            purpose = PaymentIntentPurpose.Upgrade;
            start = now.AddMonths(-1); end = now.AddDays(-1);
            subscription.CurrentPeriodStart = start;
            subscription.CurrentPeriodEnd = end;
        }
        var period = new BillingPeriod
        {
            TenantId = tenantId,
            SubscriptionId = subscription.Id,
            PlanDefinitionId = currentPlan.Id,
            StartAt = start,
            EndAt = end,
            BaseAmount = 30m,
            TotalAmount = 30m
        };
        if (purpose == PaymentIntentPurpose.Upgrade) period.MarkPaid(start);
        var intent = new PaymentIntent
        {
            TenantId = tenantId,
            SubscriptionId = subscription.Id,
            BillingPeriodId = period.Id,
            Purpose = purpose,
            BaseAmount = 30m,
            TotalAmount = 30m,
            TargetPlanDefinitionId = targetPlan.Id,
            TargetCycle = BillingCycle.Monthly,
            ExpectedPeriodStart = start,
            ExpectedPeriodEnd = end,
            IdempotencyKey = scenario
        };
        var attempt = new PaymentAttempt
        {
            TenantId = tenantId,
            PaymentIntentId = intent.Id,
            Reference = "late-" + scenario,
            Amount = 30m,
            InitiatedAt = start
        };
        context.AddRange(new Tenant { Id = tenantId, Name = "Shop", BillingEmail = "owner@example.com" },
            currentPlan, targetPlan, subscription, period, intent, attempt);
        await context.SaveChangesAsync();
        var expected = new
        {
            subscription.Status,
            subscription.PlanDefinitionId,
            subscription.CurrentPeriodStart,
            subscription.CurrentPeriodEnd,
            subscription.BillingAnchor,
            subscription.GraceExpiresAt,
            subscription.CancelledAt,
            subscription.PurgeAt
        };
        var settlement = new BillingSettlementService(context, db.TenantContext);
        // The provider's PaidAt is in the old period. Entitlements must use the current evaluation time.
        (await settlement.SettleAsync(attempt.Reference, 30m, "GHS", start.AddDays(1))).Should().BeTrue();
        new
        {
            subscription.Status,
            subscription.PlanDefinitionId,
            subscription.CurrentPeriodStart,
            subscription.CurrentPeriodEnd,
            subscription.BillingAnchor,
            subscription.GraceExpiresAt,
            subscription.CancelledAt,
            subscription.PurgeAt
        }.Should().BeEquivalentTo(expected);
        intent.Status.Should().Be(PaymentIntentStatus.Succeeded);
        attempt.Status.Should().Be(PaymentAttemptStatus.Succeeded);
        period.Status.Should().Be(BillingPeriodStatus.Paid);
        (await context.BillingInvoices.SingleAsync()).Amount.Should().Be(30m);
        (await settlement.SettleAsync(attempt.Reference, 30m, "GHS", start.AddDays(1))).Should().BeFalse();
        (await context.BillingInvoices.CountAsync()).Should().Be(1);
    }
}
