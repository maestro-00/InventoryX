using InventoryX.Application.DTOs.Common;
using InventoryX.Application.Queries.Requests.Common;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace InventoryX.Presentation.Controllers.v2;

[ApiController]
[Authorize]
[Route("api/v2/operations")]
public sealed class OperationsController(IMediator mediator) : ControllerBase
{
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(OperationStatusDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<OperationStatusDto>> GetById(Guid id, CancellationToken cancellationToken)
    {
        var status = await mediator.Send(new GetOperationStatusQuery(id, null, null), cancellationToken);
        Response.Headers.CacheControl = "no-store";
        return Ok(status);
    }

    [HttpGet("by-key")]
    [ProducesResponseType(typeof(OperationStatusDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<OperationStatusDto>> GetByKey(
        [FromQuery] string operationKind, [FromHeader(Name = "Idempotency-Key")] string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var status = await mediator.Send(
            new GetOperationStatusQuery(null, operationKind, idempotencyKey), cancellationToken);
        Response.Headers.CacheControl = "no-store";
        return Ok(status);
    }
}
