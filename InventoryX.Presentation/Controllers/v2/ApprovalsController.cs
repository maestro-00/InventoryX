using InventoryX.Application.Commands.Requests.Selling;
using InventoryX.Application.DTOs.Selling;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace InventoryX.Presentation.Controllers.v2;

[ApiController]
[Authorize]
[Route("api/v2/approvals")]
[Tags("Approvals")]
public sealed class ApprovalsController(ISender sender) : ControllerBase
{
    public sealed record RequestApprovalBody(
        string ReviewId,
        AfterSaleReviewRequest Review,
        string OperationKind,
        string IdempotencyKey,
        string ManagerEmail,
        string Password,
        string? TwoFactorCode = null);

    public sealed record VerifyApprovalBody(string TwoFactorCode);

    /// <summary>Verify a manager's consent for one exact, current after-sale review.</summary>
    [HttpPost]
    [ProducesResponseType(typeof(ApprovalGrantResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApprovalGrantResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ApprovalGrantResponse>> Create(
        RequestApprovalBody body, CancellationToken cancellationToken)
    {
        var result = await sender.Send(new RequestApprovalCommand
        {
            ReviewToken = body.ReviewId,
            Review = body.Review,
            OperationKind = body.OperationKind,
            OperationKey = body.IdempotencyKey,
            ManagerIdentifier = body.ManagerEmail,
            Password = body.Password,
            TwoFactorCode = body.TwoFactorCode,
        }, cancellationToken);
        Response.Headers.CacheControl = "no-store";
        return result.Status == "two_factor_required" ? Ok(result) : StatusCode(StatusCodes.Status201Created, result);
    }

    /// <summary>Complete a bound approval challenge using the manager's existing two-factor code.</summary>
    [HttpPost("{challengeId:guid}/verify")]
    [ProducesResponseType(typeof(ApprovalGrantResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ApprovalGrantResponse>> Verify(
        Guid challengeId, VerifyApprovalBody body, CancellationToken cancellationToken)
    {
        var result = await sender.Send(new VerifyApprovalCommand
        {
            ChallengeId = challengeId,
            TwoFactorCode = body.TwoFactorCode,
        }, cancellationToken);
        Response.Headers.CacheControl = "no-store";
        return StatusCode(StatusCodes.Status201Created, result);
    }
}
