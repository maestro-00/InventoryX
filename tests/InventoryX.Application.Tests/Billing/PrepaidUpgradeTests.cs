using System.Text.Json;
using FluentAssertions;
using InventoryX.Application.Commands.RequestHandlers.Billing;
using InventoryX.Application.Commands.Requests.Billing;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Options;
using InventoryX.Application.Services;
using InventoryX.Application.Services.IServices;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.Data;
using InventoryX.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Moq;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace InventoryX.Application.Tests.Billing;

public sealed class PrepaidUpgradeTests : IDisposable
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly TestDb _db;

    public PrepaidUpgradeTests()
    {
        _db = new TestDb(_tenantId, "owner");
        _db.TenantContext.Role = "Owner";
    }

    [Fact]
    public async Task Upgrade_prorates_only_the_current_period_and_displays_actual_next_charge_terms()
    {
        await using var context = _db.CreateContext();
        var (subscription, target, current, future) = await SeedAsync(context);

        var quote = await QuoteAsync(context, target.Id);

        var ratio = (decimal)(current.EndAt - quote.EffectiveAt).TotalSeconds /
            (decimal)(current.EndAt - current.StartAt).TotalSeconds;
        quote.TotalAmount.Should().Be(decimal.Round(30m * ratio, 2, MidpointRounding.AwayFromZero));
        quote.NextRenewalAt.Should().Be(future.EndAt);
        quote.NextRenewalTotal.Should().Be(300m);
        subscription.CurrentPeriodEnd.Should().Be(future.EndAt);
    }

    [Fact]
    public async Task Quote_discloses_when_the_current_upgrade_benefits_end()
    {
        await using var context = _db.CreateContext();
        var (_, target, current, _) = await SeedAsync(context);

        var quote = await QuoteAsync(context, target.Id);

        var serialized = JsonSerializer.SerializeToElement(quote);
        serialized.TryGetProperty("UpgradeEndsAt", out var end).Should().BeTrue();
        end.GetDateTime().Should().Be(current.EndAt);
    }

    [Fact]
    public async Task Upgrade_preparation_reuses_the_existing_paid_current_period()
    {
        await using var context = _db.CreateContext();
        var (_, target, current, future) = await SeedAsync(context);
        var quote = await QuoteAsync(context, target.Id);
        var gateway = Gateway();

        var result = await Handler(context, gateway.Object).Handle(
            new CreatePaymentIntentCommand(quote.QuoteId, "card", IdempotencyKey: "upgrade-current"), default);

        var intent = await context.PaymentIntents.SingleAsync(item => item.Id == result.IntentId);
        intent.BillingPeriodId.Should().Be(current.Id);
        intent.ExpectedPeriodEnd.Should().Be(current.EndAt);
        (await context.BillingPeriods.CountAsync()).Should().Be(2);
        (await context.BillingPeriods.SingleAsync(item => item.Id == future.Id)).Status.Should().Be(BillingPeriodStatus.Paid);
        gateway.Verify(item => item.ChargeAsync(It.IsAny<PaymentChargeRequest>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Verified_current_upgrade_applies_without_replacing_future_paid_coverage()
    {
        await using var context = _db.CreateContext();
        var (subscription, target, current, future) = await SeedAsync(context);
        var intent = new PaymentIntent
        {
            TenantId = _tenantId,
            SubscriptionId = subscription.Id,
            BillingPeriodId = current.Id,
            Purpose = PaymentIntentPurpose.Upgrade,
            TargetPlanDefinitionId = target.Id,
            TargetCycle = BillingCycle.Monthly,
            TotalAmount = 1m,
            BaseAmount = 1m,
            IdempotencyKey = "verified-current-upgrade"
        };
        var attempt = new PaymentAttempt
        {
            TenantId = _tenantId,
            PaymentIntentId = intent.Id,
            Reference = "verified-current-upgrade",
            Amount = 1m
        };
        context.AddRange(intent, attempt);
        await context.SaveChangesAsync();

        await new BillingSettlementService(context, _db.TenantContext)
            .SettleAsync(attempt.Reference, 1m, "GHS", DateTime.UtcNow);

        subscription.PlanDefinitionId.Should().Be(target.Id);
        subscription.BillingCycle.Should().Be(BillingCycle.Monthly);
        subscription.CurrentPeriodStart.Should().Be(current.StartAt);
        subscription.CurrentPeriodEnd.Should().Be(future.EndAt);
        future.PlanDefinitionId.Should().NotBe(target.Id);
        (await context.BillingInvoices.CountAsync(item => item.PaymentIntentId == intent.Id)).Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unapplied_prepaid_boundary_requires_fresh_current_terms_before_quoting_or_collecting(bool collect)
    {
        await using var context = _db.CreateContext();
        var (subscription, target, _, future) = await SeedAsync(context, pastBoundary: true);
        var gateway = Gateway();
        Func<Task> action;
        if (collect)
        {
            var currentPlan = await context.PlanDefinitions.SingleAsync(item => item.Id == subscription.PlanDefinitionId);
            var quote = new BillingQuote
            {
                TenantId = _tenantId,
                SubscriptionId = subscription.Id,
                TargetPlanDefinitionId = target.Id,
                TargetCycle = BillingCycle.Monthly,
                Purpose = PaymentIntentPurpose.Upgrade,
                PriceVersion = BillingQuotePolicy.SnapshotVersion(subscription, currentPlan, target, BillingCycle.Monthly, PaymentIntentPurpose.Upgrade),
                BaseAmount = 1m,
                TotalAmount = 1m,
                EffectiveAt = future.StartAt.AddMinutes(-5),
                NextRenewalAt = future.EndAt,
                NextRenewalTotal = 60m,
                ExpiresAt = DateTime.UtcNow.AddMinutes(10)
            };
            context.BillingQuotes.Add(quote);
            await context.SaveChangesAsync();
            action = async () =>
            {
                await Handler(context, gateway.Object).Handle(
                new CreatePaymentIntentCommand(quote.Id, "card", IdempotencyKey: "crossed-boundary"), default);
            };
        }
        else action = async () => { await QuoteAsync(context, target.Id); };

        await action.Should().ThrowAsync<ConflictException>().WithMessage("*renewal*terms*");
        gateway.Verify(item => item.InitializeAuthorizationAsync(It.IsAny<PaymentInitializationRequest>(),
            It.IsAny<CancellationToken>()), Times.Never);
        gateway.Verify(item => item.ChargeAsync(It.IsAny<PaymentChargeRequest>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    private async Task<(Subscription Subscription, PlanDefinition Target, BillingPeriod Current, BillingPeriod Future)>
        SeedAsync(AppDbContext context, bool pastBoundary = false)
    {
        var now = DateTime.UtcNow;
        var due = pastBoundary ? now.AddMinutes(-1) : now.AddHours(12);
        var paidAt = pastBoundary ? due.AddHours(-1) : now;
        var standard = new PlanDefinition { Name = "Standard", Tier = PlanTier.Standard, MonthlyPrice = 30m, AnnualPrice = 300m };
        var target = new PlanDefinition { Name = "Professional", Tier = PlanTier.Professional, MonthlyPrice = 60m, AnnualPrice = 600m };
        var subscription = new Subscription
        {
            TenantId = _tenantId,
            PlanDefinitionId = standard.Id,
            Plan = standard,
            Status = SubscriptionStatus.Active,
            BillingCycle = BillingCycle.Monthly,
            BillingAnchor = due.AddMonths(-1),
            CurrentPeriodStart = due.AddMonths(-1),
            CurrentPeriodEnd = due
        };
        var method = new PaymentMethod
        {
            TenantId = _tenantId,
            Kind = PaymentMethodKind.Card,
            RenewalMode = PaymentRenewalMode.Automatic,
            EncryptedAuthorizationCode = "v1:AUTH",
            Provider = "paystack"
        };
        method.Activate(paidAt);
        subscription.CurrentPaymentMethodId = method.Id;
        var current = new BillingPeriod
        {
            TenantId = _tenantId,
            SubscriptionId = subscription.Id,
            PlanDefinitionId = standard.Id,
            Cycle = BillingCycle.Monthly,
            StartAt = subscription.CurrentPeriodStart,
            EndAt = due,
            TotalAmount = 30m,
            BaseAmount = 30m
        };
        current.MarkPaid(current.StartAt);
        var future = new BillingPeriod
        {
            TenantId = _tenantId,
            SubscriptionId = subscription.Id,
            PlanDefinitionId = standard.Id,
            Cycle = BillingCycle.Annual,
            StartAt = due,
            EndAt = due.AddYears(1),
            TotalAmount = 300m,
            BaseAmount = 300m
        };
        var renewal = new PaymentIntent
        {
            TenantId = _tenantId,
            SubscriptionId = subscription.Id,
            BillingPeriodId = future.Id,
            Purpose = PaymentIntentPurpose.Renewal,
            TotalAmount = 300m,
            BaseAmount = 300m,
            IdempotencyKey = "prepaid-annual"
        };
        var attempt = new PaymentAttempt
        {
            TenantId = _tenantId,
            PaymentIntentId = renewal.Id,
            Reference = "prepaid-annual",
            Amount = 300m
        };
        context.AddRange(new Tenant { Id = _tenantId, Name = "Prepaid shop", BillingEmail = "owner@example.com" },
            standard, target, subscription, method, current, future, renewal, attempt);
        await context.SaveChangesAsync();
        await new BillingSettlementService(context, _db.TenantContext, clock: new FixedClock(paidAt))
            .SettleAsync(attempt.Reference, 300m, "GHS", paidAt);
        return (subscription, target, current, future);
    }

    private Task<BillingQuoteDto> QuoteAsync(AppDbContext context, Guid target) =>
        new QuoteBillingCommandHandler(context, _db.TenantContext)
            .Handle(new QuoteBillingCommand(target, BillingCycle.Monthly, PaymentIntentPurpose.Upgrade), default);

    private CreatePaymentIntentCommandHandler Handler(AppDbContext context, IPaymentGateway gateway) =>
        new(context, _db.TenantContext, gateway, OptionsFactory.Create(new PaystackOptions
        { CallbackUrl = "https://billing.example/settings/billing" }), new Protector());

    private static Mock<IPaymentGateway> Gateway()
    {
        var gateway = new Mock<IPaymentGateway>();
        gateway.Setup(item => item.InitializeAuthorizationAsync(It.IsAny<PaymentInitializationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PaymentInitializationRequest request, CancellationToken _) =>
                new PaymentInitializationResult(request.Reference!, "https://checkout.paystack.com/test", "test"));
        gateway.Setup(item => item.ChargeAsync(It.IsAny<PaymentChargeRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PaymentChargeRequest request, CancellationToken _) => new PaymentChargeResult(request.Reference!, "pending"));
        return gateway;
    }

    private sealed class Protector : IBillingSecretProtector
    {
        public string Protect(Guid tenantId, string secret) => "v1:" + secret;
        public string Unprotect(Guid tenantId, string ciphertext) => ciphertext[3..];
    }

    private sealed class FixedClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now, TimeSpan.Zero);
    }

    public void Dispose() => _db.Dispose();
}
