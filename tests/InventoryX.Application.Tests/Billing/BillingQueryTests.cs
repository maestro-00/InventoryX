using FluentAssertions;
using InventoryX.Application.Commands.RequestHandlers.Billing;
using InventoryX.Application.Commands.Requests.Billing;
using InventoryX.Application.Queries.RequestHandlers.Billing;
using InventoryX.Application.Queries.Requests.Billing;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models;
using InventoryX.Domain.Models.Catalog;
using InventoryX.Domain.Models.Inventory;
using InventoryX.Domain.Models.Selling;
using InventoryX.Domain.Models.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Tests.Billing;

public sealed class BillingQueryTests : IDisposable
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly TestDb _db;

    public BillingQueryTests() => _db = new TestDb(_tenantId, "owner-1");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reads_deny_paid_mutations_at_grace_or_cancellation_boundary_without_a_worker(bool grace)
    {
        await using var context = _db.CreateContext();
        var plan = new PlanDefinition { Name = "Standard", Tier = PlanTier.Standard, MonthlyPrice = 199m };
        var deadline = DateTime.UtcNow.AddSeconds(-1);
        var subscription = new Subscription
        {
            TenantId = _tenantId,
            PlanDefinitionId = plan.Id,
            Status = grace ? SubscriptionStatus.PastDue : SubscriptionStatus.Active,
            GraceExpiresAt = grace ? deadline : null,
            CancelledAt = grace ? null : deadline,
            CurrentPeriodStart = deadline.AddMonths(-1),
            CurrentPeriodEnd = deadline
        };
        context.AddRange(plan, subscription);
        await context.SaveChangesAsync();
        var result = await new GetCurrentBillingSubscriptionQueryHandler(context).Handle(new GetCurrentBillingSubscriptionQuery(), CancellationToken.None);
        result.CanPerformPaidMutations.Should().BeFalse();
        result.ReadOnlyReason.Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(249)]
    public async Task Outstanding_balance_uses_current_recovery_period_not_newest_unpaid_period(int amount)
    {
        await using var context = _db.CreateContext();
        var anchor = DateTime.UtcNow.AddDays(-5);
        var plan = new PlanDefinition { Name = "Standard", Tier = PlanTier.Standard, MonthlyPrice = 199m };
        var subscription = new Subscription
        {
            TenantId = _tenantId,
            PlanDefinitionId = plan.Id,
            Status = SubscriptionStatus.ReadOnly,
            BillingCycle = BillingCycle.Monthly,
            BillingAnchor = anchor,
            CurrentPeriodStart = anchor.AddMonths(-1),
            CurrentPeriodEnd = anchor
        };
        BillingPeriod Period(DateTime start, decimal total) => new()
        {
            TenantId = _tenantId,
            SubscriptionId = subscription.Id,
            PlanDefinitionId = plan.Id,
            Cycle = BillingCycle.Monthly,
            StartAt = start,
            EndAt = start.AddMonths(1),
            BaseAmount = total,
            TotalAmount = total
        };
        context.AddRange(plan, subscription, Period(anchor, amount), Period(anchor.AddMonths(1), 199m));
        await context.SaveChangesAsync();

        var result = await new GetCurrentBillingSubscriptionQueryHandler(context)
            .Handle(new GetCurrentBillingSubscriptionQuery(), CancellationToken.None);

        result.OutstandingAmount.Should().Be(amount);
    }

    [Fact]
    public async Task Prepaid_future_terms_determine_next_charge_without_changing_current_plan_display()
    {
        await using var context = _db.CreateContext();
        var now = DateTime.UtcNow;
        var due = now.AddHours(12);
        var current = new PlanDefinition { Name = "Current", Tier = PlanTier.Professional, MonthlyPrice = 50m };
        var next = new PlanDefinition { Name = "Next", Tier = PlanTier.Standard, AnnualPrice = 300m };
        var subscription = new Subscription
        {
            TenantId = _tenantId,
            PlanDefinitionId = current.Id,
            Status = SubscriptionStatus.Active,
            BillingCycle = BillingCycle.Monthly,
            CurrentPeriodStart = due.AddMonths(-1),
            CurrentPeriodEnd = due.AddYears(1)
        };
        var period = new BillingPeriod
        {
            TenantId = _tenantId,
            SubscriptionId = subscription.Id,
            PlanDefinitionId = next.Id,
            Cycle = BillingCycle.Annual,
            StartAt = due,
            EndAt = due.AddYears(1),
            TotalAmount = 300m
        };
        period.MarkPaid(now);
        context.AddRange(current, next, subscription, period);
        await context.SaveChangesAsync();

        var result = await new GetCurrentBillingSubscriptionQueryHandler(context)
            .Handle(new GetCurrentBillingSubscriptionQuery(), CancellationToken.None);

        result.Plan.Should().Be("Current");
        result.BillingCycle.Should().Be("Monthly");
        result.NextRenewalAt.Should().Be(period.EndAt);
        result.NextRenewalAmount.Should().Be(300m);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(300)]
    public async Task Scheduled_next_period_displays_the_confirmed_price(decimal nextAmount)
    {
        await using var context = _db.CreateContext();
        var due = DateTime.UtcNow.AddDays(10);
        var current = new PlanDefinition { Name = "Current", Tier = PlanTier.Professional, MonthlyPrice = 50m };
        var target = new PlanDefinition
        {
            Name = "Next",
            Tier = nextAmount == 0m ? PlanTier.Free : PlanTier.Standard,
            AnnualPrice = nextAmount
        };
        var subscription = new Subscription
        {
            TenantId = _tenantId,
            PlanDefinitionId = current.Id,
            Status = SubscriptionStatus.Active,
            BillingCycle = BillingCycle.Monthly,
            CurrentPeriodStart = due.AddMonths(-1),
            CurrentPeriodEnd = due
        };
        context.AddRange(current, target, subscription, new ScheduledSubscriptionChange
        {
            TenantId = _tenantId,
            SubscriptionId = subscription.Id,
            Kind = ScheduledChangeKind.Downgrade,
            EffectiveAt = due,
            TargetPlanDefinitionId = target.Id,
            TargetCycle = BillingCycle.Annual,
            QuotedNextPeriodAmount = nextAmount
        });
        await context.SaveChangesAsync();

        var result = await new GetCurrentBillingSubscriptionQueryHandler(context)
            .Handle(new GetCurrentBillingSubscriptionQuery(), CancellationToken.None);

        result.Plan.Should().Be("Current");
        result.BillingCycle.Should().Be("Monthly");
        result.NextRenewalAt.Should().Be(due);
        result.NextRenewalAmount.Should().Be(nextAmount);
    }

    [Fact]
    public async Task Plans_and_subscription_expose_limits_features_and_usage()
    {
        await using var context = _db.CreateContext();
        var plan = new PlanDefinition
        {
            Name = "Standard",
            Tier = PlanTier.Standard,
            MonthlyPrice = 199m,
            MaxProducts = 5000,
            MonthlySaleCap = 3000,
            PurchaseOrders = true,
        };
        context.PlanDefinitions.Add(plan);
        context.Subscriptions.Add(new Subscription
        {
            PlanDefinitionId = plan.Id,
            Status = SubscriptionStatus.Active,
            CurrentPeriodStart = DateTime.UtcNow,
            CurrentPeriodEnd = DateTime.UtcNow.AddMonths(1),
        });
        context.UsageCounters.Add(new UsageCounter
        {
            Metric = UsageMetric.SalesThisMonth,
            PeriodKey = DateTime.UtcNow.ToString("yyyy-MM"),
            Count = 12,
        });
        await context.SaveChangesAsync();

        var plans = await new GetBillingPlansQueryHandler(context).Handle(new GetBillingPlansQuery(), CancellationToken.None);
        plans.Should().ContainSingle(item => item.Id == plan.Id && item.Features["purchaseOrders"]);
        plans.Single().Currency.Should().Be("GHS");
        plans.Single().ContactSales.Should().BeFalse();
        plans.Single().AnnualSavings.Should().Be(12 * plan.MonthlyPrice - plan.AnnualPrice);
        var subscription = await new GetCurrentBillingSubscriptionQueryHandler(context)
            .Handle(new GetCurrentBillingSubscriptionQuery(), CancellationToken.None);
        subscription.Plan.Should().Be("Standard");
        subscription.Usage.Should().ContainSingle(item => item.Metric == "salesThisMonth" && item.Current == 12 && item.Limit == 3000);
    }

    [Fact]
    public async Task Subscription_counts_existing_resources_when_usage_counters_are_missing()
    {
        await using var context = _db.CreateContext();
        var plan = new PlanDefinition { Name = "Free", Tier = PlanTier.Free };
        context.PlanDefinitions.Add(plan);
        context.Subscriptions.Add(new Subscription
        {
            PlanDefinitionId = plan.Id,
            Status = SubscriptionStatus.Active,
            CurrentPeriodStart = DateTime.UtcNow,
            CurrentPeriodEnd = DateTime.UtcNow.AddMonths(1),
        });
        var location = new Location { Name = "Main Shop" };
        context.Locations.Add(location);
        context.Products.AddRange(new Product { Name = "Soap" }, new Product { Name = "Milk" });
        context.Registers.Add(new Register { Name = "Front till", LocationId = location.Id });
        context.Users.Add(new User { Id = "owner-1", UserName = "owner", TenantId = _tenantId, IsOwner = true });
        await context.SaveChangesAsync();

        var subscription = await new GetCurrentBillingSubscriptionQueryHandler(context)
            .Handle(new GetCurrentBillingSubscriptionQuery(), CancellationToken.None);

        subscription.Usage.Should().ContainSingle(item => item.Metric == "locations" && item.Current == 1);
        subscription.Usage.Should().ContainSingle(item => item.Metric == "users" && item.Current == 1);
        subscription.Usage.Should().ContainSingle(item => item.Metric == "products" && item.Current == 2);
        subscription.Usage.Should().ContainSingle(item => item.Metric == "registers" && item.Current == 1);
    }

    [Fact]
    public async Task Subscription_exposes_next_renewal_and_safe_active_method_summary()
    {
        await using var context = _db.CreateContext();
        var plan = new PlanDefinition
        {
            Name = "Standard",
            Tier = PlanTier.Standard,
            MonthlyPrice = 199m,
            AnnualPrice = 1990m
        };
        var method = new PaymentMethod
        {
            Kind = PaymentMethodKind.Card,
            RenewalMode = PaymentRenewalMode.Automatic,
            Provider = "paystack",
            Brand = "Visa",
            MaskedIdentifier = "**** 4242",
            ExpiryMonth = 12,
            ExpiryYear = 2028,
            EncryptedAuthorizationCode = "v1:opaque"
        };
        method.Activate(DateTime.UtcNow.AddDays(-1));
        var dueAt = DateTime.UtcNow.AddDays(20);
        context.PlanDefinitions.Add(plan);
        context.PaymentMethods.Add(method);
        context.Subscriptions.Add(new Subscription
        {
            PlanDefinitionId = plan.Id,
            BillingCycle = BillingCycle.Annual,
            Status = SubscriptionStatus.Active,
            CurrentPaymentMethodId = method.Id,
            CurrentPeriodEnd = dueAt
        });
        await context.SaveChangesAsync();

        var result = await new GetCurrentBillingSubscriptionQueryHandler(context)
            .Handle(new GetCurrentBillingSubscriptionQuery(), CancellationToken.None);

        result.NextRenewalAt.Should().Be(dueAt);
        result.NextRenewalAmount.Should().Be(1990m);
        result.MethodSummary!.Kind.Should().Be("card");
        result.MethodSummary.MaskedIdentifier.Should().Be("**** 4242");
        result.MethodSummary.Brand.Should().Be("Visa");
    }

    [Fact]
    public async Task Owner_can_update_billing_contact_and_tax_number()
    {
        await using var context = _db.CreateContext();
        var plan = new PlanDefinition { Name = "Standard", Tier = PlanTier.Standard };
        context.Tenants.Add(new Tenant { Id = _tenantId, Name = "Shop", BillingEmail = "old@example.com" });
        context.PlanDefinitions.Add(plan);
        context.Subscriptions.Add(new Subscription { PlanDefinitionId = plan.Id, Status = SubscriptionStatus.Active });
        await context.SaveChangesAsync();

        await new UpdateBillingContactCommandHandler(context).Handle(
            new UpdateBillingContactCommand(" billing@example.com ", " TAX-123 "), CancellationToken.None);

        var tenant = await context.Tenants.SingleAsync();
        tenant.BillingEmail.Should().Be("billing@example.com");
        tenant.BillingTaxNumber.Should().Be("TAX-123");
    }

    public void Dispose() => _db.Dispose();
}
