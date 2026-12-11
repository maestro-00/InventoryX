using FluentAssertions;
using InventoryX.Application.Commands.RequestHandlers.Billing;
using InventoryX.Application.Commands.Requests.Billing;
using InventoryX.Application.Services.IServices;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Catalog;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Tests.Billing;

public sealed class SubscriptionCommandTests : IDisposable
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly TestDb _db;

    public SubscriptionCommandTests() => _db = new TestDb(_tenantId, "owner-1");

    [Fact]
    public async Task Initial_quote_snapshots_published_price_tax_and_expiry()
    {
        await using var context = _db.CreateContext();
        var free = new PlanDefinition { Name = "Free", Tier = PlanTier.Free };
        var paid = new PlanDefinition
        {
            Name = "Standard",
            Tier = PlanTier.Standard,
            MonthlyPrice = 199m,
            AnnualPrice = 1990m
        };
        context.Tenants.Add(new Tenant { Id = _tenantId, Name = "Quote shop", BillingEmail = "owner@example.com" });
        context.PlanDefinitions.AddRange(free, paid);
        context.Subscriptions.Add(new Subscription
        {
            TenantId = _tenantId,
            PlanDefinitionId = free.Id,
            Status = SubscriptionStatus.Active
        });
        await context.SaveChangesAsync();
        _db.TenantContext.Role = "Owner";

        var handler = new QuoteBillingCommandHandler(context, _db.TenantContext);
        var first = await handler.Handle(new QuoteBillingCommand(paid.Id, BillingCycle.Monthly,
            PaymentIntentPurpose.Initial), CancellationToken.None);
        first.BaseAmount.Should().Be(199m);
        first.TotalAmount.Should().Be(first.BaseAmount + first.TaxAmount);
        first.Currency.Should().Be("GHS");
        first.ExpiresAt.Should().BeAfter(DateTime.UtcNow);
        first.NextRenewalAt.Should().BeAfter(first.EffectiveAt);

        paid.MonthlyPrice = 249m;
        await context.SaveChangesAsync();
        (await context.BillingQuotes.SingleAsync(q => q.Id == first.QuoteId)).BaseAmount.Should().Be(199m);
        var second = await handler.Handle(new QuoteBillingCommand(paid.Id, BillingCycle.Monthly,
            PaymentIntentPurpose.Initial), CancellationToken.None);
        second.BaseAmount.Should().Be(249m);
    }

    [Fact]
    public async Task Quote_requires_owner_and_a_published_self_service_plan()
    {
        await using var context = _db.CreateContext();
        var enterprise = new PlanDefinition
        {
            Name = "Enterprise",
            Tier = PlanTier.Enterprise,
            MonthlyPrice = 1299m
        };
        context.Tenants.Add(new Tenant { Id = _tenantId, Name = "Quote shop" });
        context.PlanDefinitions.Add(enterprise);
        context.Subscriptions.Add(new Subscription { TenantId = _tenantId, PlanDefinitionId = enterprise.Id });
        await context.SaveChangesAsync();
        var handler = new QuoteBillingCommandHandler(context, _db.TenantContext);
        _db.TenantContext.Role = "Manager";
        await FluentActions.Invoking(() => handler.Handle(new QuoteBillingCommand(enterprise.Id,
            BillingCycle.Monthly, PaymentIntentPurpose.Initial), CancellationToken.None))
            .Should().ThrowAsync<UnauthorizedAccessException>();

        _db.TenantContext.Role = "Owner";
        await FluentActions.Invoking(() => handler.Handle(new QuoteBillingCommand(enterprise.Id,
            BillingCycle.Monthly, PaymentIntentPurpose.Initial), CancellationToken.None))
            .Should().ThrowAsync<InventoryX.Application.Exceptions.ConflictException>();
    }

    [Theory]
    [InlineData(SubscriptionStatus.Active)]
    [InlineData(SubscriptionStatus.Trialing)]
    public async Task Pending_card_purchase_keeps_old_plan_and_repeated_confirmation_reuses_one_intent(SubscriptionStatus priorStatus)
    {
        await using var context = _db.CreateContext();
        var (free, paid, subscription) = await SeedPurchaseAsync(context);
        subscription.Status = priorStatus;
        await context.SaveChangesAsync();
        var quote = await new QuoteBillingCommandHandler(context, _db.TenantContext)
            .Handle(new QuoteBillingCommand(paid.Id, BillingCycle.Monthly, PaymentIntentPurpose.Initial), CancellationToken.None);
        var gateway = new FakePaymentGateway();
        var handler = new CreatePaymentIntentCommandHandler(context, _db.TenantContext, gateway,
            Microsoft.Extensions.Options.Options.Create(new InventoryX.Application.Options.PaystackOptions
            { CallbackUrl = "https://billing.example/settings/billing" }), new FakeProtector());
        var command = new CreatePaymentIntentCommand(quote.QuoteId, "card", IdempotencyKey: "purchase-1");

        var first = await handler.Handle(command, CancellationToken.None);
        var second = await handler.Handle(command, CancellationToken.None);
        first.IntentId.Should().Be(second.IntentId);
        first.Status.Should().Be("pending");
        first.AuthorizationUrl.Should().Be("https://checkout.example/card");
        subscription.Status.Should().Be(priorStatus);
        gateway.InitializationCalls.Should().Be(1);
        gateway.LastInitializationRequest!.CallbackUrl.Should().Be("https://billing.example/settings/billing");
        (await context.Subscriptions.SingleAsync()).PlanDefinitionId.Should().Be(free.Id);
        (await context.BillingPeriods.CountAsync()).Should().Be(1);
        (await context.PaymentAttempts.CountAsync()).Should().Be(1);
        (await context.PaymentMethods.CountAsync(method => method.Status == PaymentMethodStatus.Pending)).Should().Be(1);

        var reference = (await context.PaymentAttempts.SingleAsync()).Reference;
        (await new BillingSettlementService(context, _db.TenantContext)
            .SettleAsync(reference, quote.TotalAmount, "GHS", DateTime.UtcNow)).Should().BeTrue();
        (await context.Subscriptions.SingleAsync()).PlanDefinitionId.Should().Be(paid.Id);
        (await context.BillingInvoices.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Purchase_rejects_expired_and_repriced_quotes_without_charging()
    {
        await using var context = _db.CreateContext();
        var (_, paid, _) = await SeedPurchaseAsync(context);
        var quoteHandler = new QuoteBillingCommandHandler(context, _db.TenantContext);
        var first = await quoteHandler.Handle(new QuoteBillingCommand(paid.Id, BillingCycle.Monthly,
            PaymentIntentPurpose.Initial), CancellationToken.None);
        var gateway = new FakePaymentGateway();
        var handler = new CreatePaymentIntentCommandHandler(context, _db.TenantContext, gateway,
            Microsoft.Extensions.Options.Options.Create(new InventoryX.Application.Options.PaystackOptions
            { CallbackUrl = "https://billing.example/settings/billing" }), new FakeProtector());
        var expired = await context.BillingQuotes.SingleAsync(q => q.Id == first.QuoteId);
        expired.ExpiresAt = DateTime.UtcNow.AddSeconds(-1);
        await context.SaveChangesAsync();
        await FluentActions.Invoking(() => handler.Handle(new CreatePaymentIntentCommand(first.QuoteId,
            "card", IdempotencyKey: "expired"), CancellationToken.None))
            .Should().ThrowAsync<InventoryX.Application.Exceptions.ConflictException>();

        var second = await quoteHandler.Handle(new QuoteBillingCommand(paid.Id, BillingCycle.Monthly,
            PaymentIntentPurpose.Initial), CancellationToken.None);
        paid.MonthlyPrice += 10m;
        await context.SaveChangesAsync();
        await FluentActions.Invoking(() => handler.Handle(new CreatePaymentIntentCommand(second.QuoteId,
            "card", IdempotencyKey: "repriced"), CancellationToken.None))
            .Should().ThrowAsync<InventoryX.Application.Exceptions.ConflictException>();
        gateway.InitializationCalls.Should().Be(0);
    }

    [Theory]
    [InlineData("pay_offline", "awaiting_approval")]
    [InlineData("failed", "failed")]
    public async Task Mobile_money_pending_or_failed_never_activates_the_paid_plan(
        string providerStatus, string expectedStatus)
    {
        await using var context = _db.CreateContext();
        var (free, paid, _) = await SeedPurchaseAsync(context);
        var quote = await new QuoteBillingCommandHandler(context, _db.TenantContext)
            .Handle(new QuoteBillingCommand(paid.Id, BillingCycle.Monthly, PaymentIntentPurpose.Initial), CancellationToken.None);
        var gateway = new FakePaymentGateway { ChargeStatus = providerStatus };
        var result = await new CreatePaymentIntentCommandHandler(context, _db.TenantContext, gateway,
                Microsoft.Extensions.Options.Options.Create(new InventoryX.Application.Options.PaystackOptions
                { CallbackUrl = "https://billing.example/settings/billing" }), new FakeProtector())
            .Handle(new CreatePaymentIntentCommand(quote.QuoteId, "mobile_money", "mtn",
                "0241234567", $"momo-{providerStatus}"), CancellationToken.None);

        result.Status.Should().Be(expectedStatus);
        result.AuthorizationUrl.Should().BeNull();
        gateway.ChargeCalls.Should().Be(1);
        (await context.Subscriptions.SingleAsync()).PlanDefinitionId.Should().Be(free.Id);
        (await context.BillingInvoices.CountAsync()).Should().Be(0);
        var method = await context.PaymentMethods.SingleAsync();
        method.Kind.Should().Be(PaymentMethodKind.MobileMoney);
        method.RenewalMode.Should().Be(PaymentRenewalMode.OwnerApproval);
        method.EncryptedPhoneNumber.Should().StartWith("v1:");
        method.EncryptedAuthorizationCode.Should().BeNull();
        method.Status.Should().Be(providerStatus == "failed" ? PaymentMethodStatus.Invalid : PaymentMethodStatus.Pending);
        (await context.Subscriptions.SingleAsync()).CurrentPaymentMethodId.Should().BeNull();
    }

    [Fact]
    public async Task Unknown_provider_outcome_keeps_one_attempt_for_later_verification()
    {
        await using var context = _db.CreateContext();
        var (free, paid, _) = await SeedPurchaseAsync(context);
        var quote = await new QuoteBillingCommandHandler(context, _db.TenantContext)
            .Handle(new QuoteBillingCommand(paid.Id, BillingCycle.Monthly, PaymentIntentPurpose.Initial), CancellationToken.None);
        var gateway = new FakePaymentGateway { ThrowOnInitialize = true };
        var handler = new CreatePaymentIntentCommandHandler(context, _db.TenantContext, gateway,
            Microsoft.Extensions.Options.Options.Create(new InventoryX.Application.Options.PaystackOptions
            { CallbackUrl = "https://billing.example/settings/billing" }), new FakeProtector());
        var command = new CreatePaymentIntentCommand(quote.QuoteId, "card", IdempotencyKey: "unknown-1");

        await FluentActions.Invoking(() => handler.Handle(command, CancellationToken.None))
            .Should().ThrowAsync<TimeoutException>();
        (await context.PaymentAttempts.SingleAsync()).Status.Should().Be(PaymentAttemptStatus.Unknown);
        (await handler.Handle(command, CancellationToken.None)).Status.Should().Be("pending");
        gateway.InitializationCalls.Should().Be(1);
        (await context.Subscriptions.SingleAsync()).PlanDefinitionId.Should().Be(free.Id);
    }

    [Fact]
    public async Task Card_checkout_rejects_missing_return_url_before_creating_an_attempt()
    {
        await using var context = _db.CreateContext();
        var (_, paid, _) = await SeedPurchaseAsync(context);
        var quote = await new QuoteBillingCommandHandler(context, _db.TenantContext)
            .Handle(new QuoteBillingCommand(paid.Id, BillingCycle.Monthly, PaymentIntentPurpose.Initial), CancellationToken.None);
        var gateway = new FakePaymentGateway();
        var handler = new CreatePaymentIntentCommandHandler(context, _db.TenantContext, gateway,
            Microsoft.Extensions.Options.Options.Create(new InventoryX.Application.Options.PaystackOptions()),
            new FakeProtector());

        await FluentActions.Invoking(() => handler.Handle(new CreatePaymentIntentCommand(
                quote.QuoteId, "card", IdempotencyKey: "missing-callback"), CancellationToken.None))
            .Should().ThrowAsync<FluentValidation.ValidationException>();
        gateway.InitializationCalls.Should().Be(0);
        (await context.PaymentAttempts.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Recovery_quote_with_recovery_price_marker_can_start_payment()
    {
        await using var context = _db.CreateContext();
        var (_, paid, subscription) = await SeedPurchaseAsync(context);
        subscription.PlanDefinitionId = paid.Id;
        subscription.Plan = paid;
        subscription.Status = SubscriptionStatus.ReadOnly;
        subscription.CurrentPeriodStart = DateTime.UtcNow.AddDays(-10);
        subscription.CurrentPeriodEnd = DateTime.UtcNow.AddDays(20);
        await context.SaveChangesAsync();
        var gateway = new FakePaymentGateway();
        var paymentIntent = new CreatePaymentIntentCommandHandler(context, _db.TenantContext, gateway,
            Microsoft.Extensions.Options.Options.Create(new InventoryX.Application.Options.PaystackOptions
            { CallbackUrl = "https://billing.example/settings/billing" }), new FakeProtector());

        var result = await new StartRecoveryCommandHandler(context, paymentIntent)
            .Handle(new StartRecoveryCommand("card", null, null, "recovery-1"), CancellationToken.None);

        result.Status.Should().Be("pending");
        (await context.PaymentIntents.SingleAsync()).Purpose.Should().Be(PaymentIntentPurpose.Recovery);
        (await context.BillingQuotes.SingleAsync()).PriceVersion.Should().StartWith("recovery:");
    }

    [Fact]
    public async Task Expired_cancellation_cannot_restore_access_without_payment()
    {
        await using var context = _db.CreateContext();
        var (_, _, subscription) = await SeedPurchaseAsync(context);
        subscription.Status = SubscriptionStatus.Cancelled;
        subscription.CurrentPeriodEnd = DateTime.UtcNow.AddDays(-1);
        subscription.CancelledAt = subscription.CurrentPeriodEnd;
        subscription.PurgeAt = subscription.CancelledAt.Value.AddDays(90);
        await context.SaveChangesAsync();
        await FluentActions.Invoking(() => new ReactivateSubscriptionCommandHandler(context)
            .Handle(new ReactivateSubscriptionCommand(), CancellationToken.None))
            .Should().ThrowAsync<InventoryX.Application.Exceptions.ConflictException>();
        subscription.Status.Should().Be(SubscriptionStatus.Cancelled);
        subscription.PurgeAt.Should().NotBeNull();
    }

    [Theory]
    [InlineData(PaymentIntentPurpose.Upgrade, BillingCycle.Monthly)]
    [InlineData(PaymentIntentPurpose.CycleSwitch, BillingCycle.Annual)]
    public async Task Change_quotes_keep_the_paid_boundary(PaymentIntentPurpose purpose, BillingCycle cycle)
    {
        await using var context = _db.CreateContext();
        var (_, paid, subscription) = await SeedPurchaseAsync(context);
        subscription.PlanDefinitionId = paid.Id;
        subscription.Plan = paid;
        var target = paid;
        if (purpose == PaymentIntentPurpose.Upgrade)
        {
            target = new PlanDefinition { Name = "Professional", Tier = PlanTier.Professional, MonthlyPrice = 499m };
            context.PlanDefinitions.Add(target);
        }
        subscription.CurrentPeriodStart = DateTime.UtcNow.AddDays(-10);
        subscription.CurrentPeriodEnd = DateTime.UtcNow.AddDays(20);
        await context.SaveChangesAsync();
        var quote = await new QuoteBillingCommandHandler(context, _db.TenantContext).Handle(
            new QuoteBillingCommand(target.Id, cycle, purpose), CancellationToken.None);
        quote.NextRenewalAt.Should().Be(subscription.CurrentPeriodEnd);
    }

    [Fact]
    public async Task Initial_purchase_uses_the_confirmed_quote_period()
    {
        await using var context = _db.CreateContext();
        var (_, paid, _) = await SeedPurchaseAsync(context);
        var result = await new QuoteBillingCommandHandler(context, _db.TenantContext).Handle(
            new QuoteBillingCommand(paid.Id, BillingCycle.Annual, PaymentIntentPurpose.Initial), CancellationToken.None);
        var quote = await context.BillingQuotes.SingleAsync();
        quote.EffectiveAt = new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc);
        quote.NextRenewalAt = quote.EffectiveAt.AddYears(1);
        await context.SaveChangesAsync();
        await NewPaymentHandler(context).Handle(new CreatePaymentIntentCommand(result.QuoteId, "card",
            IdempotencyKey: "quoted-period"), CancellationToken.None);
        var period = await context.BillingPeriods.SingleAsync();
        period.StartAt.Should().Be(quote.EffectiveAt);
        period.EndAt.Should().Be(quote.NextRenewalAt);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task Recovery_reuses_current_unpaid_period_and_supersedes_older_collection(int missedMonths)
    {
        await using var context = _db.CreateContext();
        var (_, paid, subscription) = await SeedPurchaseAsync(context);
        var now = DateTime.UtcNow;
        subscription.PlanDefinitionId = paid.Id;
        subscription.Plan = paid;
        subscription.Status = SubscriptionStatus.ReadOnly;
        subscription.BillingAnchor = now.AddMonths(-missedMonths).AddDays(-10);
        subscription.CurrentPeriodStart = subscription.BillingAnchor.AddMonths(-1);
        subscription.CurrentPeriodEnd = subscription.BillingAnchor;
        var unpaid = new BillingPeriod
        {
            TenantId = _tenantId,
            SubscriptionId = subscription.Id,
            StartAt = subscription.BillingAnchor,
            EndAt = subscription.BillingAnchor.AddMonths(1),
            PlanDefinitionId = paid.Id,
            BaseAmount = 199m,
            TotalAmount = 199m
        };
        unpaid.MarkPastDue();
        var oldIntent = new PaymentIntent
        {
            TenantId = _tenantId,
            SubscriptionId = subscription.Id,
            BillingPeriodId = unpaid.Id,
            Purpose = PaymentIntentPurpose.Renewal,
            TotalAmount = 199m,
            IdempotencyKey = "old-renewal"
        };
        oldIntent.MarkFailed();
        var oldAttempt = new PaymentAttempt
        {
            TenantId = _tenantId,
            PaymentIntentId = oldIntent.Id,
            Reference = "old-period-reference",
            Amount = 199m
        };
        context.AddRange(unpaid, oldIntent, oldAttempt);
        await context.SaveChangesAsync();
        var result = await new StartRecoveryCommandHandler(context, NewPaymentHandler(context)).Handle(
            new StartRecoveryCommand("card", IdempotencyKey: "anchored-recovery"), CancellationToken.None);
        var intent = await context.PaymentIntents.SingleAsync(i => i.Id == result.IntentId);
        var period = await context.BillingPeriods.SingleAsync(p => p.Id == intent.BillingPeriodId);
        if (missedMonths == 0) period.Id.Should().Be(unpaid.Id);
        else
        {
            unpaid.Status.Should().Be(BillingPeriodStatus.Waived);
            oldIntent.Status.Should().Be(PaymentIntentStatus.Superseded);
        }
        period.StartAt.Should().Be(subscription.BillingAnchor.AddMonths(missedMonths));
        var attempt = await context.PaymentAttempts.SingleAsync(a => a.PaymentIntentId == intent.Id);
        await new BillingSettlementService(context, _db.TenantContext).SettleAsync(attempt.Reference, 199m, "GHS", now);
        if (missedMonths > 0)
            await FluentActions.Invoking(() => new BillingSettlementService(context, _db.TenantContext)
                .SettleAsync(oldAttempt.Reference, 199m, "GHS", now)).Should().ThrowAsync<InvalidOperationException>();
        subscription.CurrentPeriodEnd.Should().Be(period.EndAt);
        subscription.Status.Should().Be(SubscriptionStatus.Active);
    }

    private CreatePaymentIntentCommandHandler NewPaymentHandler(InventoryX.Infrastructure.Data.AppDbContext context, FakePaymentGateway? gateway = null) =>
        new(context, _db.TenantContext, gateway ?? new FakePaymentGateway(),
            Microsoft.Extensions.Options.Options.Create(new InventoryX.Application.Options.PaystackOptions
            { CallbackUrl = "https://billing.example/settings/billing" }), new FakeProtector());

    [Fact]
    public async Task Direct_upgrade_without_quote_cannot_charge_or_activate()
    {
        await using var context = _db.CreateContext();
        var (_, paid, subscription) = await SeedPurchaseAsync(context);
        subscription.PaymentMethodRef = "legacy-unverified-reference";
        await context.SaveChangesAsync();
        var gateway = new FakePaymentGateway { ChargeStatus = "success" };
        await FluentActions.Invoking(() => new UpgradeSubscriptionCommandHandler(context, NewPaymentHandler(context, gateway)).Handle(
            new UpgradeSubscriptionCommand(), CancellationToken.None))
            .Should().ThrowAsync<InventoryX.Application.Exceptions.ConflictException>();
        gateway.ChargeCalls.Should().Be(0);
    }

    [Fact]
    public async Task Cancelled_paid_reactivation_keeps_retention_until_verified_settlement()
    {
        await using var context = _db.CreateContext();
        var (_, paid, subscription) = await SeedPurchaseAsync(context);
        subscription.Status = SubscriptionStatus.PurgePending;
        subscription.PlanDefinitionId = paid.Id;
        subscription.CurrentPeriodEnd = DateTime.UtcNow.AddDays(-1);
        subscription.CancelledAt = subscription.CurrentPeriodEnd;
        subscription.PurgeAt = DateTime.UtcNow.AddDays(89);
        subscription.RetentionWarningAcceptedAt = DateTime.UtcNow.AddDays(-1);
        await context.SaveChangesAsync();
        var quote = await new QuoteBillingCommandHandler(context, _db.TenantContext).Handle(
            new QuoteBillingCommand(paid.Id, BillingCycle.Monthly, PaymentIntentPurpose.Initial), CancellationToken.None);
        await NewPaymentHandler(context).Handle(new CreatePaymentIntentCommand(quote.QuoteId, "card", IdempotencyKey: "paid-reactivation"), CancellationToken.None);
        subscription.Status.Should().Be(SubscriptionStatus.PurgePending);
        subscription.PurgeAt.Should().NotBeNull();
        var attempt = await context.PaymentAttempts.SingleAsync();
        await new BillingSettlementService(context, _db.TenantContext).SettleAsync(attempt.Reference, quote.TotalAmount, "GHS", DateTime.UtcNow);
        subscription.Status.Should().Be(SubscriptionStatus.Active);
        subscription.PurgeAt.Should().BeNull();
        subscription.CancelledAt.Should().BeNull();
        subscription.RetentionWarningAcceptedAt.Should().BeNull();
    }

    [Fact]
    public async Task Upgrade_quote_and_verified_settlement_use_identical_pesewa_amounts()
    {
        await using var context = _db.CreateContext();
        var (_, paid, subscription) = await SeedPurchaseAsync(context);
        var target = new PlanDefinition { Name = "Professional", Tier = PlanTier.Professional, MonthlyPrice = 499m };
        subscription.PlanDefinitionId = paid.Id;
        subscription.Plan = paid;
        subscription.CurrentPeriodStart = DateTime.UtcNow.AddDays(-7.123);
        subscription.CurrentPeriodEnd = DateTime.UtcNow.AddDays(19.72);
        var method = new PaymentMethod
        {
            TenantId = _tenantId,
            Kind = PaymentMethodKind.Card,
            Provider = "paystack",
            EncryptedAuthorizationCode = "v1:AUTH-verified"
        };
        method.Activate(DateTime.UtcNow);
        subscription.CurrentPaymentMethodId = method.Id;
        context.AddRange(target, method);
        await context.SaveChangesAsync();
        var quote = await new QuoteBillingCommandHandler(context, _db.TenantContext).Handle(
            new QuoteBillingCommand(target.Id, BillingCycle.Monthly, PaymentIntentPurpose.Upgrade), CancellationToken.None);
        quote.TotalAmount.Should().Be(decimal.Round(quote.TotalAmount, 2, MidpointRounding.AwayFromZero));
        await NewPaymentHandler(context).Handle(new CreatePaymentIntentCommand(quote.QuoteId, "card", IdempotencyKey: "pesewa-upgrade"), CancellationToken.None);
        var attempt = await context.PaymentAttempts.SingleAsync();
        var providerAmount = decimal.Round(attempt.Amount, 2, MidpointRounding.AwayFromZero);
        await new BillingSettlementService(context, _db.TenantContext).SettleAsync(attempt.Reference, providerAmount, "GHS", DateTime.UtcNow);
        subscription.PlanDefinitionId.Should().Be(target.Id);
        (await context.BillingInvoices.SingleAsync()).Amount.Should().Be(providerAmount);
    }

    [Theory]
    [InlineData(PaymentIntentPurpose.Upgrade, SubscriptionStatus.ReadOnly)]
    [InlineData(PaymentIntentPurpose.CycleSwitch, SubscriptionStatus.Active)]
    [InlineData(PaymentIntentPurpose.Downgrade, SubscriptionStatus.Active)]
    [InlineData(PaymentIntentPurpose.Initial, SubscriptionStatus.Active)]
    public async Task Quote_rejects_purposes_that_contradict_authoritative_subscription_state(PaymentIntentPurpose purpose, SubscriptionStatus status)
    {
        await using var context = _db.CreateContext();
        var (_, paid, subscription) = await SeedPurchaseAsync(context);
        var higher = new PlanDefinition { Name = "Professional", Tier = PlanTier.Professional, MonthlyPrice = 499m };
        context.Add(higher);
        subscription.PlanDefinitionId = paid.Id;
        subscription.Plan = paid;
        subscription.Status = status;
        subscription.CurrentPeriodStart = DateTime.UtcNow.AddDays(-10);
        subscription.CurrentPeriodEnd = DateTime.UtcNow.AddDays(20);
        await context.SaveChangesAsync();
        var target = purpose == PaymentIntentPurpose.Initial ? paid : higher;
        await FluentActions.Invoking(() => new QuoteBillingCommandHandler(context, _db.TenantContext).Handle(
            new QuoteBillingCommand(target.Id, BillingCycle.Monthly, purpose), CancellationToken.None))
            .Should().ThrowAsync<InventoryX.Application.Exceptions.ConflictException>();
    }

    [Theory]
    [InlineData(SubscriptionStatus.PastDue)]
    [InlineData(SubscriptionStatus.ReadOnly)]
    public async Task Initial_quote_explains_that_overdue_subscriptions_must_be_recovered_first(
        SubscriptionStatus status)
    {
        await using var context = _db.CreateContext();
        var (_, paid, subscription) = await SeedPurchaseAsync(context);
        subscription.Status = status;
        await context.SaveChangesAsync();

        var exception = await Assert.ThrowsAsync<InventoryX.Application.Exceptions.ConflictException>(() =>
            new QuoteBillingCommandHandler(context, _db.TenantContext).Handle(
                new QuoteBillingCommand(paid.Id, BillingCycle.Monthly, PaymentIntentPurpose.Initial),
                CancellationToken.None));

        exception.Message.Should().Contain("Recover the outstanding subscription balance");
    }

    [Fact]
    public async Task Initial_quote_is_rejected_if_subscription_becomes_paid_before_confirmation()
    {
        await using var context = _db.CreateContext();
        var (_, paid, subscription) = await SeedPurchaseAsync(context);
        var quote = await new QuoteBillingCommandHandler(context, _db.TenantContext).Handle(
            new QuoteBillingCommand(paid.Id, BillingCycle.Monthly, PaymentIntentPurpose.Initial), CancellationToken.None);
        subscription.PlanDefinitionId = paid.Id;
        subscription.Plan = paid;
        await context.SaveChangesAsync();
        var gateway = new FakePaymentGateway();
        await FluentActions.Invoking(() => NewPaymentHandler(context, gateway).Handle(
            new CreatePaymentIntentCommand(quote.QuoteId, "card", IdempotencyKey: "stale-source"), CancellationToken.None))
            .Should().ThrowAsync<InventoryX.Application.Exceptions.ConflictException>();
        gateway.InitializationCalls.Should().Be(0);
    }

    [Fact]
    public async Task Free_downgrade_quote_lists_monthly_sales_limit_without_a_payable_charge()
    {
        await using var context = _db.CreateContext();
        var (free, paid, subscription) = await SeedPurchaseAsync(context);
        free.MonthlySaleCap = 1;
        subscription.PlanDefinitionId = paid.Id;
        subscription.Plan = paid;
        subscription.CurrentPeriodStart = DateTime.UtcNow.AddDays(-10);
        subscription.CurrentPeriodEnd = DateTime.UtcNow.AddDays(20);
        context.UsageCounters.Add(new UsageCounter
        {
            TenantId = _tenantId,
            Metric = UsageMetric.SalesThisMonth,
            PeriodKey = DateTime.UtcNow.ToString("yyyy-MM"),
            Count = 2
        });
        await context.SaveChangesAsync();
        var quote = await new QuoteBillingCommandHandler(context, _db.TenantContext).Handle(
            new QuoteBillingCommand(free.Id, BillingCycle.Monthly, PaymentIntentPurpose.Downgrade), CancellationToken.None);
        quote.TotalAmount.Should().Be(0m);
        quote.ExceededLimits.Should().Contain("salesThisMonth");
        quote.RequiresAcknowledgement.Should().BeTrue();
    }

    [Fact]
    public async Task Completed_recovery_replays_after_subscription_is_active_without_collecting_again()
    {
        await using var context = _db.CreateContext();
        var (_, paid, subscription) = await SeedPurchaseAsync(context);
        subscription.PlanDefinitionId = paid.Id;
        subscription.Plan = paid;
        subscription.Status = SubscriptionStatus.ReadOnly;
        subscription.BillingAnchor = DateTime.UtcNow.AddDays(-10);
        subscription.CurrentPeriodStart = subscription.BillingAnchor.AddMonths(-1);
        subscription.CurrentPeriodEnd = subscription.BillingAnchor;
        await context.SaveChangesAsync();
        var gateway = new FakePaymentGateway();
        var handler = new StartRecoveryCommandHandler(context, NewPaymentHandler(context, gateway));
        var request = new StartRecoveryCommand("card", IdempotencyKey: "completed-recovery");
        var first = await handler.Handle(request, CancellationToken.None);
        var attempt = await context.PaymentAttempts.SingleAsync();
        await new BillingSettlementService(context, _db.TenantContext).SettleAsync(attempt.Reference, 199m, "GHS", DateTime.UtcNow);
        var replay = await handler.Handle(request, CancellationToken.None);
        replay.IntentId.Should().Be(first.IntentId);
        replay.Status.Should().Be("succeeded");
        replay.AuthorizationUrl.Should().BeNull();
        gateway.InitializationCalls.Should().Be(1);
        (await context.BillingInvoices.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Recovery_uses_the_verified_saved_card_and_waits_for_verification()
    {
        await using var context = _db.CreateContext();
        var (_, paid, subscription) = await SeedPurchaseAsync(context);
        subscription.PlanDefinitionId = paid.Id; subscription.Plan = paid;
        subscription.Status = SubscriptionStatus.ReadOnly;
        subscription.BillingAnchor = DateTime.UtcNow.AddDays(-10);
        subscription.CurrentPeriodEnd = subscription.BillingAnchor;
        var method = new PaymentMethod
        {
            TenantId = _tenantId,
            Kind = PaymentMethodKind.Card,
            EncryptedAuthorizationCode = "v1:AUTH_saved",
            MaskedIdentifier = "**** 4242"
        };
        method.Activate(DateTime.UtcNow.AddMonths(-1));
        context.PaymentMethods.Add(method); subscription.CurrentPaymentMethodId = method.Id;
        await context.SaveChangesAsync();
        var gateway = new FakePaymentGateway { ChargeStatus = "success" };
        var result = await new StartRecoveryCommandHandler(context, NewPaymentHandler(context, gateway)).Handle(
            new StartRecoveryCommand("card", IdempotencyKey: "saved-recovery", ExpectedTotalAmount: 199m, ExpectedCurrency: "GHS"), default);
        gateway.ChargeCalls.Should().Be(1);
        gateway.InitializationCalls.Should().Be(0);
        gateway.LastCharge!.AuthorizationCode.Should().Be("AUTH_saved");
        result.AuthorizationUrl.Should().BeNull();
        result.Amount.Should().Be(199m);
        result.Currency.Should().Be("GHS");
        result.BillingAnchor.Should().Be(subscription.BillingAnchor);
        result.PeriodEnd.Should().BeAfter(DateTime.UtcNow);
        (await context.PaymentMethods.CountAsync()).Should().Be(1);
        subscription.Status.Should().Be(SubscriptionStatus.ReadOnly);
        var attempt = await context.PaymentAttempts.SingleAsync();
        attempt.PaymentMethodId.Should().Be(method.Id);
        await new BillingSettlementService(context, _db.TenantContext).SettleAsync(attempt.Reference, 199m, "GHS", DateTime.UtcNow);
        method.Status.Should().Be(PaymentMethodStatus.Active);
        subscription.CurrentPaymentMethodId.Should().Be(method.Id);
        subscription.Status.Should().Be(SubscriptionStatus.Active);
    }

    [Theory]
    [InlineData(198, "GHS")]
    [InlineData(199, "USD")]
    public async Task Recovery_rejects_changed_preview_amount_or_currency_before_collection(decimal expectedAmount, string expectedCurrency)
    {
        await using var context = _db.CreateContext();
        var (_, paid, subscription) = await SeedPurchaseAsync(context);
        subscription.PlanDefinitionId = paid.Id; subscription.Plan = paid;
        subscription.Status = SubscriptionStatus.ReadOnly;
        subscription.BillingAnchor = DateTime.UtcNow.AddDays(-10); subscription.CurrentPeriodEnd = subscription.BillingAnchor;
        await context.SaveChangesAsync();
        var gateway = new FakePaymentGateway();
        var handler = new StartRecoveryCommandHandler(context, NewPaymentHandler(context, gateway));
        await FluentActions.Invoking(() => handler.Handle(new StartRecoveryCommand("card", IdempotencyKey: "changed-recovery",
            ExpectedTotalAmount: expectedAmount, ExpectedCurrency: expectedCurrency), default)).Should().ThrowAsync<InventoryX.Application.Exceptions.ConflictException>();
        gateway.ChargeCalls.Should().Be(0); gateway.InitializationCalls.Should().Be(0);
        (await context.PaymentAttempts.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Recovery_refreshes_an_expired_unstarted_quote_after_contact_repair_with_the_same_action_key()
    {
        await using var context = _db.CreateContext();
        var (_, paid, subscription) = await SeedPurchaseAsync(context);
        subscription.PlanDefinitionId = paid.Id; subscription.Plan = paid;
        subscription.Status = SubscriptionStatus.ReadOnly;
        subscription.BillingAnchor = DateTime.UtcNow.AddDays(-10); subscription.CurrentPeriodEnd = subscription.BillingAnchor;
        (await context.Tenants.SingleAsync()).BillingEmail = null;
        await context.SaveChangesAsync();
        var gateway = new FakePaymentGateway();
        var handler = new StartRecoveryCommandHandler(context, NewPaymentHandler(context, gateway));
        var request = new StartRecoveryCommand("card", IdempotencyKey: "contact-repair-recovery");
        await FluentActions.Invoking(() => handler.Handle(request, default)).Should().ThrowAsync<FluentValidation.ValidationException>();
        (await context.BillingQuotes.SingleAsync()).ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        (await context.Tenants.SingleAsync()).BillingEmail = "repaired@example.com";
        await context.SaveChangesAsync();
        (await handler.Handle(request, default)).Status.Should().Be("pending");
        gateway.InitializationCalls.Should().Be(1);
        (await context.PaymentAttempts.CountAsync()).Should().Be(1);
    }

    private async Task<(PlanDefinition Free, PlanDefinition Paid, Subscription Subscription)> SeedPurchaseAsync(
        InventoryX.Infrastructure.Data.AppDbContext context)
    {
        _db.TenantContext.Role = "Owner";
        var free = new PlanDefinition { Name = "Free", Tier = PlanTier.Free };
        var paid = new PlanDefinition
        {
            Name = "Standard",
            Tier = PlanTier.Standard,
            MonthlyPrice = 199m,
            AnnualPrice = 1990m
        };
        var subscription = new Subscription
        {
            TenantId = _tenantId,
            PlanDefinitionId = free.Id,
            Status = SubscriptionStatus.Active
        };
        context.Tenants.Add(new Tenant { Id = _tenantId, Name = "Purchase shop", BillingEmail = "owner@example.com" });
        context.PlanDefinitions.AddRange(free, paid);
        context.Subscriptions.Add(subscription);
        await context.SaveChangesAsync();
        return (free, paid, subscription);
    }

    private sealed class FakePaymentGateway : IPaymentGateway
    {
        public int InitializationCalls { get; private set; }
        public int ChargeCalls { get; private set; }
        public PaymentChargeRequest? LastCharge { get; private set; }
        public string ChargeStatus { get; init; } = "pay_offline";
        public bool ThrowOnInitialize { get; init; }
        public PaymentInitializationRequest? LastInitializationRequest { get; private set; }
        public Task<PaymentInitializationResult> InitializeAuthorizationAsync(PaymentInitializationRequest request,
            CancellationToken cancellationToken = default)
        {
            InitializationCalls++;
            LastInitializationRequest = request;
            if (ThrowOnInitialize) throw new TimeoutException("Provider outcome unknown.");
            return Task.FromResult(new PaymentInitializationResult(request.Reference!,
                "https://checkout.example/card", "access-code"));
        }
        public Task<PaymentChargeResult> ChargeAsync(PaymentChargeRequest request,
            CancellationToken cancellationToken = default)
        {
            ChargeCalls++;
            LastCharge = request;
            return Task.FromResult(new PaymentChargeResult(request.Reference!, ChargeStatus, "Approve the prompt."));
        }
        public Task<PaymentVerificationResult> VerifyAsync(string reference,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    private sealed class FakeProtector : IBillingSecretProtector
    {
        public string Protect(Guid tenantId, string secret) => "v1:" + secret;
        public string Unprotect(Guid tenantId, string ciphertext) => ciphertext[3..];
    }

    [Fact]
    public async Task Downgrade_requires_acknowledgement_when_usage_exceeds_target_limit_and_cancellation_reactivates()
    {
        await using var context = _db.CreateContext();
        var source = new PlanDefinition { Name = "Professional", Tier = PlanTier.Professional };
        var target = new PlanDefinition { Name = "Free", Tier = PlanTier.Free, MaxProducts = 1 };
        context.AddRange(source, target);
        context.Subscriptions.Add(new Subscription
        {
            PlanDefinitionId = source.Id,
            Status = SubscriptionStatus.Active,
            CurrentPeriodStart = DateTime.UtcNow.AddDays(-5),
            CurrentPeriodEnd = DateTime.UtcNow.AddDays(25),
        });
        context.Products.AddRange(new Product { Name = "Soap" }, new Product { Name = "Milk" });
        await context.SaveChangesAsync();

        _db.TenantContext.Role = "Owner";
        var quote = await new QuoteBillingCommandHandler(context, _db.TenantContext).Handle(
            new QuoteBillingCommand(target.Id, BillingCycle.Monthly, PaymentIntentPurpose.Downgrade), CancellationToken.None);
        var downgrade = new DowngradeSubscriptionCommandHandler(context);
        var blocked = () => downgrade.Handle(new DowngradeSubscriptionCommand { QuoteId = quote.QuoteId }, CancellationToken.None);
        await blocked.Should().ThrowAsync<InventoryX.Application.Exceptions.ConflictException>();
        var scheduled = await downgrade.Handle(new DowngradeSubscriptionCommand { QuoteId = quote.QuoteId, AcknowledgeOverLimit = true }, CancellationToken.None);
        (await context.Subscriptions.SingleAsync()).PendingPlanDefinitionId.Should().Be(target.Id);

        var cancelled = await new CancelSubscriptionCommandHandler(context).Handle(new CancelSubscriptionCommand(), CancellationToken.None);
        cancelled.PurgeAt.Should().NotBeNull();
        var active = await new ReactivateSubscriptionCommandHandler(context).Handle(new ReactivateSubscriptionCommand(), CancellationToken.None);
        active.CancelledAt.Should().BeNull();
    }

    [Fact]
    public async Task Cancellation_replaces_pending_downgrade_and_reversal_does_not_restore_it()
    {
        await using var context = _db.CreateContext();
        var source = new PlanDefinition
        {
            Name = "Professional",
            Tier = PlanTier.Professional,
            MonthlyPrice = 399m
        };
        var target = new PlanDefinition
        {
            Name = "Standard",
            Tier = PlanTier.Standard,
            MonthlyPrice = 199m
        };
        context.PlanDefinitions.AddRange(source, target);
        context.Subscriptions.Add(new Subscription
        {
            TenantId = _tenantId,
            PlanDefinitionId = source.Id,
            Status = SubscriptionStatus.Active,
            CurrentPeriodStart = DateTime.UtcNow.AddDays(-5),
            CurrentPeriodEnd = DateTime.UtcNow.AddDays(25),
        });
        await context.SaveChangesAsync();

        _db.TenantContext.Role = "Owner";
        var quote = await new QuoteBillingCommandHandler(context, _db.TenantContext).Handle(
            new QuoteBillingCommand(target.Id, BillingCycle.Monthly, PaymentIntentPurpose.Downgrade), CancellationToken.None);
        await new DowngradeSubscriptionCommandHandler(context).Handle(
            new DowngradeSubscriptionCommand { QuoteId = quote.QuoteId }, CancellationToken.None);
        var scheduledDowngrade = await context.ScheduledSubscriptionChanges.SingleAsync();
        scheduledDowngrade.Kind.Should().Be(ScheduledChangeKind.Downgrade);
        scheduledDowngrade.Status.Should().Be(ScheduledChangeStatus.Scheduled);

        await new CancelSubscriptionCommandHandler(context).Handle(
            new CancelSubscriptionCommand(), CancellationToken.None);
        scheduledDowngrade.Status.Should().Be(ScheduledChangeStatus.Reversed);
        var scheduledCancel = await context.ScheduledSubscriptionChanges.SingleAsync(change =>
            change.Kind == ScheduledChangeKind.Cancel);
        scheduledCancel.Status.Should().Be(ScheduledChangeStatus.Scheduled);
        scheduledCancel.EffectiveAt.Should().Be((await context.Subscriptions.SingleAsync()).CurrentPeriodEnd);

        await new ReactivateSubscriptionCommandHandler(context).Handle(
            new ReactivateSubscriptionCommand(), CancellationToken.None);
        scheduledCancel.Status.Should().Be(ScheduledChangeStatus.Reversed);
        scheduledDowngrade.Status.Should().Be(ScheduledChangeStatus.Reversed);
        (await context.Subscriptions.SingleAsync()).PendingPlanDefinitionId.Should().BeNull();
    }

    public void Dispose() => _db.Dispose();
}
