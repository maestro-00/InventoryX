using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using InventoryX.Application.Options;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.Data;
using InventoryX.Presentation.Tests.Scenarios;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace InventoryX.Presentation.Tests.Billing;

[CollectionDefinition("UX billing preview SQLite", DisableParallelization = true)]
public sealed class UxBillingPreviewCollection { }

[Collection("UX billing preview SQLite")]
public sealed class UxPlanChangeContractTests
{
    [Fact]
    public async Task V2_openapi_publishes_the_owner_plan_change_preview_projection()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        using var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v2/swagger.json"));

        document.RootElement.GetProperty("paths")
            .GetProperty("/api/v2/billing/plan-change-previews")
            .GetProperty("post").GetProperty("responses").TryGetProperty("200", out _)
            .Should().BeTrue();
    }

    [Fact]
    public async Task Preview_route_rejects_anonymous_and_non_owner_callers()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        var anonymous = await client.PostAsJsonAsync("/api/v2/billing/plan-change-previews", new { targetPlanId = Guid.NewGuid(), targetCycle = "Monthly" });
        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        client.DefaultRequestHeaders.Authorization = Token(Guid.NewGuid(), "Staff");
        var staff = await client.PostAsJsonAsync("/api/v2/billing/plan-change-previews", new { targetPlanId = Guid.NewGuid(), targetCycle = "Monthly" });
        staff.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Owner_preview_requires_a_bounded_idempotency_key()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = Token(Guid.NewGuid(), "Owner");
        var response = await client.PostAsJsonAsync("/api/v2/billing/plan-change-previews", new
        {
            targetPlanId = Guid.NewGuid(),
            billingCycle = "Monthly",
        });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task No_change_preview_is_tenant_scoped_and_idempotently_replayed_without_a_quote()
    {
        await using var factory = new TestAppFactory();
        await factory.InitializeDatabaseAsync();
        var tenantId = Guid.NewGuid();
        Guid planId;
        using (var scope = factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            planId = await context.PlanDefinitions.Where(plan => plan.IsActive).Select(plan => plan.Id).FirstAsync();
            context.Tenants.Add(new Tenant { Id = tenantId, Name = "Preview scope" });
            context.Subscriptions.Add(new Subscription
            {
                TenantId = tenantId,
                PlanDefinitionId = planId,
                Status = SubscriptionStatus.Active,
                CurrentPeriodStart = DateTime.UtcNow.AddDays(-10),
                CurrentPeriodEnd = DateTime.UtcNow.AddDays(20),
            });
            await context.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = Token(tenantId, "Owner");
        client.DefaultRequestHeaders.Add("Idempotency-Key", "preview-no-change-1");
        var request = new { targetPlanId = planId, billingCycle = 0 };
        var first = await client.PostAsJsonAsync("/api/v2/billing/plan-change-previews", request);
        var replay = await client.PostAsJsonAsync("/api/v2/billing/plan-change-previews", request);
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        replay.StatusCode.Should().Be(HttpStatusCode.OK);
        var firstBody = await first.Content.ReadAsStringAsync();
        using var result = JsonDocument.Parse(firstBody);
        result.RootElement.GetProperty("selectionStatus").GetString().Should().Be("no_change");
        result.RootElement.GetProperty("quoteId").ValueKind.Should().Be(JsonValueKind.Null);
        (await replay.Content.ReadAsStringAsync()).Should().Be(firstBody);

        using var scopeAfter = factory.Services.CreateScope();
        var after = scopeAfter.ServiceProvider.GetRequiredService<AppDbContext>();
        (await after.BillingQuotes.CountAsync()).Should().Be(0);
    }

    private static AuthenticationHeaderValue Token(Guid tenantId, string role)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtOptions.DevelopmentSigningKey));
        var token = new JwtSecurityToken(
            issuer: "InventoryX", audience: "InventoryX.Api",
            claims: [new Claim("tenant_id", tenantId.ToString()), new Claim(ClaimTypes.Role, role),
                new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())],
            expires: DateTime.UtcNow.AddMinutes(30),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
    }
}
