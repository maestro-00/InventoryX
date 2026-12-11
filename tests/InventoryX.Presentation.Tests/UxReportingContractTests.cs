using System.Text.Json;
using InventoryX.Presentation.Tests.Scenarios;

namespace InventoryX.Presentation.Tests;

[Collection("UX reporting contract SQLite")]
public sealed class UxReportingContractTests
{
    [Fact]
    public async Task Reports_publish_readable_names_schedule_lifecycle_and_expiring_exports()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        using var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
        var paths = document.RootElement.GetProperty("paths");
        paths.TryGetProperty("/api/v1/reports/schedules/{id}", out var schedule).Should().BeTrue();
        schedule.TryGetProperty("patch", out _).Should().BeTrue();
        var exportPoll = paths.GetProperty("/api/v1/reports/export-jobs/{id}").GetProperty("get");
        exportPoll.GetProperty("responses").TryGetProperty("410", out _).Should().BeTrue();
        var contract = document.RootElement.ToString();
        contract.Should().Contain("version").And.Contain("timeZone").And.Contain("isEnabled")
            .And.Contain("expiresAt").And.Contain("locationName").And.Contain("staffName");
    }

    [Fact]
    public async Task Report_routes_require_authenticated_manager_access()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/api/v1/reports/sales?from=2026-12-01&to=2026-12-05");
        response.StatusCode.Should().Be(System.Net.HttpStatusCode.Unauthorized);
    }
}
