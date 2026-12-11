using InventoryX.Application.Commands.Requests.Selling;
using InventoryX.Application.DTOs.Selling;
using InventoryX.Application.Queries.Requests.Selling;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Presentation.Contracts;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace InventoryX.Presentation.Controllers.v2;

[ApiController]
[Authorize]
[Route("api/v2/sales")]
[Tags("Sales")]
public sealed class SalesController(ISender sender, IAfterSaleReviewService reviews, IPosAccess access) : ControllerBase
{
    public sealed record VoidReviewBody(string Reason);
    public sealed record GuardedVoidBody(string ReviewId, string Reason, Guid? ApprovalId = null);

    [HttpPost("{id:guid}/void-reviews")]
    [ProducesResponseType(typeof(AfterSaleReviewDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), 428)]
    public async Task<ActionResult<AfterSaleReviewDto>> ReviewVoid(
        Guid id, VoidReviewBody body, [FromHeader(Name = "If-Match")] string? ifMatch,
        CancellationToken cancellationToken)
    {
        var expectedVersion = ConcurrencyHeaders.RequireExpectedVersion(Request);
        await sender.Send(new GetSaleQuery { Id = id }, cancellationToken);
        await access.RequireAsync(Permission.VoidSale, cancellationToken);
        var result = await reviews.ReviewAsync(new AfterSaleReviewRequest
        {
            SaleId = id,
            Action = "void",
            Reason = body.Reason,
        }, cancellationToken);
        ConcurrencyHeaders.EnsureCurrentVersion(expectedVersion, result.SourceVersion);
        ConcurrencyHeaders.SetResponseVersion(Response, result.SourceVersion);
        return Ok(result);
    }

    [HttpPost("{id:guid}/void")]
    [ProducesResponseType(typeof(SaleDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), 428)]
    public async Task<ActionResult<SaleDto>> CommitVoid(
        Guid id, GuardedVoidBody body,
        [FromHeader(Name = "If-Match")] string? ifMatchHeader,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        var ifMatch = ConcurrencyHeaders.RequireExpectedVersion(Request);
        if (string.IsNullOrWhiteSpace(idempotencyKey)) return BadRequest(new ProblemDetails { Title = "Idempotency-Key is required." });
        var result = await sender.Send(new CommitReviewedVoidCommand
        {
            ReviewToken = body.ReviewId,
            Review = new AfterSaleReviewRequest { SaleId = id, Action = "void", Reason = body.Reason },
            IfMatch = ifMatch,
            IdempotencyKey = idempotencyKey,
            ApprovalId = body.ApprovalId,
        }, cancellationToken);
        ConcurrencyHeaders.SetResponseVersion(Response, result.Version);
        if (result.OperationId is Guid operationId) Response.Headers.Location = $"/api/v2/operations/{operationId:D}";
        Response.Headers.CacheControl = "no-store";
        return Ok(result);
    }
}
