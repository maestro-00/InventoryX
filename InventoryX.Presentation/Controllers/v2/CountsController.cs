using System.ComponentModel.DataAnnotations;
using InventoryX.Application.Commands.Requests.Inventory;
using InventoryX.Application.DTOs.Common;
using InventoryX.Application.DTOs.Inventory;
using InventoryX.Application.Queries.Requests.Inventory;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Presentation.Contracts;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace InventoryX.Presentation.Controllers.v2;

[ApiController]
[Authorize(Roles = "Owner,Administrator,Manager,StockClerk")]
[Route("api/v2/counts")]
[Tags("Inventory Counts")]
public sealed class CountsController(ISender sender, IPosAccess stockAccess) : ControllerBase
{
    public sealed record OpenBody(Guid LocationId, string Scope, List<Guid> ProductIds, Guid? CategoryId);
    public sealed class UpdateLinesBody
    {
        [Required, MinLength(1), MaxLength(200)]
        public IReadOnlyList<StockCountLineInput> Lines { get; init; } = [];
    }
    public sealed class ReviewerBody
    {
        [Required, StringLength(500, MinimumLength = 1)]
        public string Reason { get; init; } = string.Empty;
    }

    [HttpGet]
    [ProducesResponseType(typeof(PagedResult<StockCountSummaryDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<PagedResult<StockCountSummaryDto>>> List(
        [FromQuery] GetStockCountsQuery query,
        CancellationToken cancellationToken)
    {
        await stockAccess.RequireAsync(Permission.ManageStock, cancellationToken);
        return Ok(await sender.Send(query, cancellationToken));
    }

    [HttpPost]
    [ProducesResponseType(typeof(StockCountDetailDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<StockCountDetailDto>> Open(
        OpenBody body,
        [FromHeader(Name = "Idempotency-Key"), Required] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        await stockAccess.RequireAsync(Permission.ManageStock, cancellationToken);
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            return BadRequest(new ProblemDetails { Title = "Idempotency-Key is required." });
        var created = await sender.Send(new OpenV2StockCountCommand
        {
            LocationId = body.LocationId,
            Scope = body.Scope,
            ProductIds = body.ProductIds,
            CategoryId = body.CategoryId,
            IdempotencyKey = idempotencyKey,
        }, cancellationToken);
        var detail = await sender.Send(new GetStockCountDetailQuery(created.Id), cancellationToken);
        ConcurrencyHeaders.SetResponseVersion(Response, detail.Version);
        return CreatedAtAction(nameof(Get), new { id = created.Id }, detail);
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(StockCountDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<StockCountDetailDto>> Get(Guid id, CancellationToken cancellationToken)
    {
        await stockAccess.RequireAsync(Permission.ManageStock, cancellationToken);
        var detail = await sender.Send(new GetStockCountDetailQuery(id), cancellationToken);
        ConcurrencyHeaders.SetResponseVersion(Response, detail.Version);
        return Ok(detail);
    }

    [HttpGet("{id:guid}/lines")]
    [ProducesResponseType(typeof(PagedResult<StockCountLineDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<PagedResult<StockCountLineDto>>> Lines(
        Guid id,
        [FromQuery] GetStockCountLinesQuery query,
        CancellationToken cancellationToken)
    {
        await stockAccess.RequireAsync(Permission.ManageStock, cancellationToken);
        return Ok(await sender.Send(query with { CountId = id }, cancellationToken));
    }

    [HttpPut("{id:guid}/lines")]
    [ProducesResponseType(typeof(StockCountDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    public async Task<ActionResult<StockCountDetailDto>> UpdateLines(
        Guid id,
        UpdateLinesBody body,
        [FromHeader(Name = "If-Match"), Required] string? ifMatch,
        CancellationToken cancellationToken)
    {
        await stockAccess.RequireAsync(Permission.ManageStock, cancellationToken);
        var expectedVersion = ConcurrencyHeaders.RequireExpectedVersion(Request);
        await sender.Send(new UpdateStockCountLinesCommand
        {
            CountId = id,
            ExpectedVersion = expectedVersion,
            Lines = body.Lines.ToList(),
        }, cancellationToken);
        var detail = await sender.Send(new GetStockCountDetailQuery(id), cancellationToken);
        ConcurrencyHeaders.SetResponseVersion(Response, detail.Version);
        return Ok(detail);
    }

    [HttpPost("{id:guid}/submit")]
    [ProducesResponseType(typeof(StockCountDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    public Task<ActionResult<StockCountDetailDto>> Submit(
        Guid id,
        [FromHeader(Name = "If-Match"), Required] string? ifMatch,
        CancellationToken cancellationToken) =>
        RunAction(id, ConcurrencyHeaders.RequireExpectedVersion(Request),
            version => new SubmitStockCountCommand { CountId = id, ExpectedVersion = version }, cancellationToken);

    [HttpPost("{id:guid}/approve")]
    [Authorize(Roles = "Owner,Administrator,Manager")]
    [ProducesResponseType(typeof(StockCountDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    public Task<ActionResult<StockCountDetailDto>> Approve(
        Guid id,
        ReviewerBody body,
        [FromHeader(Name = "If-Match"), Required] string? ifMatch,
        [FromHeader(Name = "Idempotency-Key"), Required] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        var expectedVersion = ConcurrencyHeaders.RequireExpectedVersion(Request);
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            return Task.FromResult<ActionResult<StockCountDetailDto>>(Problem(
                statusCode: StatusCodes.Status400BadRequest, title: "Idempotency-Key is required."));
        if (string.IsNullOrWhiteSpace(body.Reason))
            return Task.FromResult<ActionResult<StockCountDetailDto>>(Problem(
                statusCode: StatusCodes.Status400BadRequest, title: "A reviewer reason is required."));
        return RunAction(id, expectedVersion,
            version => new ApproveStockCountCommand
            {
                CountId = id,
                ExpectedVersion = version,
                Reason = body.Reason,
                IdempotencyKey = idempotencyKey,
            }, cancellationToken);
    }

    [HttpPost("{id:guid}/reject")]
    [Authorize(Roles = "Owner,Administrator,Manager")]
    [ProducesResponseType(typeof(StockCountDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    public Task<ActionResult<StockCountDetailDto>> Reject(
        Guid id,
        ReviewerBody body,
        [FromHeader(Name = "If-Match"), Required] string? ifMatch,
        CancellationToken cancellationToken)
    {
        var expectedVersion = ConcurrencyHeaders.RequireExpectedVersion(Request);
        if (string.IsNullOrWhiteSpace(body.Reason))
            return Task.FromResult<ActionResult<StockCountDetailDto>>(Problem(
                statusCode: StatusCodes.Status400BadRequest, title: "A reviewer reason is required."));
        return RunAction(id, expectedVersion,
            version => new RejectStockCountCommand
            {
                CountId = id,
                ExpectedVersion = version,
                Reason = body.Reason,
            }, cancellationToken);
    }

    private async Task<ActionResult<StockCountDetailDto>> RunAction(
        Guid id,
        string expectedVersion,
        Func<string, StockCountActionCommand> action,
        CancellationToken cancellationToken)
    {
        await stockAccess.RequireAsync(Permission.ManageStock, cancellationToken);
        await sender.Send(action(expectedVersion), cancellationToken);
        var detail = await sender.Send(new GetStockCountDetailQuery(id), cancellationToken);
        ConcurrencyHeaders.SetResponseVersion(Response, detail.Version);
        return Ok(detail);
    }
}
