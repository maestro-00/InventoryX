using FluentAssertions;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models;
using InventoryX.Domain.Models.Catalog;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.BackgroundJobs;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Infrastructure.Tests.BackgroundJobs;

public sealed class TenantPurgeProcessorTests
{
    [Fact]
    public async Task A_deletion_failure_rolls_back_all_tenant_data_and_keeps_the_request_retryable()
    {
        var now = DateTime.UtcNow;
        using var db = new TestDb(Guid.NewGuid());
        await using var seed = db.CreateContext();
        var tenantId = db.TenantContext.TenantId!.Value;
        var plan = new PlanDefinition { Name = "Paid" };
        var subscription = new Subscription
        {
            TenantId = tenantId,
            PlanDefinitionId = plan.Id,
            Status = SubscriptionStatus.PurgePending,
            CancelledAt = now.AddDays(-100),
            PurgeAt = now.AddDays(-1),
            RetentionWarningAcceptedAt = now.AddDays(-8)
        };
        seed.AddRange(new Tenant { Id = tenantId, Name = "Shop" }, plan, subscription,
            new Product { TenantId = tenantId, Name = "Keep on failure" },
            new OutboxMessage { TenantId = tenantId, Type = "tenant.purge.requested", IdempotencyKey = "retry-purge", AvailableAt = now });
        await seed.SaveChangesAsync();
        await using var failing = new InventoryX.Infrastructure.Data.AppDbContext(new DbContextOptionsBuilder<InventoryX.Infrastructure.Data.AppDbContext>()
            .UseSqlite(seed.Database.GetDbConnection()).AddInterceptors(new FailDuringDeletion(),
                new InventoryX.Infrastructure.Data.TenantSaveChangesInterceptor(db.TenantContext)).Options, db.TenantContext);
        await FluentActions.Invoking(() => new TenantPurgeProcessor(failing, db.TenantContext).ProcessBatchAsync(now))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("Simulated deletion failure.");
        seed.ChangeTracker.Clear();
        (await seed.Tenants.CountAsync()).Should().Be(1);
        (await seed.Products.CountAsync()).Should().Be(1);
        (await seed.Subscriptions.CountAsync()).Should().Be(1);
        (await seed.OutboxMessages.SingleAsync()).ProcessedAt.Should().BeNull();
    }

