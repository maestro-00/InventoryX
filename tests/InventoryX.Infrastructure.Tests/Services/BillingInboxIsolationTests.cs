using FluentAssertions;
using InventoryX.Application.Options;
using InventoryX.Application.Services.IServices;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InventoryX.Infrastructure.Tests.Services;

public sealed class BillingInboxIsolationTests
{
    [Theory]
    [InlineData("superseded")]
    [InlineData("waived")]
    [InlineData("partial-settlement-error")]
    [InlineData("poll-partial-settlement-error")]
    [InlineData("concurrency")]
    public async Task One_obsolete_or_rejected_event_does_not_block_a_different_business(string scenario)
    {
        var now = DateTime.UtcNow;
        var oldTenant = Guid.NewGuid();
        var newTenant = Guid.NewGuid();
        using var db = new TestDb(oldTenant);
        await using var context = db.CreateContext();
        var plan = new PlanDefinition { Name = "Paid", MonthlyPrice = 30m };
        context.PlanDefinitions.Add(plan);
        async Task<(Subscription Subscription, PaymentIntent Intent, PaymentAttempt Attempt)> Seed(Guid tenantId, string reference, bool obsolete)
        {
            db.TenantContext.TenantId = tenantId;
            var subscription = new Subscription { TenantId = tenantId, PlanDefinitionId = plan.Id, Status = SubscriptionStatus.Trialing };
            var period = new BillingPeriod
            {
                TenantId = tenantId,
                SubscriptionId = subscription.Id,
                PlanDefinitionId = plan.Id,
                StartAt = now.AddDays(-1),
                EndAt = now.AddMonths(1),
                TotalAmount = 30m
            };
            var intent = new PaymentIntent
            {
                TenantId = tenantId,
                SubscriptionId = subscription.Id,
                BillingPeriodId = period.Id,
                Purpose = PaymentIntentPurpose.Initial,
                TargetPlanDefinitionId = plan.Id,
                TargetCycle = BillingCycle.Monthly,
                TotalAmount = 30m,
                IdempotencyKey = reference
            };
            var attempt = new PaymentAttempt
            {
                TenantId = tenantId,
                PaymentIntentId = intent.Id,
                Reference = reference,
                Amount = 30m,
                InitiatedAt = now.AddMinutes(-5)
            };
            attempt.MarkUnknown();
            if (obsolete && scenario == "superseded") intent.Supersede();
            if (obsolete && scenario == "waived") period.Waive(now, "Earlier locked period.");
            if (obsolete && scenario is "partial-settlement-error" or "poll-partial-settlement-error")
            {
                var method = new PaymentMethod { TenantId = tenantId, Kind = PaymentMethodKind.Card, MaskedIdentifier = "Card" };
                context.PaymentMethods.Add(method);
                attempt.PaymentMethodId = method.Id;
            }
            context.AddRange(new Tenant { Id = tenantId, Name = reference, BillingEmail = reference + "@example.com" },
                subscription, period, intent, attempt);
            if (!(obsolete && scenario == "poll-partial-settlement-error"))
                context.Add(new PaystackEventInbox
                {
                    TenantId = tenantId,
                    Reference = reference,
                    ProviderEventId = reference,
                    EventType = "charge.success",
                    PayloadHash = reference,
                    Payload = "{}",
                    ReceivedAt = obsolete ? now.AddMinutes(-2) : now.AddMinutes(-1)
                });
            await context.SaveChangesAsync();
            return (subscription, intent, attempt);
        }
        var old = await Seed(oldTenant, "obsolete-first", true);
        var valid = await Seed(newTenant, "valid-second", false);
        db.TenantContext.TenantId = null;
        var gateway = new Gateway(scenario is "partial-settlement-error" or "poll-partial-settlement-error");
        IBillingSettlementService settlement = new BillingSettlementService(context, db.TenantContext);
        if (scenario == "concurrency") settlement = new ConflictingSettlement(settlement);
        var processor = new PaystackWebhookProcessor(context, Options.Create(new PaystackOptions()), new UnusedInvoiceService(),
            gateway, db.TenantContext, settlement);
        await processor.ReconcilePendingAsync();
        context.ChangeTracker.Clear();
        (await context.PaymentIntents.IgnoreQueryFilters().SingleAsync(i => i.Id == valid.Intent.Id)).Status.Should().Be(PaymentIntentStatus.Succeeded);
        (await context.Subscriptions.IgnoreQueryFilters().SingleAsync(s => s.Id == valid.Subscription.Id)).Status.Should().Be(SubscriptionStatus.Active);
        (await context.BillingInvoices.IgnoreQueryFilters().CountAsync(i => i.TenantId == newTenant)).Should().Be(1);
        (await context.Subscriptions.IgnoreQueryFilters().SingleAsync(s => s.Id == old.Subscription.Id)).Status.Should().Be(SubscriptionStatus.Trialing);
        (await context.PaymentIntents.IgnoreQueryFilters().SingleAsync(i => i.Id == old.Intent.Id)).Status.Should().NotBe(PaymentIntentStatus.Succeeded);
        (await context.BillingInvoices.IgnoreQueryFilters().CountAsync(i => i.TenantId == oldTenant)).Should().Be(0);
        if (scenario != "poll-partial-settlement-error")
        {
            var oldInbox = await context.PaystackEventInbox.IgnoreQueryFilters().SingleAsync(i => i.Reference == old.Attempt.Reference);
            if (scenario is "superseded" or "waived") oldInbox.Status.Should().NotBe(PaystackEventStatus.Received);
            else oldInbox.SafeErrorSummary.Should().NotBeNullOrWhiteSpace();
        }
        await processor.ReconcilePendingAsync();
        (await context.BillingInvoices.IgnoreQueryFilters().CountAsync(i => i.TenantId == newTenant)).Should().Be(1);
    }

