using InventoryX.Application.Commands.Requests.Purchasing;
using InventoryX.Application.DTOs.Common;
using InventoryX.Application.DTOs.Purchasing;
using InventoryX.Application.Queries.Requests.Purchasing;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Tenancy;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace InventoryX.Presentation.Controllers.v1;

[Route("api/v1")]
[Authorize(Roles = "Owner,Administrator,Manager")]
public sealed class SupplierInvoicesController(ISender sender, IPosAccess purchasingAccess) : ApiControllerBase
{
    [HttpGet("supplier-invoices")]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<PagedResult<SupplierInvoiceDetailDto>> List(
        Guid? purchaseOrderId, Guid? supplierId, int page = 1, int pageSize = 50, CancellationToken cancellationToken = default)
    {
        await purchasingAccess.RequireAsync(Permission.ManagePurchasing, cancellationToken);
        await purchasingAccess.RequireAsync(Permission.ViewProfit, cancellationToken);
        return await sender.Send(new GetSupplierInvoicesQuery { PurchaseOrderId = purchaseOrderId, SupplierId = supplierId, Page = page, PageSize = pageSize }, cancellationToken);
    }

    [HttpGet("supplier-invoices/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SupplierInvoiceDetailDto>> Detail(Guid id, CancellationToken cancellationToken)
    {
        await purchasingAccess.RequireAsync(Permission.ManagePurchasing, cancellationToken);
        await purchasingAccess.RequireAsync(Permission.ViewProfit, cancellationToken);
        var result = await sender.Send(new GetSupplierInvoiceDetailQuery(id), cancellationToken);
        Response.Headers.ETag = $"W/\"{result.Version}\"";
        return Ok(result);
    }

    [HttpGet("goods-receipts/{id:guid}/landed-costs")]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<PagedResult<LandedCostHistoryDto>> LegacyLandedCostsRoute(
        Guid id, int page = 1, int pageSize = 50, CancellationToken cancellationToken = default)
    {
        await purchasingAccess.RequireAsync(Permission.ManagePurchasing, cancellationToken);
        await purchasingAccess.RequireAsync(Permission.ViewProfit, cancellationToken);
        return await sender.Send(new GetLandedCostHistoryQuery { GoodsReceiptId = id, Page = page, PageSize = pageSize }, cancellationToken);
    }

    /// <summary>Record a supplier invoice against a PO; response flags line price variances vs ordered.</summary>
    [HttpPost("supplier-invoices")]
    [ProducesResponseType(typeof(SupplierInvoiceDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public Task<SupplierInvoiceDto> RecordInvoice(
        [FromBody] RecordSupplierInvoiceCommand command,
        CancellationToken cancellationToken) =>
        sender.Send(command, cancellationToken);

    /// <summary>Allocate freight/duty/clearing/insurance across receipt lines by value; recalculates item true cost.</summary>
    [HttpPost("goods-receipts/{id:guid}/landed-costs")]
    [ProducesResponseType(typeof(LandedCostAllocationDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public Task<LandedCostAllocationDto> AllocateLandedCosts(
        Guid id,
        [FromBody] AllocateLandedCostsCommand command,
        CancellationToken cancellationToken)
    {
        command.GoodsReceiptId = id;
        return sender.Send(command, cancellationToken);
    }
}
