using FluentAssertions;
using InventoryX.Application.Behaviors;
using InventoryX.Application.Commands.Requests.Billing;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Infrastructure.Tests.Data;

public sealed class BillingAuditTests
{
    [Fact]
    public async Task Billing_contact_change_records_fields_and_actor_without_contact_credentials()
    {
        using var db = new TestDb(Guid.NewGuid(), "contact-owner");
        await using var context = db.CreateContext();
        var tenant = new Tenant { Id = db.TenantContext.TenantId!.Value, Name = "Shop", BillingEmail = "old-private@example.com" };
        context.Add(tenant);
        await context.SaveChangesAsync();
        tenant.BillingEmail = "new-private@example.com";
        await context.SaveChangesAsync();
        var audit = await context.AuditLogEntries.SingleAsync(a => a.Action == "billing.Tenant.modified");
        audit.Actor.Should().Be("contact-owner");
        audit.BeforeJson.Should().NotBeNull();
        audit.AfterJson.Should().Contain("BillingEmail").And.NotContain("new-private@example.com");
        audit.BeforeJson.Should().NotContain("old-private@example.com").And.NotBe(audit.AfterJson,
            "prior and new billing contacts must be distinguishable without storing their raw values");
    }

    [Fact]
    public async Task Financial_writes_record_safe_before_after_and_actor_atomically()
    {
        using var db = new TestDb(Guid.NewGuid(), "owner-actor");
        await using var context = db.CreateContext();
        var tenantId = db.TenantContext.TenantId!.Value;
        var plan = new PlanDefinition { Name = "Paid", MonthlyPrice = 30m };
        var subscription = new Subscription { TenantId = tenantId, PlanDefinitionId = plan.Id, Status = SubscriptionStatus.Trialing };
        var method = new PaymentMethod
        {
            TenantId = tenantId,
            Kind = PaymentMethodKind.Card,
            RenewalMode = PaymentRenewalMode.Automatic,
            EncryptedPhoneNumber = "v1:0241234567",
            EncryptedAuthorizationCode = "v1:AUTH_private"
        };
        context.AddRange(new Tenant { Id = tenantId, Name = "Shop" }, plan, subscription, method);
        await context.SaveChangesAsync();
        subscription.Status = SubscriptionStatus.Active;
        method.Activate(DateTime.UtcNow);
        await context.SaveChangesAsync();
        var audit = await context.AuditLogEntries.SingleAsync(a => a.EntityId == subscription.Id.ToString()
            && a.Action == "billing.Subscription.modified");
        audit.Actor.Should().Be("owner-actor");
        audit.BeforeJson.Should().Contain("Trialing");
        audit.AfterJson.Should().Contain("Active");
        var methodAudit = await context.AuditLogEntries.Where(a => a.EntityId == method.Id.ToString()).ToListAsync();
        methodAudit.Should().HaveCount(2);
        string.Join(" ", methodAudit.Select(a => a.BeforeJson + a.AfterJson)).Should()
            .NotContain("AUTH_private").And.NotContain("0241234567");
    }

    [Fact]
    public async Task Billing_command_audit_never_serializes_raw_phone_or_request_key()
    {
        using var db = new TestDb(Guid.NewGuid());
        await using var context = db.CreateContext();
        var behavior = new AuditBehavior<InitializePaymentMethodCommand, InitializePaymentMethodResult>(
            new AuditLogWriter(context, db.TenantContext, new HttpContextAccessor()));
        await behavior.Handle(new InitializePaymentMethodCommand { Msisdn = "0241234567", IdempotencyKey = "private-key" },
            _ => Task.FromResult(new InitializePaymentMethodResult(Guid.NewGuid(), Guid.NewGuid(), "ref", "pending", 1m, "GHS", null, null, 3)), default);
        var audit = await context.AuditLogEntries.ToListAsync();
        string.Join(" ", audit.Select(a => a.BeforeJson + a.AfterJson)).Should()
            .NotContain("0241234567").And.NotContain("private-key");
    }
}