    [Fact]
    public async Task Background_poll_does_not_reverify_a_superseded_collection()
    {
        using var db = new TestDb(Guid.NewGuid());
        await using var context = db.CreateContext();
        var tenantId = db.TenantContext.TenantId!.Value;
        var plan = new PlanDefinition { Name = "Paid" };
        var subscription = new Subscription { TenantId = tenantId, PlanDefinitionId = plan.Id };
        var intent = new PaymentIntent { TenantId = tenantId, SubscriptionId = subscription.Id, IdempotencyKey = "superseded-poll" };
        intent.Supersede();
        var attempt = new PaymentAttempt
        {
            TenantId = tenantId,
            PaymentIntentId = intent.Id,
            Reference = "superseded-poll",
            InitiatedAt = DateTime.UtcNow.AddHours(-1)
        };
        attempt.MarkUnknown();
        context.AddRange(new Tenant { Id = tenantId, Name = "Shop" }, plan, subscription, intent, attempt);
        await context.SaveChangesAsync();
        var gateway = new Gateway(false);
        await new PaystackWebhookProcessor(context, Options.Create(new PaystackOptions()), new UnusedInvoiceService(),
            gateway, db.TenantContext, new BillingSettlementService(context, db.TenantContext)).ReconcilePendingAsync();
        gateway.Verifications.Should().Be(0);
    }

    private sealed class Gateway(bool includeAuthorization) : IPaymentGateway
    {
        public int Verifications { get; private set; }
        public Task<PaymentVerificationResult> VerifyAsync(string reference, CancellationToken cancellationToken = default)
        {
            Verifications++;
            return Task.FromResult(new PaymentVerificationResult(reference, "success", 30m, "GHS",
                includeAuthorization && reference == "obsolete-first" ? "AUTH_private" : null, DateTime.UtcNow));
        }
        public Task<PaymentChargeResult> ChargeAsync(PaymentChargeRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<PaymentInitializationResult> InitializeAuthorizationAsync(PaymentInitializationRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
    private sealed class UnusedInvoiceService : IBillingInvoiceService
    {
        public Task<BillingInvoice> GenerateAndEmailAsync(Subscription subscription, string paymentReference, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
    private sealed class ConflictingSettlement(IBillingSettlementService inner) : IBillingSettlementService
    {
        public Task<bool> SettleAsync(string reference, decimal verifiedAmount, string verifiedCurrency, DateTime confirmedAt,
            CancellationToken cancellationToken = default, string? authorizationCode = null, string? cardBrand = null,
            string? cardLast4 = null, int? cardExpiryMonth = null, int? cardExpiryYear = null) =>
            reference == "obsolete-first" ? throw new DbUpdateConcurrencyException("Concurrent settlement.") :
            inner.SettleAsync(reference, verifiedAmount, verifiedCurrency, confirmedAt, cancellationToken,
                authorizationCode, cardBrand, cardLast4, cardExpiryMonth, cardExpiryYear);
    }
}
