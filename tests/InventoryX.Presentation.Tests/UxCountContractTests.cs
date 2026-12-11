using System.Text.Json;
using InventoryX.Presentation.Tests.Scenarios;

namespace InventoryX.Presentation.Tests;

[Collection("UX count contract SQLite")]
public sealed class UxCountContractTests
{
    [Fact]
    public async Task V2_count_contract_exposes_paged_summary_detail_lines_and_guarded_decisions()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        using var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v2/swagger.json"));
        var paths = document.RootElement.GetProperty("paths");

        paths.TryGetProperty("/api/v2/counts", out var list).Should().BeTrue();
        list.TryGetProperty("get", out _).Should().BeTrue();
        paths.TryGetProperty("/api/v2/counts/{id}", out var detail).Should().BeTrue();
        detail.TryGetProperty("get", out _).Should().BeTrue();
        paths.TryGetProperty("/api/v2/counts/{id}/lines", out var lines).Should().BeTrue();
        lines.TryGetProperty("get", out _).Should().BeTrue();
        lines.TryGetProperty("put", out _).Should().BeTrue();
        paths.TryGetProperty("/api/v2/counts/{id}/submit", out _).Should().BeTrue();
        paths.TryGetProperty("/api/v2/counts/{id}/approve", out var approve).Should().BeTrue();
        paths.TryGetProperty("/api/v2/counts/{id}/reject", out var reject).Should().BeTrue();

        var listParameters = list.GetProperty("get").GetProperty("parameters")
            .EnumerateArray().Select(parameter => parameter.GetProperty("name").GetString()).ToArray();
        listParameters.Should().Contain("page").And.Contain("pageSize");
        list.GetProperty("post").GetProperty("parameters").EnumerateArray()
            .Select(parameter => parameter.GetProperty("name").GetString()).Should().Contain("Idempotency-Key");
        var lineParameters = lines.GetProperty("get").GetProperty("parameters")
            .EnumerateArray().Select(parameter => parameter.GetProperty("name").GetString()).ToArray();
        lineParameters.Should().Contain("page").And.Contain("pageSize").And.Contain("Search").And.Contain("Barcode");
        lines.GetProperty("put").GetProperty("parameters").EnumerateArray()
            .Select(parameter => parameter.GetProperty("name").GetString()).Should().Contain("If-Match");
        approve.GetProperty("post").GetProperty("parameters").EnumerateArray()
            .Select(parameter => parameter.GetProperty("name").GetString())
            .Should().Contain("If-Match").And.Contain("Idempotency-Key");
        reject.GetProperty("post").GetProperty("parameters").EnumerateArray()
            .Select(parameter => parameter.GetProperty("name").GetString()).Should().Contain("If-Match");
    }

    [Fact]
    public async Task Count_line_contract_documents_stable_identity_nullable_zero_and_stale_version_policy()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        using var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v2/swagger.json"));
        var contract = document.RootElement.ToString();
        contract.Should().Contain("pageSize");
        contract.Should().Contain("If-Match");
        contract.Should().Contain("412");
        contract.Should().Contain("428");
        contract.Should().Contain("uncounted");
        contract.Should().Contain("200");
        contract.Should().Contain("reason");

        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        var properties = schemas.EnumerateObject()
            .Where(schema => schema.Name.EndsWith("StockCountLineDto", StringComparison.Ordinal)
                && schema.Value.TryGetProperty("properties", out _))
            .SelectMany(schema => schema.Value.GetProperty("properties").EnumerateObject())
            .ToArray();
        properties.Should().Contain(property => property.Name.Equals("id", StringComparison.OrdinalIgnoreCase));
        var countedQuantity = properties.First(property => property.Name.Equals("countedQty", StringComparison.OrdinalIgnoreCase));
        countedQuantity.Value.GetProperty("nullable").GetBoolean().Should().BeTrue();
    }
}
