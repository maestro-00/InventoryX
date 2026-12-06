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
[Route("api/v2/goods-receipts")]
[Tags("Guarded Purchasing Effects")]
public sealed class GoodsReceiptsController(ISender sender, IAppDbContext context, IPosAccess access, ITenantContext tenant)
    : ControllerBase
{
    public sealed record LandedCostBody(
        [Required, RegularExpression("^(Freight|Duty|Clearing|Insurance)$")] string CostType,
        [Range(typeof(decimal), "0.0001", "999999999999")] decimal TotalAmount, string? Notes);

    [HttpPost("{id:guid}/landed-costs")]
    [ProducesResponseType(typeof(GuardedPurchasingWriteResult<LandedCostAllocationDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    public async Task<ActionResult<GuardedPurchasingWriteResult<LandedCostAllocationDto>>> AllocateLandedCosts(
        Guid id, LandedCostBody body, [FromHeader(Name = "If-Match"), Required] string? ifMatch,
        [FromHeader(Name = "Idempotency-Key"), Required] string? idempotencyKey, CancellationToken ct)
    {
        await access.RequireAsync(Permission.ManagePurchasing, ct);
        await access.RequireAsync(Permission.ViewProfit, ct);
        var result = await GuardedPurchasingOperationExecutor.ExecuteAsync(context, tenant, Request, Response,
            "purchasing.landed-cost.v2", idempotencyKey ?? string.Empty, body, id, true,
            () => sender.Send(new AllocateLandedCostsCommand
            {
                GoodsReceiptId = id,
                CostType = body.CostType,
                TotalAmount = body.TotalAmount,
                Notes = body.Notes,
            }, ct), touchParent: true, cancellationToken: ct);
        return Ok(result);
    }
}
