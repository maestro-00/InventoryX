using System.Net;
using System.Text.Json;
using FluentAssertions;
using InventoryX.Presentation.Tests.Scenarios;

namespace InventoryX.Presentation.Tests;

public sealed class UxAccessContextContractTests
{
    [Fact]
    public async Task Access_context_is_authenticated_and_published_in_the_v1_contract()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();

        var unauthenticated = await client.GetAsync("/api/v1/tenant/access-context");
        unauthenticated.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
        document.RootElement.GetProperty("paths")
            .TryGetProperty("/api/v1/tenant/access-context", out _).Should().BeTrue();
    }
}
