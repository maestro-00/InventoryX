using FluentAssertions;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Services.IServices;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Inventory;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.Services;

namespace InventoryX.Application.Tests.Billing;

/// <summary>T074 - plan limits, feature gates, and read-only write policy.</summary>
public sealed class PlanEnforcementTests : IDisposable
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly TestDb _db;

    public PlanEnforcementTests() => _db = new TestDb(_tenantId, "owner-1");

    [Fact]
    public async Task Free_plan_rejects_301st_sale_with_upgrade_hint()
    {
        await using var context = _db.CreateContext();
        var plan = new PlanDefinition { Name = "Free", Tier = PlanTier.Free, MonthlySaleCap = 300 };
        context.PlanDefinitions.Add(plan);
        context.Subscriptions.Add(new Subscription
        {
            PlanDefinitionId = plan.Id,
            Status = SubscriptionStatus.Active,
            CurrentPeriodStart = DateTime.UtcNow.AddDays(-1),
            CurrentPeriodEnd = DateTime.UtcNow.AddMonths(1),
        });
        context.UsageCounters.Add(new UsageCounter
        {
            Metric = UsageMetric.SalesThisMonth,
            PeriodKey = DateTime.UtcNow.ToString("yyyy-MM"),
            Count = 300,
        });
        await context.SaveChangesAsync();

        var act = () => new PlanEnforcer(context, _db.TenantContext)
            .EnsureWithinLimitAsync(UsageMetric.SalesThisMonth);
        var exception = await act.Should().ThrowAsync<PlanLimitException>();
        exception.Which.UpgradeHint.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Free_plan_rejects_second_location_without_a_usage_counter()
    {
        await using var context = _db.CreateContext();
        var plan = new PlanDefinition { Name = "Free", Tier = PlanTier.Free, MaxLocations = 1 };
        context.PlanDefinitions.Add(plan);
        context.Subscriptions.Add(new Subscription
        {
            PlanDefinitionId = plan.Id,
            Status = SubscriptionStatus.Active,
            CurrentPeriodStart = DateTime.UtcNow,
            CurrentPeriodEnd = DateTime.UtcNow.AddMonths(1),
        });
        context.Locations.Add(new Location { Name = "Main Shop" });
        await context.SaveChangesAsync();

        var act = () => new PlanEnforcer(context, _db.TenantContext)
            .EnsureWithinLimitAsync(UsageMetric.Locations);

        await act.Should().ThrowAsync<PlanLimitException>();
    }

    [Fact]
    public async Task Disabled_plan_module_is_rejected()
    {
        await using var context = _db.CreateContext();
        var plan = new PlanDefinition { Name = "Free", Tier = PlanTier.Free, PurchaseOrders = false };
        context.PlanDefinitions.Add(plan);
        context.Subscriptions.Add(new Subscription
        {
            PlanDefinitionId = plan.Id,
            Status = SubscriptionStatus.Active,
            CurrentPeriodStart = DateTime.UtcNow,
            CurrentPeriodEnd = DateTime.UtcNow.AddMonths(1),
        });
        await context.SaveChangesAsync();

        var act = () => new PlanEnforcer(context, _db.TenantContext).EnsureFeatureAsync(PlanFeature.PurchaseOrders);
        await act.Should().ThrowAsync<PlanLimitException>();
    }

    [Fact]
    public void Read_only_policy_defines_explicit_export_and_billing_write_exemptions()
    {
        Type.GetType("InventoryX.Application.Behaviors.IReadOnlyWriteExemptCommand, InventoryX.Application")
            .Should().NotBeNull("export and billing commands must remain usable in ReadOnly state");
    }

    [Theory]
    [InlineData(SubscriptionStatus.Cancelled)]
    [InlineData(SubscriptionStatus.PurgePending)]
    public async Task Retained_cancelled_accounts_reject_paid_mutations(SubscriptionStatus status)
    {
        await using var context = _db.CreateContext();
        var plan = new PlanDefinition { Name = "Standard", Tier = PlanTier.Standard };
        context.AddRange(plan, new Subscription { PlanDefinitionId = plan.Id, Status = status });
        await context.SaveChangesAsync();
        await FluentActions.Invoking(() => new PlanEnforcer(context, _db.TenantContext).EnsureWritableAsync())
            .Should().ThrowAsync<PlanLimitException>();
    }

    [Fact]
    public async Task Cancelled_plan_blocks_write_pipeline_and_permits_export_exemption()
    {
        await using var context = _db.CreateContext();
        var plan = new PlanDefinition { Name = "Standard", Tier = PlanTier.Standard };
        context.AddRange(plan, new Subscription { PlanDefinitionId = plan.Id, Status = SubscriptionStatus.Cancelled });
        await context.SaveChangesAsync();
        var enforcer = new PlanEnforcer(context, _db.TenantContext);
        var write = new InventoryX.Application.Behaviors.PlanEnforcementBehavior<PaidMutation, bool>(enforcer);
        var called = false;
        await FluentActions.Invoking(() => write.Handle(new PaidMutation(), _ => { called = true; return Task.FromResult(true); }, CancellationToken.None))
            .Should().ThrowAsync<PlanLimitException>();
        called.Should().BeFalse();
        var export = new InventoryX.Application.Behaviors.PlanEnforcementBehavior<RetainedExport, bool>(enforcer);
        (await export.Handle(new RetainedExport(), _ => Task.FromResult(true), CancellationToken.None)).Should().BeTrue();
    }
    private sealed record PaidMutation : InventoryX.Application.Behaviors.ITenantWriteCommand;
    private sealed record RetainedExport : InventoryX.Application.Behaviors.IReadOnlyWriteExemptCommand;

    [Fact]
    public async Task Active_cancellation_blocks_writes_at_paid_through_without_a_worker()
    {
        await using var context = _db.CreateContext();
        var plan = new PlanDefinition { Name = "Standard", Tier = PlanTier.Standard };
        var deadline = DateTime.UtcNow.AddSeconds(-1);
        context.AddRange(plan, new Subscription
        {
            PlanDefinitionId = plan.Id,
            Status = SubscriptionStatus.Active,
            CurrentPeriodEnd = deadline,
            CancelledAt = deadline
        });
        await context.SaveChangesAsync();
        await FluentActions.Invoking(() => new PlanEnforcer(context, _db.TenantContext).EnsureWritableAsync())
            .Should().ThrowAsync<PlanLimitException>();
    }

    public void Dispose() => _db.Dispose();
}
