using System.Text.Json.Nodes;
using InventoryX.Presentation.Tests.Scenarios;

namespace InventoryX.Presentation.Tests;

public sealed class OpenApiSnapshotTests
{
    [Fact]
    public async Task Hosted_swagger_matches_both_checked_in_client_snapshots()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        var root = FindRepositoryRoot();
        foreach (var version in new[] { "v1", "v2" })
        {
            var served = JsonNode.Parse(await client.GetStringAsync($"/swagger/{version}/swagger.json"));
            var snapshotPath = Path.Combine(root, "InventoryMS", "openapi", $"inventoryx-{version}.json");
            var snapshot = JsonNode.Parse(await File.ReadAllTextAsync(snapshotPath));
            var difference = FindFirstDifference(served, snapshot, "$");
            JsonNode.DeepEquals(served, snapshot).Should().BeTrue($"hosted Swagger {version} should match {snapshotPath}; first difference: {difference}");
        }
    }

    private static string? FindFirstDifference(JsonNode? actual, JsonNode? expected, string path)
    {
        if (JsonNode.DeepEquals(actual, expected)) return null;
        if (actual is JsonObject actualObject && expected is JsonObject expectedObject)
        {
            var keys = actualObject.Select(pair => pair.Key).Union(expectedObject.Select(pair => pair.Key)).OrderBy(key => key, StringComparer.Ordinal);
            foreach (var key in keys)
            {
                if (!actualObject.ContainsKey(key)) return $"{path}.{key} exists only in snapshot";
                if (!expectedObject.ContainsKey(key)) return $"{path}.{key} exists only in hosted Swagger";
                var nested = FindFirstDifference(actualObject[key], expectedObject[key], $"{path}.{key}");
                if (nested is not null) return nested;
            }
        }
        if (actual is JsonArray actualArray && expected is JsonArray expectedArray)
        {
            if (actualArray.Count != expectedArray.Count) return $"{path} array lengths: hosted {actualArray.Count}, snapshot {expectedArray.Count}";
            for (var index = 0; index < actualArray.Count; index++)
            {
                var nested = FindFirstDifference(actualArray[index], expectedArray[index], $"{path}[{index}]");
                if (nested is not null) return nested;
            }
        }
        return $"{path} differs: hosted={actual?.ToJsonString()}, snapshot={expected?.ToJsonString()}";
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var snapshot = Path.Combine(directory.FullName, "InventoryMS", "openapi", "inventoryx-v1.json");
            if (File.Exists(snapshot)) return directory.FullName;
        }

        throw new DirectoryNotFoundException("Could not locate the repository's InventoryMS/OpenAPI snapshots.");
    }
}
