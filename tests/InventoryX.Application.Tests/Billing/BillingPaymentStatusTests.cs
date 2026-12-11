using FluentAssertions;
using InventoryX.Application.Queries.RequestHandlers.Billing;
using InventoryX.Application.Queries.Requests.Billing;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Tenancy;

namespace InventoryX.Application.Tests.Billing;

public sealed class BillingPaymentStatusTests
{
    [Fact]
    public async Task Status_can_resume_pending_checkout_and_removes_checkout_after_terminal_failure()
    {
        using var db = new TestDb(Guid.NewGuid());
        await using var context = db.CreateContext();
        var tenantId = db.TenantContext.TenantId!.Value;
        var plan = new PlanDefinition { Name = "Paid" };
        var subscription = new Subscription { TenantId = tenantId, PlanDefinitionId = plan.Id };
        var intent = new PaymentIntent
        {
            TenantId = tenantId,
            SubscriptionId = subscription.Id,
            Purpose = PaymentIntentPurpose.MethodVerification,
            IdempotencyKey = "resume-checkout"
        };
        var attempt = new PaymentAttempt
        {
            TenantId = tenantId,
            PaymentIntentId = intent.Id,
            Reference = "resume-checkout",
            AuthorizationUrl = "https://checkout.paystack.com/resumed",
            ApprovalMessage = "Check your payment.",
            InitiatedAt = DateTime.UtcNow
        };
        context.AddRange(new Tenant { Id = tenantId, Name = "Shop" }, plan, subscription, intent, attempt);
        await context.SaveChangesAsync();
        var handler = new GetPaymentIntentStatusQueryHandler(context);
        var pending = await handler.Handle(new GetPaymentIntentStatusQuery(intent.Id), default);
        pending.AuthorizationUrl.Should().Be(attempt.AuthorizationUrl);
        pending.ApprovalMessage.Should().Be(attempt.ApprovalMessage);
        attempt.MarkFailed(DateTime.UtcNow, "provider_failed"); intent.MarkFailed();
        await context.SaveChangesAsync();
        var failed = await handler.Handle(new GetPaymentIntentStatusQuery(intent.Id), default);
        failed.Status.Should().Be("failed");
        failed.AuthorizationUrl.Should().BeNull();
        failed.ApprovalMessage.Should().BeNull();
        failed.PollAfterSeconds.Should().Be(0);
    }
}
