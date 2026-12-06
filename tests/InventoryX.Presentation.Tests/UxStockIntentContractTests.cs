using System.Text.Json;
using InventoryX.Presentation.Tests.Scenarios;

namespace InventoryX.Presentation.Tests;

[Collection("UX stock-intent contract SQLite")]
public sealed class UxStockIntentContractTests
{
    [Fact]
    public async Task V2_stock_intent_contract_exposes_versioned_adjustment_consumption_and_correction()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        using var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v2/swagger.json"));
        var paths = document.RootElement.GetProperty("paths");

        paths.TryGetProperty("/api/v2/stock/version", out _).Should().BeTrue();
        paths.TryGetProperty("/api/v2/stock/adjustments", out _).Should().BeTrue();
        paths.TryGetProperty("/api/v2/stock/consumption", out _).Should().BeTrue();
        paths.TryGetProperty("/api/v2/stock/movements/{id}/correct", out _).Should().BeTrue();
        var contract = document.RootElement.ToString();
        contract.Should().Contain("Idempotency-Key");
        contract.Should().Contain("If-Match");
        contract.Should().Contain("quantity");
        contract.Should().Contain("direction");
        contract.Should().Contain("reasonCode");
        contract.Should().Contain("stockVersion");
        foreach (var path in new[] { "/api/v2/stock/adjustments", "/api/v2/stock/consumption", "/api/v2/stock/movements/{id}/correct" })
        {
            var parameters = paths.GetProperty(path).GetProperty("post").GetProperty("parameters")
                .EnumerateArray().Select(parameter => parameter.GetProperty("name").GetString()).ToArray();
            parameters.Should().Contain("If-Match").And.Contain("Idempotency-Key");
        }
    }
}
