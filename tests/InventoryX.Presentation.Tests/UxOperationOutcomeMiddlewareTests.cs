using System.Text;
using InventoryX.Application.Exceptions;
using InventoryX.Presentation.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace InventoryX.Presentation.Tests;

public sealed class UxOperationOutcomeMiddlewareTests
{
    [Fact]
    public async Task In_progress_retry_returns_202_location_and_poll_delay()
    {
        var operationId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        var middleware = new ProblemDetailsMiddleware(_ => throw new OperationInProgressException(operationId, 900),
            NullLogger<ProblemDetailsMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status202Accepted, context.Response.StatusCode);
        Assert.Equal($"/api/v2/operations/{operationId:D}", context.Response.Headers.Location);
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body, Encoding.UTF8).ReadToEndAsync();
        Assert.Contains("operation_in_progress", body);
        Assert.Contains("\"state\":\"InProgress\"", body);
        Assert.Contains("\"pollAfterSeconds\":1", body);
    }

    [Fact]
    public async Task Stale_version_returns_412_with_safe_record_changed_code()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        var middleware = new ProblemDetailsMiddleware(_ => throw new StaleRecordVersionException(),
            NullLogger<ProblemDetailsMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status412PreconditionFailed, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body, Encoding.UTF8).ReadToEndAsync();
        Assert.Contains("record_changed", body);
    }
}
