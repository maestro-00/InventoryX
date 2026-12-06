using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using InventoryX.Application.Options;
using InventoryX.Presentation.Tests.Scenarios;
using Microsoft.IdentityModel.Tokens;

namespace InventoryX.Presentation.Tests.Billing;

[Collection("UX billing preview SQLite")]
public sealed class UxPaymentDiscoveryContractTests
{
    [Fact]
    public async Task Discovery_route_is_documented_and_owner_only()
    {
        await using var factory = new TestAppFactory();
        await factory.InitializeDatabaseAsync();
        using var client = factory.CreateClient();

        using var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v2/swagger.json"));
        document.RootElement.GetProperty("paths")
            .GetProperty("/api/v2/billing/payment-intents").GetProperty("get")
            .GetProperty("responses").TryGetProperty("200", out _).Should().BeTrue();

        (await client.GetAsync("/api/v2/billing/payment-intents")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Authorization = Token(Guid.NewGuid(), "Staff");
        (await client.GetAsync("/api/v2/billing/payment-intents")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        client.DefaultRequestHeaders.Authorization = Token(Guid.NewGuid(), "Owner");
        var owner = await client.GetAsync("/api/v2/billing/payment-intents");
        owner.StatusCode.Should().Be(HttpStatusCode.OK);
        (await owner.Content.ReadAsStringAsync()).Should().Be("[]");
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