    private sealed class FailDuringDeletion : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private int deletes;
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("DELETE", StringComparison.Ordinal) && ++deletes == 3)
                throw new InvalidOperationException("Simulated deletion failure.");
            return ValueTask.FromResult(result);
        }
    }

    [Theory]
    [InlineData("eligible", true)]
    [InlineData("early", false)]
    [InlineData("notice-missing", false)]
    [InlineData("notice-late", false)]
    [InlineData("reactivated", false)]
    [InlineData("pending-reactivation", false)]
    public async Task Purge_consumer_rechecks_eligibility_and_deletes_only_the_eligible_business(string scenario, bool purged)
    {
        var now = DateTime.UtcNow;
        var tenantId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        using var db = new TestDb(tenantId);
        await using var context = db.CreateContext();
        var plan = new PlanDefinition { Name = "Shared paid plan" };
        var subscription = new Subscription
        {
            TenantId = tenantId,
            PlanDefinitionId = plan.Id,
            Status = SubscriptionStatus.PurgePending,
            CancelledAt = now.AddDays(-100),
            PurgeAt = now.AddDays(-1),
            RetentionWarningAcceptedAt = now.AddDays(-8)
        };
        if (scenario == "early") subscription.CancelledAt = now.AddDays(-20);
        if (scenario == "notice-missing") subscription.RetentionWarningAcceptedAt = null;
        if (scenario == "notice-late") subscription.RetentionWarningAcceptedAt = now.AddDays(-3);
        if (scenario == "reactivated") { subscription.Status = SubscriptionStatus.Active; subscription.CancelledAt = null; subscription.PurgeAt = null; }
        var owner = new User { Id = "purge-owner", TenantId = tenantId, IsOwner = true, Email = "owner@example.com" };
        var parent = new Category { TenantId = tenantId, Name = "Parent" };
        var child = new Category { TenantId = tenantId, Name = "Child", ParentId = parent.Id };
        var product = new Product { TenantId = tenantId, Name = "Retained product", CategoryId = child.Id };
        var method = new PaymentMethod
        {
            TenantId = tenantId,
            Kind = PaymentMethodKind.Card,
            EncryptedAuthorizationCode = "v1:AUTH_retained"
        };
        method.Activate(now.AddDays(-110));
        subscription.CurrentPaymentMethodId = method.Id;
        var period = new BillingPeriod
        {
            TenantId = tenantId,
            SubscriptionId = subscription.Id,
            PlanDefinitionId = plan.Id,
            StartAt = now.AddDays(-130),
            EndAt = now.AddDays(-100),
            TotalAmount = 30m
        };
        var intent = new PaymentIntent
        {
            TenantId = tenantId,
            SubscriptionId = subscription.Id,
            BillingPeriodId = period.Id,
            Purpose = PaymentIntentPurpose.Initial,
            TotalAmount = 30m,
            IdempotencyKey = "old-or-pending"
        };
        if (scenario != "pending-reactivation") intent.MarkFailed();
        var attempt = new PaymentAttempt
        {
            TenantId = tenantId,
            PaymentIntentId = intent.Id,
            PaymentMethodId = method.Id,
            Reference = "retained-ref",
            Amount = 30m
        };
        if (scenario != "pending-reactivation") attempt.MarkFailed(now.AddDays(-100), "provider_failed");
        context.AddRange(new Tenant { Id = tenantId, Name = "Retained shop" }, plan, subscription, owner,
            parent, child, product, method, period, intent, attempt,
            new IdentityUserClaim<string> { UserId = owner.Id, ClaimType = "test", ClaimValue = "private" },
            new PaystackEventInbox { TenantId = tenantId, ProviderEventId = "retained-event", Reference = attempt.Reference, PayloadHash = "digest", Payload = "{}" },
            new OutboxMessage { TenantId = tenantId, Type = "tenant.purge.requested", IdempotencyKey = "purge-request", AvailableAt = now });
        await context.SaveChangesAsync();
        db.TenantContext.TenantId = otherId;
        context.AddRange(new Tenant { Id = otherId, Name = "Other shop" },
            new Subscription { TenantId = otherId, PlanDefinitionId = plan.Id, Status = SubscriptionStatus.Active },
            new Product { TenantId = otherId, Name = "Other product" },
            new User { Id = "other-owner", TenantId = otherId, IsOwner = true });
        await context.SaveChangesAsync();
        db.TenantContext.TenantId = null;
        var processor = new TenantPurgeProcessor(context, db.TenantContext);
        (await processor.ProcessBatchAsync(now)).Should().Be(purged ? 1 : 0);
        context.ChangeTracker.Clear();
        (await context.Tenants.AnyAsync(t => t.Id == tenantId)).Should().Be(!purged);
        (await context.Products.IgnoreQueryFilters().AnyAsync(p => p.TenantId == tenantId)).Should().Be(!purged);
        (await context.Users.AnyAsync(u => u.Id == owner.Id)).Should().Be(!purged);
        (await context.UserClaims.AnyAsync(c => c.UserId == owner.Id)).Should().Be(!purged);
        (await context.PaystackEventInbox.IgnoreQueryFilters().AnyAsync(i => i.TenantId == tenantId)).Should().Be(!purged);
        (await context.Tenants.AnyAsync(t => t.Id == otherId)).Should().BeTrue();
        (await context.Products.IgnoreQueryFilters().CountAsync(p => p.TenantId == otherId)).Should().Be(1);
        (await context.PlanDefinitions.AnyAsync(p => p.Id == plan.Id)).Should().BeTrue();
        if (!purged)
        {
            var deferred = await context.OutboxMessages.IgnoreQueryFilters().SingleAsync(m => m.IdempotencyKey == "purge-request");
            (deferred.ProcessedAt is not null || deferred.AvailableAt > now).Should().BeTrue("the request was inspected and either cancelled or deferred");
        }
        (await processor.ProcessBatchAsync(now)).Should().Be(0);
    }
}
