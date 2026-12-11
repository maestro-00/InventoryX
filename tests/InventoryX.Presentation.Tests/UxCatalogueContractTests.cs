using System.Text.Json;
using InventoryX.Presentation.Tests.Scenarios;

namespace InventoryX.Presentation.Tests;

[Collection("UX catalogue contract SQLite")]
public sealed class UxCatalogueContractTests
{
    [Fact]
    public async Task Product_list_documents_page_and_page_size_contract()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        using var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
        var parameters = document.RootElement.GetProperty("paths")
            .GetProperty("/api/v1/products").GetProperty("get")
            .GetProperty("parameters").EnumerateArray()
            .ToDictionary(parameter => parameter.GetProperty("name").GetString()!, StringComparer.OrdinalIgnoreCase);

        parameters.Should().ContainKey("page");
        parameters.Should().ContainKey("pageSize");
    }

    [Fact]
    public async Task Product_list_documents_allowlisted_sort_values()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        using var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
        var parameters = document.RootElement.GetProperty("paths")
            .GetProperty("/api/v1/products").GetProperty("get")
            .GetProperty("parameters").EnumerateArray()
            .ToDictionary(parameter => parameter.GetProperty("name").GetString()!, StringComparer.OrdinalIgnoreCase);

        parameters.Should().ContainKey("sort");
        var schema = parameters["sort"].GetProperty("schema");
        var enumSchema = schema.TryGetProperty("enum", out _)
            ? schema
            : document.RootElement.GetProperty("components").GetProperty("schemas")
                .GetProperty(schema.GetProperty("$ref").GetString()!.Split('/').Last());
        enumSchema.GetProperty("enum").EnumerateArray()
            .Select(value => value.GetString()!.ToLowerInvariant())
            .Should().BeEquivalentTo("name", "sku", "price", "updatedat");
    }

    [Fact]
    public async Task Product_list_does_not_allow_callers_to_request_cost_visibility()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        using var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
        var parameters = document.RootElement.GetProperty("paths")
            .GetProperty("/api/v1/products").GetProperty("get")
            .GetProperty("parameters").EnumerateArray()
            .ToDictionary(parameter => parameter.GetProperty("name").GetString()!, StringComparer.OrdinalIgnoreCase);

        parameters.Should().NotContainKey("includeCost");
    }

    [Fact]
    public async Task Product_import_contract_keeps_mapping_validation_and_commit_separate()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        using var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
        var paths = document.RootElement.GetProperty("paths");

        paths.TryGetProperty("/api/v1/import/products", out _).Should().BeTrue();
        paths.TryGetProperty("/api/v1/import/products/{jobId}/mapping", out _).Should().BeTrue();
        paths.TryGetProperty("/api/v1/import/products/{jobId}/commit", out _).Should().BeTrue();
        var json = document.RootElement.ToString();
        json.Should().Contain("\"preview\"");
        json.Should().Contain("\"rowNumber\"");
        json.Should().Contain("\"errors\"");
    }
}
