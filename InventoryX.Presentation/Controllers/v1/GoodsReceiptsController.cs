using InventoryX.Application.DTOs.Purchasing;
using InventoryX.Application.Queries.Requests.Purchasing;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Tenancy;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace InventoryX.Presentation.Controllers.v1;

[Route("api/v1/goods-receipts")]
[Authorize(Roles = "Owner,Administrator,Manager")]
[Tags("GoodsReceipts")]
public sealed class GoodsReceiptsController(ISender sender, IPosAccess purchasingAccess) : ApiControllerBase
{
    [HttpGet("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<GoodsReceiptDetailDto>> Detail(Guid id, CancellationToken cancellationToken)
    {
        await purchasingAccess.RequireAsync(Permission.ManagePurchasing, cancellationToken);
        await purchasingAccess.RequireAsync(Permission.ViewProfit, cancellationToken);
        var result = await sender.Send(new GetGoodsReceiptDetailQuery(id), cancellationToken);
        Response.Headers.ETag = $"W/\"{result.Version}\"";
        return Ok(result);
    }
}
