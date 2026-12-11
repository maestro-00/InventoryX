using FluentAssertions;
using InventoryX.Application.Options;
using InventoryX.Application.Services.IServices;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.BackgroundJobs;
using InventoryX.Infrastructure.Data;
using InventoryX.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace InventoryX.Infrastructure.Tests.BackgroundJobs;

public sealed class BillingRenewalTests : IDisposable
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly TestDb _db;

    public BillingRenewalTests() => _db = new TestDb();

    [Fact]
    public async Task Two_ticks_charge_and_invoice_one_anchored_card_period()
    {
        _db.TenantContext.TenantId = _tenantId;
        await using var context = _db.CreateContext();
        await SeedDueAsync(context, PaymentMethodKind.Card);
        var gateway = new FakeGateway { ChargeStatus = "success" };
        using var services = Services(context, gateway);
        var worker = new BillingWorker(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<BillingWorker>.Instance);

        await worker.ProcessAsync(CancellationToken.None);
        await worker.ProcessAsync(CancellationToken.None);

        gateway.ChargeCalls.Should().Be(1);
        (await context.PaymentAttempts.CountAsync()).Should().Be(1);
        (await context.PaymentIntents.CountAsync(item => item.Purpose == PaymentIntentPurpose.Renewal)).Should().Be(1);
        (await context.BillingInvoices.CountAsync()).Should().Be(1);
        (await context.Subscriptions.SingleAsync()).CurrentPeriodEnd.Should().BeAfter(DateTime.UtcNow);
    }

    [Fact]
    public async Task Unknown_card_outcome_keeps_one_attempt_until_verification()
    {
        _db.TenantContext.TenantId = _tenantId;
        await using var context = _db.CreateContext();
        await SeedDueAsync(context, PaymentMethodKind.Card);
        var gateway = new FakeGateway { ThrowOnCharge = true, VerificationStatus = "pending" };
        using var services = Services(context, gateway);
        var worker = new BillingWorker(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<BillingWorker>.Instance);

        await worker.ProcessAsync(CancellationToken.None);
        await worker.ProcessAsync(CancellationToken.None);

        gateway.ChargeCalls.Should().Be(1);
        (await context.PaymentAttempts.SingleAsync()).Status.Should().Be(PaymentAttemptStatus.Unknown);
        (await context.BillingInvoices.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Mobile_money_renewal_requests_new_approval_and_never_reuses_authorization()
    {
        _db.TenantContext.TenantId = _tenantId;
        await using var context = _db.CreateContext();
        await SeedDueAsync(context, PaymentMethodKind.MobileMoney);
        var gateway = new FakeGateway { ChargeStatus = "pay_offline" };
        using var services = Services(context, gateway);
        var worker = new BillingWorker(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<BillingWorker>.Instance);

        await worker.ProcessAsync(CancellationToken.None);

        gateway.ChargeCalls.Should().Be(1);
        gateway.LastCharge!.AuthorizationCode.Should().BeNull();
        gateway.LastCharge.Msisdn.Should().Be("0241234567");
        (await context.PaymentAttempts.SingleAsync()).Status.Should().Be(PaymentAttemptStatus.AwaitingApproval);
        (await context.BillingInvoices.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Mobile_money_approval_is_prompted_before_due_date_without_early_grace()
    {
        _db.TenantContext.TenantId = _tenantId;
        await using var context = _db.CreateContext();
        await SeedDueAsync(context, PaymentMethodKind.MobileMoney, DateTime.UtcNow.AddHours(12));
        var gateway = new FakeGateway { ChargeStatus = "pay_offline", VerificationStatus = "pending" };
        using var services = Services(context, gateway);
        var worker = new BillingWorker(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<BillingWorker>.Instance);

        await worker.ProcessAsync(CancellationToken.None);
        await worker.ProcessAsync(CancellationToken.None);

        gateway.ChargeCalls.Should().Be(1);
        (await context.PaymentAttempts.SingleAsync()).Status.Should().Be(PaymentAttemptStatus.AwaitingApproval);
        (await context.Subscriptions.SingleAsync()).Status.Should().Be(SubscriptionStatus.Active);
        (await context.BillingInvoices.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Concurrent_ticks_do_not_charge_the_same_period_twice()
    {
        _db.TenantContext.TenantId = _tenantId;
        await using (var seed = _db.CreateContext())
            await SeedDueAsync(seed, PaymentMethodKind.Card);
        var gateway = new FakeGateway
        {
            ChargeStatus = "pending",
            VerificationStatus = "pending",
            ChargeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            ReleaseCharge = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        using var services = ScopedServices(gateway);
        var worker = new BillingWorker(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<BillingWorker>.Instance);

        var firstTick = worker.ProcessAsync(CancellationToken.None);
        await gateway.ChargeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.ProcessAsync(CancellationToken.None);
        gateway.ReleaseCharge.SetResult();
        await firstTick;

        await using var check = _db.CreateContext();
        gateway.ChargeCalls.Should().Be(1);
        (await check.PaymentAttempts.CountAsync()).Should().Be(1);
        (await check.PaymentIntents.CountAsync(item => item.Purpose == PaymentIntentPurpose.Renewal))
            .Should().Be(1);
    }

    [Fact]
    public async Task Scheduled_cancellation_at_paid_boundary_stops_the_next_charge()
    {
        _db.TenantContext.TenantId = _tenantId;
        await using var context = _db.CreateContext();
        await SeedDueAsync(context, PaymentMethodKind.Card);
        var subscription = await context.Subscriptions.SingleAsync();
        context.ScheduledSubscriptionChanges.Add(new ScheduledSubscriptionChange
        {
            TenantId = _tenantId,
            SubscriptionId = subscription.Id,
            Kind = ScheduledChangeKind.Cancel,
            EffectiveAt = subscription.CurrentPeriodEnd,
        });
        subscription.CancelledAt = subscription.CurrentPeriodEnd;
        await context.SaveChangesAsync();
        var gateway = new FakeGateway { ChargeStatus = "success" };
        using var services = Services(context, gateway);
        var worker = new BillingWorker(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<BillingWorker>.Instance);

        await worker.ProcessAsync(CancellationToken.None);

        gateway.ChargeCalls.Should().Be(0);
        (await context.ScheduledSubscriptionChanges.SingleAsync()).Status.Should().Be(ScheduledChangeStatus.Applied);
        (await context.Subscriptions.SingleAsync()).Status.Should().Be(SubscriptionStatus.PurgePending);
    }

    [Fact]
    public async Task Past_due_subscription_is_not_retried_twice_in_one_day()
    {
        _db.TenantContext.TenantId = _tenantId;
        await using var context = _db.CreateContext();
        await SeedDueAsync(context, PaymentMethodKind.Card);
        var subscription = await context.Subscriptions.SingleAsync();
        subscription.Status = SubscriptionStatus.PastDue;
        subscription.GraceExpiresAt = DateTime.UtcNow.AddDays(6);
        subscription.LastChargeAttemptAt = DateTime.UtcNow.AddHours(-12);
        await context.SaveChangesAsync();
        var gateway = new FakeGateway { ChargeStatus = "success" };
        using var services = Services(context, gateway);
        var worker = new BillingWorker(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<BillingWorker>.Instance);

        await worker.ProcessAsync(CancellationToken.None);

        gateway.ChargeCalls.Should().Be(0);
    }

    [Theory]
    [InlineData("owner@example.com", 1)]
    [InlineData("billing@example.com", 2)]
    public async Task Production_failure_queues_one_durable_notice_per_distinct_owner_and_contact(string contact, int count)
    {
        _db.TenantContext.TenantId = _tenantId;
        await using var context = _db.CreateContext();
        await SeedDueAsync(context, PaymentMethodKind.Card);
        (await context.Tenants.SingleAsync()).BillingEmail = contact;
        context.Users.Add(new InventoryX.Domain.Models.User
        {
            Id = "owner",
            TenantId = _tenantId,
            IsOwner = true,
            Email = "OWNER@example.com",
            UserName = "owner"
        });
        await context.SaveChangesAsync();
        var gateway = new FakeGateway { ChargeStatus = "failed" };
        using var services = Services(context, gateway);
        var worker = new BillingWorker(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<BillingWorker>.Instance);
        await worker.ProcessAsync(CancellationToken.None);
        await worker.ProcessAsync(CancellationToken.None);
        gateway.ChargeCalls.Should().Be(1);
        var messages = await context.OutboxMessages.Where(m => m.Type == EmailOutbox.HtmlType).ToListAsync();
        messages.Should().HaveCount(count);
        foreach (var message in messages)
        {
            var payload = EmailOutbox.Deserialize(message);
            payload.HtmlBody.Should().Contain("30").And.Contain("GHS").And.Contain("/settings/billing");
        }
        (await context.Notifications.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Disabled_renewals_preserve_period_without_initiating_a_charge()
    {
        _db.TenantContext.TenantId = _tenantId;
        await using var context = _db.CreateContext();
        await SeedDueAsync(context, PaymentMethodKind.Card);
        var gateway = new FakeGateway { ChargeStatus = "success" };
        using var services = Services(context, gateway, enableRenewals: false);
        await new BillingWorker(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<BillingWorker>.Instance)
            .ProcessAsync(CancellationToken.None);
        gateway.ChargeCalls.Should().Be(0);
        (await context.BillingPeriods.CountAsync()).Should().Be(0);
        (await context.Subscriptions.SingleAsync()).Status.Should().Be(SubscriptionStatus.Active);
    }

    [Fact]
    public async Task Confirmed_failure_retries_next_day_and_releases_the_collection_reservation()
    {
        _db.TenantContext.TenantId = _tenantId;
        await using var context = _db.CreateContext();
        await SeedDueAsync(context, PaymentMethodKind.Card);
        var gateway = new FakeGateway { ChargeStatus = "failed" };
        using var services = Services(context, gateway);
        var worker = new BillingWorker(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<BillingWorker>.Instance);
        await worker.ProcessAsync(CancellationToken.None);
        (await context.BillingIdempotencyRecords.CountAsync()).Should().Be(0);
        var subscription = await context.Subscriptions.SingleAsync();
        var deadline = subscription.GraceExpiresAt;
        subscription.LastChargeAttemptAt = DateTime.UtcNow.AddDays(-1).AddMinutes(-1);
        await context.SaveChangesAsync();
        gateway.ChargeStatus = "success";
        await worker.ProcessAsync(CancellationToken.None);
        gateway.ChargeCalls.Should().Be(2);
        (await context.PaymentAttempts.CountAsync()).Should().Be(2);
        (await context.BillingInvoices.CountAsync()).Should().Be(1);
        subscription.Status.Should().Be(SubscriptionStatus.Active);
        (await context.BillingIdempotencyRecords.CountAsync()).Should().Be(0);
        deadline.Should().NotBeNull();
    }

    [Fact]
    public async Task Scheduled_free_downgrade_applies_without_charging_or_starting_grace()
    {
        _db.TenantContext.TenantId = _tenantId;
        await using var context = _db.CreateContext();
        await SeedDueAsync(context, PaymentMethodKind.Card);
        var subscription = await context.Subscriptions.SingleAsync();
        var free = new PlanDefinition { Name = "Free", Tier = PlanTier.Free, MonthlyPrice = 0m };
        context.PlanDefinitions.Add(free);
        context.ScheduledSubscriptionChanges.Add(new ScheduledSubscriptionChange
        {
            TenantId = _tenantId,
            SubscriptionId = subscription.Id,
            Kind = ScheduledChangeKind.Downgrade,
            TargetPlanDefinitionId = free.Id,
            EffectiveAt = subscription.CurrentPeriodEnd,
        });
        await context.SaveChangesAsync();
        var gateway = new FakeGateway { ChargeStatus = "success" };
        using var services = Services(context, gateway);
        var worker = new BillingWorker(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<BillingWorker>.Instance);
        await worker.ProcessAsync(CancellationToken.None);
        await worker.ProcessAsync(CancellationToken.None);
        gateway.ChargeCalls.Should().Be(0);
        subscription.PlanDefinitionId.Should().Be(free.Id);
        subscription.Status.Should().Be(SubscriptionStatus.Active);
        (await context.PaymentIntents.CountAsync()).Should().Be(0);
        (await context.BillingPeriods.CountAsync()).Should().Be(0);
        (await context.ScheduledSubscriptionChanges.SingleAsync()).Status.Should().Be(ScheduledChangeStatus.Applied);
    }

    [Fact]
    public async Task Retention_warning_reaches_owner_without_billing_contact_and_is_not_queued_twice()
    {
        _db.TenantContext.TenantId = _tenantId;
        await using var context = _db.CreateContext();
        await SeedDueAsync(context, PaymentMethodKind.Card);
        var subscription = await context.Subscriptions.SingleAsync();
        subscription.Status = SubscriptionStatus.PurgePending;
        subscription.CancelledAt = DateTime.UtcNow.AddDays(-89);
        subscription.PurgeAt = subscription.CancelledAt.Value.AddDays(90);
        (await context.Tenants.SingleAsync()).BillingEmail = null;
        context.Users.Add(new InventoryX.Domain.Models.User
        {
            Id = "retained-owner",
            TenantId = _tenantId,
            IsOwner = true,
            Email = "owner@example.com"
        });
        await context.SaveChangesAsync();
        using var services = Services(context, new FakeGateway());
        var worker = new BillingWorker(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<BillingWorker>.Instance);
        await worker.ProcessAsync(CancellationToken.None);
        await worker.ProcessAsync(CancellationToken.None);
        var emails = await context.OutboxMessages.Where(m => m.Type == EmailOutbox.HtmlType).ToListAsync();
        emails.Should().ContainSingle();
        EmailOutbox.Deserialize(emails[0]).To.Should().Be("owner@example.com");
        EmailOutbox.Deserialize(emails[0]).HtmlBody.Should().Contain("UTC").And.Contain("/settings/billing");
        (await context.Notifications.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Purge_eligibility_never_shortens_the_ninety_day_retention_floor()
    {
        _db.TenantContext.TenantId = _tenantId;
        await using var context = _db.CreateContext();
        await SeedDueAsync(context, PaymentMethodKind.Card);
        var subscription = await context.Subscriptions.SingleAsync();
        subscription.Status = SubscriptionStatus.PurgePending;
        subscription.CancelledAt = DateTime.UtcNow.AddDays(-20);
        subscription.PurgeAt = DateTime.UtcNow.AddDays(-1);
        subscription.RetentionWarningAcceptedAt = DateTime.UtcNow.AddDays(-10);
        await context.SaveChangesAsync();
        using var services = Services(context, new FakeGateway());
        await new BillingWorker(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<BillingWorker>.Instance)
            .ProcessAsync(CancellationToken.None);
        subscription.PurgeAt.Should().BeOnOrAfter(subscription.CancelledAt.Value.AddDays(90));
        (await context.OutboxMessages.AnyAsync(m => m.Type == "tenant.purge.requested")).Should().BeFalse();
    }

    [Fact]
    public async Task Worker_commits_each_tenant_transition_in_its_own_scope()
    {
        _db.TenantContext.TenantId = _tenantId;
        await using (var seed = _db.CreateContext())
        {
            await SeedDueAsync(seed, PaymentMethodKind.Card);
            (await seed.Subscriptions.SingleAsync()).CurrentPaymentMethodId = null;
            await seed.SaveChangesAsync();
        }
        var otherTenant = Guid.NewGuid();
        _db.TenantContext.TenantId = otherTenant;
        await using (var seed = _db.CreateContext())
        {
            var planId = await seed.PlanDefinitions.Select(p => p.Id).SingleAsync();
            seed.Tenants.Add(new Tenant { Id = otherTenant, Name = "Other Shop" });
            seed.Subscriptions.Add(new Subscription
            {
                TenantId = otherTenant,
                PlanDefinitionId = planId,
                Status = SubscriptionStatus.Active,
                CurrentPeriodEnd = DateTime.UtcNow.AddMinutes(-5)
            });
            await seed.SaveChangesAsync();
        }
        using var services = ScopedServices(new FakeGateway());
        await new BillingWorker(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<BillingWorker>.Instance)
            .ProcessAsync(CancellationToken.None);
        await using var check = _db.CreateContext();
        var subscriptions = await check.Subscriptions.IgnoreQueryFilters().ToListAsync();
        subscriptions.Should().HaveCount(2).And.OnlyContain(s => s.Status == SubscriptionStatus.PastDue);
        subscriptions.Select(s => s.TenantId).Should().BeEquivalentTo([_tenantId, otherTenant]);
    }

    [Fact]
    public async Task Late_owner_warning_postpones_deadline_and_deduplicates_correction_and_new_warning()
    {
        _db.TenantContext.TenantId = _tenantId;
        await using var context = _db.CreateContext();
        await SeedDueAsync(context, PaymentMethodKind.Card);
        var subscription = await context.Subscriptions.SingleAsync();
        subscription.Status = SubscriptionStatus.PurgePending;
        subscription.CancelledAt = DateTime.UtcNow.AddDays(-100);
        subscription.PurgeAt = DateTime.UtcNow.AddDays(-1);
        var accepted = DateTime.UtcNow.AddDays(-1);
        subscription.RetentionWarningAcceptedAt = accepted;
        context.Users.Add(new InventoryX.Domain.Models.User
        {
            Id = "late-owner",
            TenantId = _tenantId,
            IsOwner = true,
            Email = "owner@example.com"
        });
        await context.SaveChangesAsync();
        using var services = Services(context, new FakeGateway());
        var worker = new BillingWorker(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<BillingWorker>.Instance);
        await worker.ProcessAsync(CancellationToken.None);
        var corrected = subscription.PurgeAt;
        await worker.ProcessAsync(CancellationToken.None);
        subscription.PurgeAt.Should().Be(corrected).And.BeOnOrAfter(accepted.AddDays(7));
        subscription.RetentionWarningAcceptedAt.Should().BeNull("the corrected final deadline needs its own accepted owner warning");
        var messages = await context.OutboxMessages.ToListAsync();
        messages.Should().HaveCount(2).And.OnlyContain(m => m.Type == EmailOutbox.HtmlType);
        messages.Select(m => EmailOutbox.Deserialize(m).HtmlBody).Should().OnlyContain(body => body.Contains("UTC") && body.Contains("/settings/billing"));
    }

    [Fact]
    public async Task Eligible_purge_request_is_durable_and_not_queued_twice()
    {
        _db.TenantContext.TenantId = _tenantId;
        await using var context = _db.CreateContext();
        await SeedDueAsync(context, PaymentMethodKind.Card);
        var subscription = await context.Subscriptions.SingleAsync();
        subscription.Status = SubscriptionStatus.PurgePending;
        subscription.CancelledAt = DateTime.UtcNow.AddDays(-100);
        subscription.PurgeAt = DateTime.UtcNow.AddDays(-1);
        subscription.RetentionWarningAcceptedAt = subscription.PurgeAt.Value.AddDays(-8);
        await context.SaveChangesAsync();
        using var services = Services(context, new FakeGateway());
        var worker = new BillingWorker(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<BillingWorker>.Instance);
        await worker.ProcessAsync(CancellationToken.None);
        await worker.ProcessAsync(CancellationToken.None);
        (await context.OutboxMessages.Where(m => m.Type == "tenant.purge.requested").ToListAsync()).Should().ContainSingle();
        (await context.Tenants.AnyAsync(t => t.Id == _tenantId)).Should().BeTrue("deletion is dispatched by the separately gated consumer");
    }

    [Fact]
    public async Task Existing_mobile_approval_gets_one_daily_prompt_without_a_second_collection()
    {
        _db.TenantContext.TenantId = _tenantId;
        await using var context = _db.CreateContext();
        var due = DateTime.UtcNow.AddDays(-1);
        await SeedDueAsync(context, PaymentMethodKind.MobileMoney, due);
        var subscription = await context.Subscriptions.SingleAsync();
        subscription.Status = SubscriptionStatus.PastDue;
        subscription.GraceExpiresAt = due.AddDays(7);
        subscription.LastChargeAttemptAt = due.AddMinutes(-1);
        var period = new BillingPeriod
        {
            TenantId = _tenantId,
            SubscriptionId = subscription.Id,
            PlanDefinitionId = subscription.PlanDefinitionId,
            StartAt = due,
            EndAt = due.AddMonths(1),
            BaseAmount = 30m,
            TotalAmount = 30m
        };
        period.MarkPastDue();
        var intent = new PaymentIntent
        {
            TenantId = _tenantId,
            SubscriptionId = subscription.Id,
            BillingPeriodId = period.Id,
            Purpose = PaymentIntentPurpose.Renewal,
            TotalAmount = 30m,
            IdempotencyKey = "approval-due"
        };
        var attempt = new PaymentAttempt
        {
            TenantId = _tenantId,
            PaymentIntentId = intent.Id,
            PaymentMethodId = subscription.CurrentPaymentMethodId,
            Status = PaymentAttemptStatus.AwaitingApproval,
            Reference = "existing-approval",
            Amount = 30m,
            InitiatedAt = due
        };
        context.AddRange(period, intent, attempt);
        await InventoryX.Application.Services.BillingCollectionReservation.AcquireAsync(context, intent, default);
        await context.SaveChangesAsync();
        var gateway = new FakeGateway { VerificationStatus = "pending" };
        using var services = Services(context, gateway);
        var worker = new BillingWorker(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<BillingWorker>.Instance);
        await worker.ProcessAsync(CancellationToken.None);
        await worker.ProcessAsync(CancellationToken.None);
        gateway.ChargeCalls.Should().Be(0);
        (await context.PaymentAttempts.CountAsync()).Should().Be(1);
        subscription.GraceExpiresAt.Should().Be(due.AddDays(7));
        var emails = await context.OutboxMessages.Where(m => m.Type == EmailOutbox.HtmlType).ToListAsync();
        emails.Count(m => EmailOutbox.Deserialize(m).Subject == "Approve your renewal payment").Should().Be(1);
    }

    [Fact]
    public async Task A_rejected_renewal_settlement_cannot_save_partial_access_or_invoice_state()
    {
        _db.TenantContext.TenantId = _tenantId;
        await using var context = _db.CreateContext();
        await SeedDueAsync(context, PaymentMethodKind.Card);
        var subscription = await context.Subscriptions.SingleAsync();
        subscription.Status = SubscriptionStatus.PastDue;
        subscription.GraceExpiresAt = subscription.CurrentPeriodEnd.AddDays(7);
        await context.SaveChangesAsync();
        var originalEnd = subscription.CurrentPeriodEnd;
        using var services = Services(context, new FakeGateway { ChargeStatus = "success" },
            settlementOverride: new RejectedSettlement(context));
        await new BillingWorker(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<BillingWorker>.Instance)
            .ProcessAsync(CancellationToken.None);
        context.ChangeTracker.Clear();
        (await context.Subscriptions.SingleAsync()).Status.Should().Be(SubscriptionStatus.PastDue);
        (await context.Subscriptions.SingleAsync()).CurrentPeriodEnd.Should().Be(originalEnd);
        (await context.PaymentIntents.SingleAsync()).Status.Should().Be(PaymentIntentStatus.Pending);
        (await context.PaymentAttempts.SingleAsync()).Status.Should().Be(PaymentAttemptStatus.Unknown);
        (await context.BillingInvoices.CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(BillingCycle.Monthly, BillingCycle.Annual)]
    [InlineData(BillingCycle.Annual, BillingCycle.Monthly)]
    public async Task Cycle_switch_prices_from_its_effective_boundary(BillingCycle source, BillingCycle target)
    {
        _db.TenantContext.TenantId = _tenantId;
        await using var context = _db.CreateContext();
        var due = DateTime.UtcNow.AddMinutes(-2);
        await SeedDueAsync(context, PaymentMethodKind.Card, due);
        var subscription = await context.Subscriptions.SingleAsync();
        subscription.BillingCycle = source;
        subscription.BillingAnchor = source == BillingCycle.Monthly ? due.AddMonths(-1) : due.AddYears(-1);
        subscription.CurrentPeriodStart = subscription.BillingAnchor;
        context.ScheduledSubscriptionChanges.Add(new ScheduledSubscriptionChange
        {
            TenantId = _tenantId,
            SubscriptionId = subscription.Id,
            Kind = ScheduledChangeKind.CycleSwitch,
            TargetCycle = target,
            EffectiveAt = due
        });
        await context.SaveChangesAsync();
        using var services = Services(context, new FakeGateway { ChargeStatus = "pending", VerificationStatus = "pending" });

        await new BillingWorker(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<BillingWorker>.Instance)
            .ProcessAsync(CancellationToken.None);

        var period = await context.BillingPeriods.SingleAsync();
        period.StartAt.Should().Be(due);
        period.EndAt.Should().Be(target == BillingCycle.Annual ? due.AddYears(1) : due.AddMonths(1));
        subscription.BillingAnchor.Should().Be(due);
    }

    [Fact]
    public async Task Renewal_bills_published_GHS_even_when_inventory_uses_USD()
    {
        _db.TenantContext.TenantId = _tenantId;
        await using var context = _db.CreateContext();
        await SeedDueAsync(context, PaymentMethodKind.Card);
        (await context.Tenants.SingleAsync()).Currency = "USD";
        await context.SaveChangesAsync();
        var gateway = new FakeGateway { ChargeStatus = "pending", VerificationStatus = "pending" };
        using var services = Services(context, gateway);

        await new BillingWorker(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<BillingWorker>.Instance)
            .ProcessAsync(CancellationToken.None);

        gateway.LastCharge!.Currency.Should().Be("GHS");
        (await context.BillingPeriods.SingleAsync()).Currency.Should().Be("GHS");
        (await context.PaymentIntents.SingleAsync()).Currency.Should().Be("GHS");
        (await context.PaymentAttempts.SingleAsync()).Currency.Should().Be("GHS");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Advance_mobile_money_uses_scheduled_terms_and_applies_paid_access_only_when_due(bool cycleSwitch, bool cancelAfterPayment)
    {
        _db.TenantContext.TenantId = _tenantId;
        await using var context = _db.CreateContext();
        var now = DateTime.UtcNow;
        var due = now.AddHours(12);
        await SeedDueAsync(context, PaymentMethodKind.MobileMoney, due);
        var subscription = await context.Subscriptions.SingleAsync();
        var originalPlan = subscription.PlanDefinitionId;
        var targetPlan = new PlanDefinition { Name = "Target", Tier = PlanTier.Standard, MonthlyPrice = 15m, AnnualPrice = 150m };
        context.PlanDefinitions.Add(targetPlan);
        var change = new ScheduledSubscriptionChange
        {
            TenantId = _tenantId,
            SubscriptionId = subscription.Id,
            Kind = cycleSwitch ? ScheduledChangeKind.CycleSwitch : ScheduledChangeKind.Downgrade,
            TargetPlanDefinitionId = cycleSwitch ? originalPlan : targetPlan.Id,
            TargetCycle = cycleSwitch ? BillingCycle.Annual : BillingCycle.Monthly,
            QuotedNextPeriodAmount = cycleSwitch ? 300m : 15m,
            EffectiveAt = due
        };
        (await context.PlanDefinitions.SingleAsync(p => p.Id == originalPlan)).AnnualPrice = 300m;
        context.ScheduledSubscriptionChanges.Add(change);
        await context.SaveChangesAsync();
        var gateway = new FakeGateway { ChargeStatus = "success" };
        using var services = Services(context, gateway);
        var time = new WorkerClock(now);
        var worker = new BillingWorker(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<BillingWorker>.Instance, time);

        await worker.ProcessAsync(CancellationToken.None);

        var period = await context.BillingPeriods.SingleAsync();
        period.StartAt.Should().Be(due);
        period.EndAt.Should().Be(cycleSwitch ? due.AddYears(1) : due.AddMonths(1));
        period.PlanDefinitionId.Should().Be(cycleSwitch ? originalPlan : targetPlan.Id);
        period.TotalAmount.Should().Be(cycleSwitch ? 300m : 15m);
        period.Status.Should().Be(BillingPeriodStatus.Paid);
        subscription.CurrentPeriodStart.Should().Be(due.AddMonths(-1));
        subscription.CurrentPeriodEnd.Should().Be(period.EndAt);
        subscription.PlanDefinitionId.Should().Be(originalPlan);
        subscription.BillingCycle.Should().Be(BillingCycle.Monthly);
        change.Status.Should().Be(ScheduledChangeStatus.Scheduled);
        if (cancelAfterPayment)
        {
            await new InventoryX.Application.Commands.RequestHandlers.Billing.CancelSubscriptionCommandHandler(context)
                .Handle(new InventoryX.Application.Commands.Requests.Billing.CancelSubscriptionCommand(), CancellationToken.None);
            subscription.CancelledAt.Should().Be(period.EndAt);
            change.Status.Should().Be(ScheduledChangeStatus.Reversed);
        }
        time.Now = due.AddMinutes(1);
        await worker.ProcessAsync(CancellationToken.None);
        await worker.ProcessAsync(CancellationToken.None);
        subscription.CurrentPeriodEnd.Should().Be(period.EndAt);
        subscription.PlanDefinitionId.Should().Be(period.PlanDefinitionId);
        subscription.BillingCycle.Should().Be(period.Cycle);
        gateway.ChargeCalls.Should().Be(1);
        (await context.BillingInvoices.CountAsync()).Should().Be(1);
        change.Status.Should().Be(cancelAfterPayment ? ScheduledChangeStatus.Reversed : ScheduledChangeStatus.Applied);
        subscription.Status.Should().Be(SubscriptionStatus.Active);
        if (cancelAfterPayment)
        {
            time.Now = period.EndAt.AddMinutes(1);
            await worker.ProcessAsync(CancellationToken.None);
            subscription.Status.Should().Be(SubscriptionStatus.PurgePending);
            gateway.ChargeCalls.Should().Be(1);
        }
    }

    [Fact]
    public async Task Advance_approval_does_not_charge_a_scheduled_Free_period()
    {
        _db.TenantContext.TenantId = _tenantId;
        await using var context = _db.CreateContext();
        var due = DateTime.UtcNow.AddHours(12);
        await SeedDueAsync(context, PaymentMethodKind.MobileMoney, due);
        var subscription = await context.Subscriptions.SingleAsync();
        var free = new PlanDefinition { Name = "Free", Tier = PlanTier.Free };
        context.AddRange(free, new ScheduledSubscriptionChange
        {
            TenantId = _tenantId,
            SubscriptionId = subscription.Id,
            Kind = ScheduledChangeKind.Downgrade,
            TargetPlanDefinitionId = free.Id,
            TargetCycle = BillingCycle.Monthly,
            QuotedNextPeriodAmount = 0m,
            EffectiveAt = due
        });
        await context.SaveChangesAsync();
        var gateway = new FakeGateway { ChargeStatus = "success" };
        using var services = Services(context, gateway);
        var time = new WorkerClock(DateTime.UtcNow);
        var worker = new BillingWorker(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<BillingWorker>.Instance, time);

        await worker.ProcessAsync(CancellationToken.None);
        gateway.ChargeCalls.Should().Be(0);
        time.Now = due.AddMinutes(1);
        await worker.ProcessAsync(CancellationToken.None);
        gateway.ChargeCalls.Should().Be(0);
        subscription.PlanDefinitionId.Should().Be(free.Id);
        (await context.PaymentIntents.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Approval_confirmed_before_due_honors_its_paid_coverage_when_cancellation_was_scheduled_while_pending()
    {
        _db.TenantContext.TenantId = _tenantId;
        await using var context = _db.CreateContext();
        var now = DateTime.UtcNow;
        var due = now.AddHours(12);
        await SeedDueAsync(context, PaymentMethodKind.MobileMoney, due);
        var subscription = await context.Subscriptions.SingleAsync();
        var gateway = new FakeGateway { ChargeStatus = "pay_offline", VerificationStatus = "pending" };
        using var services = Services(context, gateway);
        var time = new WorkerClock(now);
        var worker = new BillingWorker(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<BillingWorker>.Instance, time);
        await worker.ProcessAsync(CancellationToken.None);
        await new InventoryX.Application.Commands.RequestHandlers.Billing.CancelSubscriptionCommandHandler(context)
            .Handle(new InventoryX.Application.Commands.Requests.Billing.CancelSubscriptionCommand(), CancellationToken.None);
        subscription.CancelledAt.Should().Be(due);
        var attempt = await context.PaymentAttempts.SingleAsync();
        var period = await context.BillingPeriods.SingleAsync();

        await new BillingSettlementService(context, _db.TenantContext, clock: time)
            .SettleAsync(attempt.Reference, attempt.Amount, attempt.Currency, now, CancellationToken.None);

        subscription.CancelledAt.Should().Be(period.EndAt);
        subscription.PurgeAt.Should().Be(period.EndAt.AddDays(90));
        (await context.ScheduledSubscriptionChanges.SingleAsync(c => c.Status == ScheduledChangeStatus.Scheduled))
            .EffectiveAt.Should().Be(period.EndAt);
        time.Now = due.AddMinutes(1);
        await worker.ProcessAsync(CancellationToken.None);
        subscription.Status.Should().Be(SubscriptionStatus.Active);
        gateway.ChargeCalls.Should().Be(1);
        time.Now = period.EndAt.AddMinutes(1);
        await worker.ProcessAsync(CancellationToken.None);
        subscription.Status.Should().Be(SubscriptionStatus.PurgePending);
        gateway.ChargeCalls.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Scheduled_renewal_collects_the_confirmed_next_period_price(bool advance)
    {
        _db.TenantContext.TenantId = _tenantId;
        await using var context = _db.CreateContext();
        var due = advance ? DateTime.UtcNow.AddHours(12) : DateTime.UtcNow.AddMinutes(-2);
        await SeedDueAsync(context, PaymentMethodKind.MobileMoney, due);
        var subscription = await context.Subscriptions.SingleAsync();
        var target = new PlanDefinition { Name = "Confirmed target", Tier = PlanTier.Standard, MonthlyPrice = 20m };
        context.AddRange(target, new ScheduledSubscriptionChange
        {
            TenantId = _tenantId,
            SubscriptionId = subscription.Id,
            Kind = ScheduledChangeKind.Downgrade,
            TargetPlanDefinitionId = target.Id,
            TargetCycle = BillingCycle.Monthly,
            QuotedNextPeriodAmount = 15m,
            EffectiveAt = due
        });
        await context.SaveChangesAsync();
        var gateway = new FakeGateway { ChargeStatus = "pending", VerificationStatus = "pending" };
        using var services = Services(context, gateway);

        await new BillingWorker(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<BillingWorker>.Instance)
            .ProcessAsync(CancellationToken.None);

        gateway.LastCharge!.Amount.Should().Be(15m);
        (await context.BillingPeriods.SingleAsync()).TotalAmount.Should().Be(15m);
    }

    private sealed class WorkerClock(DateTime now) : TimeProvider
    {
        public DateTime Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);
    }

    private sealed class RejectedSettlement(AppDbContext context) : IBillingSettlementService
    {
        public async Task<bool> SettleAsync(string reference, decimal verifiedAmount, string verifiedCurrency,
            DateTime confirmedAt, CancellationToken cancellationToken = default, string? authorizationCode = null,
            string? cardBrand = null, string? cardLast4 = null, int? cardExpiryMonth = null, int? cardExpiryYear = null)
        {
            var attempt = await context.PaymentAttempts.SingleAsync(a => a.Reference == reference, cancellationToken);
            var intent = await context.PaymentIntents.SingleAsync(i => i.Id == attempt.PaymentIntentId, cancellationToken);
            var period = await context.BillingPeriods.SingleAsync(p => p.Id == intent.BillingPeriodId, cancellationToken);
            var subscription = await context.Subscriptions.SingleAsync(s => s.Id == intent.SubscriptionId, cancellationToken);
            InventoryX.Application.Services.SubscriptionStateMachine.SettleVerifiedPayment(subscription, period, intent,
                attempt, verifiedAmount, verifiedCurrency, confirmedAt, DateTime.UtcNow);
            throw new InvalidOperationException("Simulated failure before settlement commit.");
        }
    }

    private async Task SeedDueAsync(AppDbContext context, PaymentMethodKind kind, DateTime? dueAt = null)
    {
        var due = dueAt ?? DateTime.UtcNow.AddMinutes(-2);
        var plan = new PlanDefinition { Name = "Standard", Tier = PlanTier.Standard, MonthlyPrice = 30m };
        var method = new PaymentMethod
        {
            TenantId = _tenantId,
            Kind = kind,
            RenewalMode = kind == PaymentMethodKind.Card ? PaymentRenewalMode.Automatic : PaymentRenewalMode.OwnerApproval,
            Provider = kind == PaymentMethodKind.Card ? "paystack" : "mtn",
            MaskedIdentifier = "**** 4567",
            EncryptedAuthorizationCode = kind == PaymentMethodKind.Card ? "v1:AUTH-1" : null,
            EncryptedPhoneNumber = kind == PaymentMethodKind.MobileMoney ? "v1:0241234567" : null
        };
        method.Activate(due.AddDays(-20));
        context.Tenants.Add(new Tenant { Id = _tenantId, Name = "Shop", BillingEmail = "owner@example.com" });
        context.PlanDefinitions.Add(plan);
        context.PaymentMethods.Add(method);
        context.Subscriptions.Add(new Subscription
        {
            TenantId = _tenantId,
            PlanDefinitionId = plan.Id,
            Status = SubscriptionStatus.Active,
            BillingCycle = BillingCycle.Monthly,
            BillingAnchor = due.AddMonths(-1),
            CurrentPeriodStart = due.AddMonths(-1),
            CurrentPeriodEnd = due,
            CurrentPaymentMethodId = method.Id
        });
        await context.SaveChangesAsync();
    }

    private ServiceProvider Services(AppDbContext context, IPaymentGateway gateway, bool enableRenewals = true,
        IBillingSettlementService? settlementOverride = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Billing:EnableRenewals"] = "true", ["Billing:EnableCollection"] = "true" }).Build());
        services.Configure<BillingRolloutOptions>(options => { options.EnableCollection = true; options.EnableRenewals = enableRenewals; });
        services.AddSingleton(context);
        services.AddSingleton(gateway);
        services.AddSingleton<IPaymentGateway>(gateway);
        services.AddSingleton<ITenantContext>(_db.TenantContext);
        services.AddSingleton<IBillingSecretProtector>(new FakeProtector());
        if (settlementOverride is null) services.AddScoped<IBillingSettlementService, BillingSettlementService>();
        else services.AddSingleton(settlementOverride);
        return services.BuildServiceProvider();
    }

    private ServiceProvider ScopedServices(IPaymentGateway gateway)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Billing:EnableRenewals"] = "true", ["Billing:EnableCollection"] = "true" }).Build());
        services.Configure<BillingRolloutOptions>(options => { options.EnableCollection = true; options.EnableRenewals = true; });
        services.AddScoped(_ => _db.CreateContext());
        services.AddSingleton<IPaymentGateway>(gateway);
        services.AddSingleton<ITenantContext>(_db.TenantContext);
        services.AddSingleton<IBillingSecretProtector>(new FakeProtector());
        services.AddScoped<IBillingSettlementService, BillingSettlementService>();
        return services.BuildServiceProvider();
    }

    private sealed class FakeProtector : IBillingSecretProtector
    {
        public string Protect(Guid tenantId, string secret) => "v1:" + secret;
        public string Unprotect(Guid tenantId, string ciphertext) => ciphertext[3..];
    }

    private sealed class FakeGateway : IPaymentGateway
    {
        public int ChargeCalls { get; private set; }
        public string ChargeStatus { get; set; } = "pending";
        public string VerificationStatus { get; init; } = "success";
        public bool ThrowOnCharge { get; init; }
        public PaymentChargeRequest? LastCharge { get; private set; }
        public TaskCompletionSource? ChargeEntered { get; init; }
        public TaskCompletionSource? ReleaseCharge { get; init; }
        public Task<PaymentInitializationResult> InitializeAuthorizationAsync(PaymentInitializationRequest request,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public async Task<PaymentChargeResult> ChargeAsync(PaymentChargeRequest request,
            CancellationToken cancellationToken = default)
        {
            ChargeCalls++;
            LastCharge = request;
            ChargeEntered?.TrySetResult();
            if (ReleaseCharge is not null)
                await ReleaseCharge.Task.WaitAsync(cancellationToken);
            if (ThrowOnCharge) throw new TimeoutException("Unknown provider outcome.");
            return new PaymentChargeResult(request.Reference!, ChargeStatus);
        }
        public Task<PaymentVerificationResult> VerifyAsync(string reference,
            CancellationToken cancellationToken = default) => Task.FromResult(
                new PaymentVerificationResult(reference, VerificationStatus, LastCharge?.Amount ?? 30m, "GHS", null, DateTime.UtcNow));
    }

    public void Dispose() => _db.Dispose();
}
