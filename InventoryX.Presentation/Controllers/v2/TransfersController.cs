using System.ComponentModel.DataAnnotations;
using InventoryX.Application.Commands.Requests.Inventory;
using InventoryX.Application.DTOs.Common;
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
[Route("api/v2/transfers")]
[Tags("Inventory Transfers")]
public sealed class TransfersController(ISender sender, IPosAccess stockAccess) : ControllerBase
{
    public sealed class CreateBody
    {
        public Guid FromLocationId { get; init; }
        public Guid ToLocationId { get; init; }
        [Required, MinLength(1)]
        public IReadOnlyList<TransferLineInput> Lines { get; init; } = [];
    }
    public sealed class ReceiptBody
    {
        [Required, MinLength(1)]
        public IReadOnlyList<IncrementalReceiptLineInput> Lines { get; init; } = [];
        public bool IsFinal { get; init; }
        public string? DiscrepancyReason { get; init; }
    }

    [HttpGet]
    [ProducesResponseType(typeof(PagedResult<IncrementalTransferSummaryDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<PagedResult<IncrementalTransferSummaryDto>>> List(
        [FromQuery] GetIncrementalTransfersQuery query, CancellationToken ct)
    {
        await stockAccess.RequireAsync(Permission.ManageStock, ct);
        return Ok(await sender.Send(query, ct));
    }

    [HttpPost]
    [ProducesResponseType(typeof(IncrementalTransferDetailDto), StatusCodes.Status201Created)]
    public async Task<ActionResult<IncrementalTransferDetailDto>> Create(
        CreateBody body, [FromHeader(Name = "Idempotency-Key"), Required] string? idempotencyKey, CancellationToken ct)
    {
        await stockAccess.RequireAsync(Permission.ManageStock, ct);
        if (string.IsNullOrWhiteSpace(idempotencyKey)) return Problem(statusCode: 400, title: "Idempotency-Key is required.");
        var result = await sender.Send(new CreateIncrementalTransferCommand(
            body.FromLocationId, body.ToLocationId, body.Lines, idempotencyKey), ct);
        var detail = await sender.Send(new GetTransferDetailQuery(result.Id), ct);
        ConcurrencyHeaders.SetResponseVersion(Response, detail.Version);
        return CreatedAtAction(nameof(Get), new { id = result.Id }, detail);
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(IncrementalTransferDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IncrementalTransferDetailDto>> Get(Guid id, CancellationToken ct)
    {
        await stockAccess.RequireAsync(Permission.ManageStock, ct);
        var detail = await sender.Send(new GetTransferDetailQuery(id), ct);
        ConcurrencyHeaders.SetResponseVersion(Response, detail.Version);
        return Ok(detail);
    }

    [HttpPost("{id:guid}/dispatch")]
    [ProducesResponseType(typeof(IncrementalTransferDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    public async Task<ActionResult<IncrementalTransferDetailDto>> Dispatch(
        Guid id, [FromHeader(Name = "If-Match"), Required] string? ifMatch,
        [FromHeader(Name = "Idempotency-Key"), Required] string? idempotencyKey, CancellationToken ct)
    {
        await stockAccess.RequireAsync(Permission.ManageStock, ct);
        if (string.IsNullOrWhiteSpace(idempotencyKey)) return Problem(statusCode: 400, title: "Idempotency-Key is required.");
        var version = ConcurrencyHeaders.RequireExpectedVersion(Request);
        await sender.Send(new DispatchIncrementalTransferCommand(id, version, idempotencyKey), ct);
        var detail = await sender.Send(new GetTransferDetailQuery(id), ct);
        ConcurrencyHeaders.SetResponseVersion(Response, detail.Version);
        return Ok(detail);
    }

    [HttpPost("{id:guid}/cancel")]
    [ProducesResponseType(typeof(IncrementalTransferDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    public async Task<ActionResult<IncrementalTransferDetailDto>> Cancel(
        Guid id, [FromHeader(Name = "If-Match"), Required] string? ifMatch,
        [FromHeader(Name = "Idempotency-Key"), Required] string? idempotencyKey, CancellationToken ct)
    {
        await stockAccess.RequireAsync(Permission.ManageStock, ct);
        if (string.IsNullOrWhiteSpace(idempotencyKey)) return Problem(statusCode: 400, title: "Idempotency-Key is required.");
        var version = ConcurrencyHeaders.RequireExpectedVersion(Request);
        await sender.Send(new CancelIncrementalTransferCommand(id, version, idempotencyKey), ct);
        var detail = await sender.Send(new GetTransferDetailQuery(id), ct);
        ConcurrencyHeaders.SetResponseVersion(Response, detail.Version);
        return Ok(detail);
    }

    [HttpPost("{id:guid}/receipts")]
    [ProducesResponseType(typeof(IncrementalTransferDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    public async Task<ActionResult<IncrementalTransferDetailDto>> Receive(
        Guid id, ReceiptBody body, [FromHeader(Name = "If-Match"), Required] string? ifMatch,
        [FromHeader(Name = "Idempotency-Key"), Required] string? idempotencyKey, CancellationToken ct)
    {
        await stockAccess.RequireAsync(Permission.ManageStock, ct);
        if (string.IsNullOrWhiteSpace(idempotencyKey)) return Problem(statusCode: 400, title: "Idempotency-Key is required.");
        var version = ConcurrencyHeaders.RequireExpectedVersion(Request);
        await sender.Send(new ReceiveIncrementalTransferCommand(id, version, idempotencyKey,
            body.Lines, body.IsFinal, body.DiscrepancyReason), ct);
        var detail = await sender.Send(new GetTransferDetailQuery(id), ct);
        ConcurrencyHeaders.SetResponseVersion(Response, detail.Version);
        return Ok(detail);
    }

    [HttpGet("{id:guid}/receipts")]
    [ProducesResponseType(typeof(PagedResult<IncrementalReceiptDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<PagedResult<IncrementalReceiptDto>>> Receipts(
        Guid id, [FromQuery] GetTransferReceiptsQuery query, CancellationToken ct)
    {
        await stockAccess.RequireAsync(Permission.ManageStock, ct);
        return Ok(await sender.Send(query with { TransferId = id }, ct));
    }
}
