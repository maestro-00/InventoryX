using System.ComponentModel.DataAnnotations;
using InventoryX.Application.Commands.Requests.Purchasing;
using InventoryX.Application.Repository;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Presentation.Contracts;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace InventoryX.Presentation.Controllers.v2;

[ApiController]
[Authorize(Roles = "Owner,Administrator,Manager")]
[Route("api/v2/purchase-orders")]
[Tags("Guarded Purchasing Effects")]
public sealed class PurchaseOrdersController(ISender sender, IAppDbContext context, IPosAccess access, ITenantContext tenant)
    : ControllerBase
{
    public sealed record ReceiptBody(Guid LocationId, string? Notes,
        [Required, MinLength(1)] IReadOnlyList<GoodsReceiptLineInput> Lines);
    public sealed record CloseShortBody([Required, MinLength(1)] string Reason);

    [HttpPost("{id:guid}/receipts")]
    [ProducesResponseType(typeof(GuardedPurchasingWriteResult<GoodsReceiptDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    public async Task<ActionResult<GuardedPurchasingWriteResult<GoodsReceiptDto>>> Receive(
        Guid id, ReceiptBody body, [FromHeader(Name = "If-Match"), Required] string? ifMatch,
        [FromHeader(Name = "Idempotency-Key"), Required] string? idempotencyKey, CancellationToken ct)
    {
        await access.RequireAsync(Permission.ManagePurchasing, ct);
        await access.RequireAsync(Permission.ViewProfit, ct);
        var result = await GuardedPurchasingOperationExecutor.ExecuteAsync(context, tenant, Request, Response,
            "purchasing.receipt.v2", idempotencyKey ?? string.Empty, body, id, false,
            () => sender.Send(new RecordGoodsReceiptCommand
            {
                PurchaseOrderId = id,
                LocationId = body.LocationId,
                Notes = body.Notes,
                Lines = body.Lines.ToList(),
            }, ct), cancellationToken: ct);
        return Ok(result);
    }

    [HttpPost("{id:guid}/close-short")]
    [ProducesResponseType(typeof(GuardedPurchasingWriteResult<PurchaseOrderDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    public async Task<ActionResult<GuardedPurchasingWriteResult<PurchaseOrderDto>>> CloseShort(
        Guid id, CloseShortBody body, [FromHeader(Name = "If-Match"), Required] string? ifMatch,
        [FromHeader(Name = "Idempotency-Key"), Required] string? idempotencyKey, CancellationToken ct)
    {
        await access.RequireAsync(Permission.ManagePurchasing, ct);
        var result = await GuardedPurchasingOperationExecutor.ExecuteAsync(context, tenant, Request, Response,
            "purchasing.close-short.v2", idempotencyKey ?? string.Empty, body, id, false,
            () => sender.Send(new ClosePurchaseOrderShortCommand(id, body.Reason), ct), cancellationToken: ct);
        return Ok(result);
    }
}
