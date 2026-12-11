using System.Text.Json;
using FluentAssertions;
using InventoryX.Application.Queries.RequestHandlers.Billing;
using InventoryX.Application.Queries.Requests.Billing;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Tenancy;

namespace InventoryX.Application.Tests.Billing;

public sealed class UxPaymentDiscoveryTests
{
    [Fact]
    public async Task Returns_every_pending_intent_and_only_recent_terminal_intents_without_secrets()
    {
        using var db = new TestDb(Guid.NewGuid(), "owner");
        await using var context = db.CreateContext();
        var tenantId = db.TenantContext.TenantId!.Value;
        var plan = new PlanDefinition { Name = "Standard" };
        var subscription = new Subscription { TenantId = tenantId, PlanDefinitionId = plan.Id };
        var oldPending = new PaymentIntent
        {
            TenantId = tenantId,
            SubscriptionId = subscription.Id,
            Purpose = PaymentIntentPurpose.MethodVerification,
            CreatedAt = DateTime.UtcNow.AddDays(-45),
            TotalAmount = 1.25m,
            Currency = "GHS",
            IdempotencyKey = "old-pending",
        };
        var recentFailed = new PaymentIntent
        {
            TenantId = tenantId,
            SubscriptionId = subscription.Id,
            Purpose = PaymentIntentPurpose.Recovery,
            CreatedAt = DateTime.UtcNow.AddDays(-2),
            TotalAmount = 50m,
            Currency = "GHS",
            IdempotencyKey = "recent-failed",
        };
        recentFailed.MarkFailed();
        var awaitingIntent = new PaymentIntent
        {
            TenantId = tenantId,
            SubscriptionId = subscription.Id,
            Purpose = PaymentIntentPurpose.Initial,
            CreatedAt = DateTime.UtcNow.AddDays(-40),
            IdempotencyKey = "awaiting",
        };
        var awaitingAttempt = new PaymentAttempt
        {
            TenantId = tenantId,
            PaymentIntentId = awaitingIntent.Id,
            Reference = "safe-test-reference",
            Status = PaymentAttemptStatus.AwaitingApproval,
            InitiatedAt = DateTime.UtcNow.AddDays(-40),
            AuthorizationUrl = "https://secret.example/checkout",
        };
        var unknownIntent = new PaymentIntent
        {
            TenantId = tenantId,
            SubscriptionId = subscription.Id,
            Purpose = PaymentIntentPurpose.Recovery,
            CreatedAt = DateTime.UtcNow.AddDays(-35),
            IdempotencyKey = "unknown",
        };
        var unknownAttempt = new PaymentAttempt
        {
            TenantId = tenantId,
            PaymentIntentId = unknownIntent.Id,
            Reference = "safe-test-reference-2",
            Status = PaymentAttemptStatus.Unknown,
            InitiatedAt = DateTime.UtcNow.AddDays(-35),
            AuthorizationUrl = "https://secret.example/checkout2",
        };
        var ancientSuccess = new PaymentIntent
        {
            TenantId = tenantId,
            SubscriptionId = subscription.Id,
            Purpose = PaymentIntentPurpose.Initial,
            CreatedAt = DateTime.UtcNow.AddDays(-31),
            TotalAmount = 100m,
            Currency = "GHS",
            IdempotencyKey = "old-success",
        };
        ancientSuccess.MarkSucceeded(DateTime.UtcNow.AddDays(-31));
        context.AddRange(new Tenant { Id = tenantId, Name = "Shop" }, plan, subscription,
            oldPending, recentFailed, ancientSuccess, awaitingIntent, awaitingAttempt,
            unknownIntent, unknownAttempt);
        await context.SaveChangesAsync();

        var result = await new GetBillingPaymentIntentsQueryHandler(context)
            .Handle(new GetBillingPaymentIntentsQuery(), CancellationToken.None);

        result.Should().HaveCount(4);
        result.Select(row => row.IntentId).Should().Contain(oldPending.Id).And.Contain(recentFailed.Id)
            .And.Contain(awaitingIntent.Id).And.Contain(unknownIntent.Id);
        result.Single(row => row.IntentId == oldPending.Id).Status.Should().Be("pending");
        result.Single(row => row.IntentId == recentFailed.Id).Status.Should().Be("failed");
        result.Single(row => row.IntentId == awaitingIntent.Id).Status.Should().Be("awaiting_approval");
        result.Single(row => row.IntentId == unknownIntent.Id).Status.Should().Be("unknown");
        var payload = JsonSerializer.Serialize(result);
        payload.Should().NotContain("AuthorizationUrl").And.NotContain("safe-test-reference")
            .And.NotContain("secret.example");
    }

}
