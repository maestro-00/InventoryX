using System.ComponentModel.DataAnnotations;
using InventoryX.Application.Commands.Requests.Purchasing;
using InventoryX.Application.Exceptions;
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
[Route("api/v2/supplier-invoices")]
[Tags("Guarded Purchasing Effects")]
public sealed class SupplierInvoicesController(ISender sender, IAppDbContext context, IPosAccess access, ITenantContext tenant)
    : ControllerBase
{
    [HttpPost]
    [ProducesResponseType(typeof(GuardedPurchasingWriteResult<SupplierInvoiceDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    public async Task<ActionResult<GuardedPurchasingWriteResult<SupplierInvoiceDto>>> Record(
        [FromBody] RecordSupplierInvoiceCommand body,
        [FromHeader(Name = "If-Match"), Required] string? ifMatch,
        [FromHeader(Name = "Idempotency-Key"), Required] string? idempotencyKey, CancellationToken ct)
    {
        await access.RequireAsync(Permission.ManagePurchasing, ct);
        await access.RequireAsync(Permission.ViewProfit, ct);
        if (body.PurchaseOrderId is not Guid orderId)
            throw new FluentValidation.ValidationException("Guarded v2 invoices must reference a saved purchase order.");
        var result = await GuardedPurchasingOperationExecutor.ExecuteAsync(context, tenant, Request, Response,
            "purchasing.supplier-invoice.v2", idempotencyKey ?? string.Empty, body, orderId, false,
            () => sender.Send(body, ct), cancellationToken: ct);
        return Ok(result);
    }
}
