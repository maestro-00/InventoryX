using InventoryX.Application.Exceptions;
using InventoryX.Presentation.Contracts;
using Microsoft.AspNetCore.Http;

namespace InventoryX.Presentation.Tests;

public sealed class UxConcurrencyHeaderTests
{
    [Fact]
    public void Strong_etag_round_trips_as_if_match_version()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[ConcurrencyHeaders.IfMatch] = ConcurrencyHeaders.Format("stock-v7");

        Assert.Equal("stock-v7", ConcurrencyHeaders.RequireExpectedVersion(context.Request));
    }

    [Fact]
    public void Missing_if_match_returns_precondition_required()
    {
        var context = new DefaultHttpContext();

        var exception = Assert.Throws<PreconditionRequiredException>(() =>
            ConcurrencyHeaders.RequireExpectedVersion(context.Request));

        Assert.Equal(StatusCodes.Status428PreconditionRequired, exception.StatusCode);
    }

    [Fact]
    public void Changed_version_returns_stale_record_conflict()
    {
        var exception = Assert.Throws<StaleRecordVersionException>(() =>
            ConcurrencyHeaders.EnsureCurrentVersion("stock-v7", "stock-v8"));

        Assert.Contains("record changed", exception.Message, StringComparison.OrdinalIgnoreCase);
    }
}
