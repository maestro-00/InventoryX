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
[Route("api/v2/returns")]
[Tags("Returns")]
public sealed class ReturnsController(ISender sender, IAfterSaleReviewService reviews, IPosAccess access) : ControllerBase
{
    public sealed record GuardedReturnBody(
        string ReviewId,
        AfterSaleReviewRequest Review,
        Guid? ApprovalId = null,
        string RefundTender = "Original",
        string? Reason = null);

    [HttpPost("reviews")]
    [ProducesResponseType(typeof(AfterSaleReviewDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public Task<ActionResult<AfterSaleReviewDto>> ReviewReturn(AfterSaleReviewRequest body,
        [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
        => Review(body, "return", cancellationToken);

    [HttpPost("exchange-reviews")]
    [ProducesResponseType(typeof(AfterSaleReviewDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public Task<ActionResult<AfterSaleReviewDto>> ReviewExchange(AfterSaleReviewRequest body,
        [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
        => Review(body, "exchange", cancellationToken);

    [HttpPost]
    [ProducesResponseType(typeof(ReturnTransactionDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), 428)]
    public Task<ActionResult<ReturnTransactionDto>> CommitReturn(GuardedReturnBody body,
        [FromHeader(Name = "If-Match")] string? ifMatch,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
        => Commit(body, "return", idempotencyKey, cancellationToken);

    [HttpPost("exchange")]
    [ProducesResponseType(typeof(ReturnTransactionDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), 428)]
    public Task<ActionResult<ReturnTransactionDto>> CommitExchange(GuardedReturnBody body,
        [FromHeader(Name = "If-Match")] string? ifMatch,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
        => Commit(body, "exchange", idempotencyKey, cancellationToken);

    private async Task<ActionResult<AfterSaleReviewDto>> Review(AfterSaleReviewRequest body, string action,
        CancellationToken cancellationToken)
    {
        var expectedVersion = ConcurrencyHeaders.RequireExpectedVersion(Request);
        await sender.Send(new GetSaleQuery { Id = body.SaleId }, cancellationToken);
        await access.RequireAsync(Permission.Refund, cancellationToken);
        if (action == "exchange") await access.RequireAsync(Permission.Sell, cancellationToken);
        var request = CopyReview(body, action);
        var result = await reviews.ReviewAsync(request, cancellationToken);
        ConcurrencyHeaders.EnsureCurrentVersion(expectedVersion, result.SourceVersion);
        ConcurrencyHeaders.SetResponseVersion(Response, result.SourceVersion);
        return Ok(result);
    }

    private async Task<ActionResult<ReturnTransactionDto>> Commit(GuardedReturnBody body, string action,
        string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        var ifMatch = ConcurrencyHeaders.RequireExpectedVersion(Request);
        if (string.IsNullOrWhiteSpace(idempotencyKey)) return BadRequest(new ProblemDetails { Title = "Idempotency-Key is required." });
        var request = CopyReview(body.Review, action);
        var result = await sender.Send(new CommitReviewedReturnCommand
        {
            ReviewToken = body.ReviewId,
            Review = request,
            IfMatch = ifMatch,
            IdempotencyKey = idempotencyKey,
            ApprovalId = body.ApprovalId,
            RefundTender = body.RefundTender,
            Reason = body.Reason,
        }, cancellationToken);
        var currentSale = await sender.Send(new GetSaleQuery { Id = request.SaleId }, cancellationToken);
        ConcurrencyHeaders.SetResponseVersion(Response, currentSale.Version);
        if (result.OperationId is Guid operationId) Response.Headers.Location = $"/api/v2/operations/{operationId:D}";
        Response.Headers.CacheControl = "no-store";
        return StatusCode(StatusCodes.Status201Created, result);
    }

    private static AfterSaleReviewRequest CopyReview(AfterSaleReviewRequest body, string action) => new()
    {
        SaleId = body.SaleId,
        Action = action,
        RefundTender = body.RefundTender,
        Reason = body.Reason,
        RegisterId = body.RegisterId,
        ShiftId = body.ShiftId,
        Lines = body.Lines,
        ReplacementLines = body.ReplacementLines,
        Payments = body.Payments,
    };

}
