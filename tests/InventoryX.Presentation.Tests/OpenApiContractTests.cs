using System.Text.Json.Nodes;
using InventoryX.Presentation.Tests.Scenarios;

namespace InventoryX.Presentation.Tests;

public sealed class OpenApiContractTests
{
    [Fact]
    public async Task Hosted_swagger_exposes_versioned_workflow_contracts()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        var requiredOperations = new[]
        {
            (Version: "v1", Path: "/api/v1/tenant/access-context", Method: "get"),
            (Version: "v1", Path: "/api/v1/transfers/{id}/receive", Method: "post"),
            (Version: "v2", Path: "/api/v2/transfers/{id}/receipts", Method: "post"),
            (Version: "v2", Path: "/api/v2/operations/{id}", Method: "get"),
            (Version: "v2", Path: "/api/v2/billing/plan-change-previews", Method: "post"),
        };

        foreach (var version in requiredOperations.Select(operation => operation.Version).Distinct())
        {
            var served = JsonNode.Parse(await client.GetStringAsync($"/swagger/{version}/swagger.json"));
            var paths = served?["paths"]?.AsObject();
            paths.Should().NotBeNull($"hosted Swagger {version} should have a paths object");

            foreach (var operation in requiredOperations.Where(item => item.Version == version))
            {
                var methods = paths!.TryGetPropertyValue(operation.Path, out var pathNode)
                    ? pathNode?.AsObject()
                    : null;
                methods.Should().NotBeNull($"hosted Swagger {version} should include {operation.Path}");
                methods!.ContainsKey(operation.Method).Should().BeTrue(
                    $"hosted Swagger {version} should include {operation.Method.ToUpperInvariant()} {operation.Path}");
            }
        }
    }
}
