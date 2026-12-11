using System.Net;
using System.Text.Json;
using FluentAssertions;
using InventoryX.Presentation.Tests.Scenarios;

namespace InventoryX.Presentation.Tests;

public sealed class UxOperationStatusContractTests
{
    [Fact]
    public async Task OpenApi_publishes_operation_status_by_id_and_safe_key()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        using var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v2/swagger.json"));
        var paths = document.RootElement.GetProperty("paths");

        paths.TryGetProperty("/api/v2/operations/{id}", out _).Should().BeTrue();
        paths.TryGetProperty("/api/v2/operations/by-key", out _).Should().BeTrue();
        var openApi = document.RootElement.ToString();
        openApi.Should().Contain("\"state\"");
        openApi.Should().Contain("\"pollAfterSeconds\"");
        openApi.Should().Contain("\"updatedAt\"");
    }

    [Theory]
    [InlineData("/api/v2/operations/cccccccc-cccc-cccc-cccc-cccccccccccc")]
    [InlineData("/api/v2/operations/by-key?operationKind=inventory.adjust")]
    public async Task Status_lookups_require_an_authenticated_actor(string path)
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        if (path.Contains("by-key", StringComparison.Ordinal))
            client.DefaultRequestHeaders.Add("Idempotency-Key", "client-key");

        var response = await client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
