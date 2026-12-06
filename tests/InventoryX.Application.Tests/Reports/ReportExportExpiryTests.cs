using FluentAssertions;
using InventoryX.Application.Queries.RequestHandlers.Reports;
using InventoryX.Application.Queries.Requests.Reports;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Auditing;

namespace InventoryX.Application.Tests.Reports;

public sealed class ReportExportExpiryTests : IDisposable
{
    private readonly TestDb _db = new(Guid.NewGuid());

    [Fact]
    public async Task Expired_export_returns_explicit_expired_state_without_file_content()
    {
        await using var context = _db.CreateContext();
        var job = new ReportExportJob
        {
            ReportType = "sales",
            Format = "csv",
            Status = ReportExportStatus.Completed,
            FileName = "sales.csv",
            ContentType = "text/csv",
            Content = [1, 2, 3],
            ExpiresAt = DateTime.UtcNow.AddMinutes(-1),
        };
        context.ReportExportJobs.Add(job);
        await context.SaveChangesAsync();

        var result = await new GetReportExportJobQueryHandler(context).Handle(new GetReportExportJobQuery(job.Id), CancellationToken.None);

        result.Status.Should().Be(ReportExportStatus.Expired);
        result.Content.Should().BeNull();
        result.Error.Should().Contain("Generate a new export");
    }

    public void Dispose() => _db.Dispose();
}
