using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using InventoryX.Domain.Models.Auditing;
using InventoryX.Infrastructure.Data;
using InventoryX.Presentation.Tests.Scenarios;
using Microsoft.Extensions.DependencyInjection;

namespace InventoryX.Presentation.Tests;

[Collection("UX administration contract SQLite")]
public sealed class UxAdministrationContractTests
{
    [Fact]
    public async Task Administration_contract_exposes_staff_roles_audit_and_receipt_settings()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        using var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
        var paths = document.RootElement.GetProperty("paths");

        paths.TryGetProperty("/api/v1/users", out _).Should().BeTrue();
        paths.TryGetProperty("/api/v1/users/invitations", out _).Should().BeTrue();
        paths.TryGetProperty("/api/v1/users/{id}", out _).Should().BeTrue();
        paths.TryGetProperty("/api/v1/roles", out _).Should().BeTrue();
        paths.TryGetProperty("/api/v1/audit-log", out _).Should().BeTrue();
        paths.TryGetProperty("/api/v1/tenant/receipt-template", out _).Should().BeTrue();
    }

    [Fact]
    public async Task Administration_and_receipt_setting_reads_require_authentication()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();

        foreach (var path in new[]
        {
            "/api/v1/users",
            "/api/v1/roles",
            "/api/v1/audit-log",
            "/api/v1/tenant/receipt-template",
        })
        {
            using var response = await client.GetAsync(path);
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, path);
        }

        using var invite = await client.PostAsJsonAsync("/api/v1/users/invitations", new
        {
            email = "staff@shop.gh",
            roleId = (Guid?)null,
            locationScope = (string?)null,
        });
        invite.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Audit_projection_does_not_return_before_after_payloads_or_secret_values()
    {
        await using var factory = new TestAppFactory();
        await factory.InitializeDatabaseAsync();
        using var client = factory.CreateClient();
        using var registration = await client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            email = "owner@audit-test.gh",
            password = "Password1!",
            businessName = "Audit Test Shop",
            country = "GH",
            currency = "GHS",
            businessType = "Retail",
        });
        registration.StatusCode.Should().Be(HttpStatusCode.Created, await registration.Content.ReadAsStringAsync());
        using var registrationJson = JsonDocument.Parse(await registration.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", registrationJson.RootElement.GetProperty("accessToken").GetString());
        var tenantId = registrationJson.RootElement.GetProperty("tenantId").GetGuid();

        using (var scope = factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var ownerId = context.Users.Where(user => user.TenantId == tenantId).Select(user => user.Id).Single();
            context.Users.Add(new InventoryX.Domain.Models.User { Id = "staff-record", TenantId = tenantId, Email = "cashier@audit-test.gh", UserName = "cashier@audit-test.gh" });
            context.AuditLogEntries.Add(new AuditLogEntry
            {
                TenantId = tenantId,
                Actor = "owner@audit-test.gh",
                Action = "security.factor.enroll",
                EntityType = "User",
                EntityId = ownerId,
                BeforeJson = "{\"sharedKey\":\"DO_NOT_PROJECT_SHARED_KEY\"}",
                AfterJson = "{\"password\":\"DO_NOT_PROJECT_PASSWORD\"}",
                OccurredAt = DateTime.UtcNow,
            });
            context.AuditLogEntries.Add(new AuditLogEntry
            {
                TenantId = tenantId,
                Actor = "owner@audit-test.gh",
                Action = "staff.access.update",
                EntityType = "User",
                EntityId = "staff-record",
                BeforeJson = "{\"roleId\":\"old-role\",\"status\":\"Invited\",\"password\":\"DO_NOT_SHOW_OLD\"}",
                AfterJson = "{\"roleId\":\"new-role\",\"status\":\"Active\",\"sharedKey\":\"DO_NOT_SHOW_NEW\"}",
                OccurredAt = DateTime.UtcNow.AddSeconds(-1),
            });
            await context.SaveChangesAsync();
        }

        using var response = await client.GetAsync("/api/v1/audit-log");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var payload = await response.Content.ReadAsStringAsync();
        payload.Should().Contain("security.factor.enroll");
        payload.Should().NotContain("DO_NOT_PROJECT_SHARED_KEY");
        payload.Should().NotContain("DO_NOT_PROJECT_PASSWORD");
        payload.Should().NotContain("beforeJson", "raw audit payloads can contain credentials and secrets");
        payload.Should().NotContain("afterJson", "raw audit payloads can contain credentials and secrets");
        payload.Should().Contain("\"changes\":[\"Role\",\"Status\"]");
        payload.Should().Contain("staff-record");
        payload.Should().Contain("\"targetPath\":\"/staff\"");
        payload.Should().NotContain("DO_NOT_SHOW_OLD").And.NotContain("DO_NOT_SHOW_NEW");
    }
}
