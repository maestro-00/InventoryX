using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using InventoryX.Application.Options;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.Data;
using InventoryX.Infrastructure.Services;
using InventoryX.Presentation.Tests.Scenarios;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;

namespace InventoryX.Presentation.Tests.Billing;

public sealed class BillingUpgradeSettlementTests
{
    [Theory]
    [InlineData("failed", "failed")]
    [InlineData("pending", "awaiting_approval")]
    [InlineData("success", "pending")]
    public async Task Upgrade_endpoint_preserves_paid_period_until_verified_and_replays_without_charging(string providerStatus, string expected)
    {
        var gateway = new Gateway(providerStatus);
        await using var original = new TestAppFactory();
        await using var factory = original.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.Configure<BillingRolloutOptions>(options => options.EnableCollection = true);
            services.RemoveAll<IPaymentGateway>();
            services.AddSingleton<IPaymentGateway>(gateway);
            services.RemoveAll<IBillingSecretProtector>();
            services.AddSingleton<IBillingSecretProtector>(new Protector());
        }));
        var tenantId = Guid.NewGuid();
        var paidThrough = DateTime.UtcNow.AddDays(20);
        Guid targetId;
        Guid subscriptionId;
        using (var scope = factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await context.Database.EnsureCreatedAsync();
            var current = new PlanDefinition { Name = "Standard", Tier = PlanTier.Standard, MonthlyPrice = 30m };
            var target = new PlanDefinition { Name = "Professional", Tier = PlanTier.Professional, MonthlyPrice = 60m };
            var method = new PaymentMethod
            {
                TenantId = tenantId,
                Kind = PaymentMethodKind.Card,
                EncryptedAuthorizationCode = "v1:protected",
                Provider = "paystack"
            };
            method.Activate(DateTime.UtcNow);
            var subscription = new Subscription
            {
                TenantId = tenantId,
                PlanDefinitionId = current.Id,
                Status = SubscriptionStatus.Active,
                CurrentPeriodStart = paidThrough.AddMonths(-1),
                CurrentPeriodEnd = paidThrough,
                CurrentPaymentMethodId = method.Id
            };
            context.AddRange(current, target, method, subscription, new Tenant { Id = tenantId, Name = "Upgrade shop", BillingEmail = "owner@example.com" });
            await context.SaveChangesAsync();
            targetId = target.Id;
            subscriptionId = subscription.Id;
        }
        using var client = factory.CreateClient();
        var token = new JwtSecurityToken("InventoryX", "InventoryX.Api", [new Claim("tenant_id", tenantId.ToString()),
            new Claim(ClaimTypes.Role, "Owner"), new Claim(ClaimTypes.NameIdentifier, "owner")],
            expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtOptions.DevelopmentSigningKey)), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        client.DefaultRequestHeaders.Add("Idempotency-Key", "upgrade-quote");
        var quoteResponse = await client.PostAsJsonAsync("/api/v2/billing/quotes", new { targetPlanId = targetId, billingCycle = 0, purpose = 2 });
        quoteResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var quote = JsonDocument.Parse(await quoteResponse.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Remove("Idempotency-Key");
        client.DefaultRequestHeaders.Add("Idempotency-Key", "upgrade-payment");
        var input = new { quoteId = quote.RootElement.GetProperty("quoteId").GetGuid() };
        var first = await client.PostAsJsonAsync("/api/v2/billing/subscription/upgrade", input);
        first.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var replay = await client.PostAsJsonAsync("/api/v2/billing/subscription/upgrade", input);
        replay.StatusCode.Should().Be(HttpStatusCode.Accepted);
        using var body = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("status").GetString().Should().Be(expected);
        gateway.Calls.Should().Be(1);
        using var finalScope = factory.Services.CreateScope();
        var db = finalScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var saved = await db.Subscriptions.IgnoreQueryFilters().SingleAsync(s => s.Id == subscriptionId);
        saved.PlanDefinitionId.Should().NotBe(targetId);
        saved.CurrentPeriodEnd.Should().Be(paidThrough);
        (await db.BillingInvoices.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        if (providerStatus == "success")
        {
            var tenant = finalScope.ServiceProvider.GetRequiredService<ITenantContext>();
            tenant.TenantId = tenantId;
            var attempt = await db.PaymentAttempts.SingleAsync();
            await new BillingSettlementService(db, tenant).SettleAsync(attempt.Reference, attempt.Amount, "GHS", DateTime.UtcNow);
            saved.PlanDefinitionId.Should().Be(targetId);
            saved.CurrentPeriodEnd.Should().Be(paidThrough);
            (await db.BillingInvoices.CountAsync()).Should().Be(1);
        }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reactivation_endpoint_reverses_only_before_paid_through(bool ended)
    {
        await using var factory = new TestAppFactory();
        await factory.InitializeDatabaseAsync();
        var tenantId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var plan = await db.PlanDefinitions.FirstAsync();
            var end = DateTime.UtcNow.AddDays(ended ? -1 : 1);
            var subscription = new Subscription
            {
                TenantId = tenantId,
                PlanDefinitionId = plan.Id,
                Status = ended ? SubscriptionStatus.Cancelled : SubscriptionStatus.Active,
                CurrentPeriodStart = end.AddMonths(-1),
                CurrentPeriodEnd = end,
                CancelledAt = end,
                PurgeAt = end.AddDays(90)
            };
            db.AddRange(new Tenant { Id = tenantId, Name = "Retained shop" }, subscription,
                new ScheduledSubscriptionChange
                {
                    TenantId = tenantId,
                    SubscriptionId = subscription.Id,
                    Kind = ScheduledChangeKind.Cancel,
                    EffectiveAt = end
                });
            await db.SaveChangesAsync();
        }
        using var client = factory.CreateClient();
        var token = new JwtSecurityToken("InventoryX", "InventoryX.Api", [new Claim("tenant_id", tenantId.ToString()),
            new Claim(ClaimTypes.Role, "Owner"), new Claim(ClaimTypes.NameIdentifier, "owner")],
            expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtOptions.DevelopmentSigningKey)), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        client.DefaultRequestHeaders.Add("Idempotency-Key", "reverse-cancel");
        var result = await client.PostAsync("/api/v2/billing/subscription/reactivate", null);
        result.StatusCode.Should().Be(ended ? HttpStatusCode.Conflict : HttpStatusCode.OK);
        using var finalScope = factory.Services.CreateScope();
        var saved = await finalScope.ServiceProvider.GetRequiredService<AppDbContext>().Subscriptions.IgnoreQueryFilters()
            .SingleAsync(s => s.TenantId == tenantId);
        if (ended) { saved.Status.Should().Be(SubscriptionStatus.Cancelled); saved.PurgeAt.Should().NotBeNull(); }
        else { saved.Status.Should().Be(SubscriptionStatus.Active); saved.CancelledAt.Should().BeNull(); }
    }

    private sealed class Protector : IBillingSecretProtector
    {
        public string Protect(Guid tenantId, string secret) => "protected";
        public string Unprotect(Guid tenantId, string ciphertext) => "AUTH_verified";
    }
    private sealed class Gateway(string status) : IPaymentGateway
    {
        public int Calls { get; private set; }
        public Task<PaymentChargeResult> ChargeAsync(PaymentChargeRequest request, CancellationToken cancellationToken = default)
        { Calls++; return Task.FromResult(new PaymentChargeResult(request.Reference!, status)); }
        public Task<PaymentInitializationResult> InitializeAuthorizationAsync(PaymentInitializationRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<PaymentVerificationResult> VerifyAsync(string reference, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
