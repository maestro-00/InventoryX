using System.ComponentModel.DataAnnotations;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InventoryX.Application.Commands.Requests.Inventory;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Queries.Requests.Inventory;
using InventoryX.Application.Repository;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Common;
using InventoryX.Domain.Models.Inventory;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Presentation.Contracts;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Presentation.Controllers.v2;

[ApiController]
[Authorize(Roles = "Owner,Administrator,Manager,StockClerk")]
[Route("api/v2/stock")]
[Tags("Stock Effects")]
public sealed class StockController(
    ISender sender,
    IAppDbContext context,
    IPosAccess stockAccess,
    ITenantContext tenantContext) : ControllerBase
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public sealed class QuantityLine
    {
        public Guid ProductId { get; init; }
        public Guid? VariantId { get; init; }
        [Range(typeof(decimal), "0.0001", "999999999999")]
        public decimal Quantity { get; init; }
        [RegularExpression("^(Increase|Decrease)$")]
        public string Direction { get; init; } = string.Empty;
        public decimal? UnitCost { get; init; }
    }
    public sealed class AdjustmentBody
    {
        public Guid LocationId { get; init; }
        public string ReasonCode { get; init; } = string.Empty;
        public string? Note { get; init; }
        [Required, MinLength(1)]
        public IReadOnlyList<QuantityLine> Lines { get; init; } = [];
    }
    public sealed class ConsumptionBody
    {
        public Guid LocationId { get; init; }
        public string ReasonCode { get; init; } = string.Empty;
        public string? Note { get; init; }
        [Required, MinLength(1)]
        public IReadOnlyList<QuantityLine> Lines { get; init; } = [];
    }
    public sealed class CorrectionBody
    {
        [Range(typeof(decimal), "0.0001", "999999999999")]
        public decimal Quantity { get; init; }
        [RegularExpression("^(Increase|Decrease)$")]
        public string Direction { get; init; } = string.Empty;
        public string ReasonCode { get; init; } = string.Empty;
        public string? Note { get; init; }
    }
    public sealed record StockWriteResult<T>(T Result, string StockVersion);

    [HttpGet("version")]
    [ProducesResponseType(typeof(StockVersionDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<StockVersionDto>> GetVersion(
        [FromQuery] Guid locationId, [FromQuery] Guid productId, CancellationToken ct)
    {
        await stockAccess.RequireAsync(Permission.ManageStock, ct);
        var version = await sender.Send(new GetStockVersionQuery(locationId, productId), ct);
        ConcurrencyHeaders.SetResponseVersion(Response, version.Version);
        return Ok(version);
    }

    [HttpPost("adjustments")]
    [ProducesResponseType(typeof(StockWriteResult<RecordStockAdjustmentResult>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    public async Task<ActionResult<StockWriteResult<RecordStockAdjustmentResult>>> Adjust(
        AdjustmentBody body,
        [FromHeader(Name = "If-Match"), Required] string? ifMatch,
        [FromHeader(Name = "Idempotency-Key"), Required] string? idempotencyKey,
        CancellationToken ct)
    {
        await stockAccess.RequireAsync(Permission.ManageStock, ct);
        ValidateLines(body.Lines);
        var lines = body.Lines.Select(line => new AdjustmentLineDto
        {
            ProductId = line.ProductId,
            VariantId = line.VariantId,
            QtyDelta = Signed(line.Quantity, line.Direction),
            UnitCost = line.UnitCost,
        }).ToList();
        var result = await ExecuteAsync("stock.adjustment.v2", idempotencyKey, body, body.LocationId,
            body.Lines.Select(line => line.ProductId),
            () => sender.Send(new RecordStockAdjustmentCommand
            {
                LocationId = body.LocationId,
                ReasonCode = body.ReasonCode,
                Note = body.Note,
                Lines = lines,
            }, ct), ct);
        return Ok(result);
    }

    [HttpPost("consumption")]
    [ProducesResponseType(typeof(StockWriteResult<RecordStockAdjustmentResult>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    public async Task<ActionResult<StockWriteResult<RecordStockAdjustmentResult>>> Consume(
        ConsumptionBody body,
        [FromHeader(Name = "If-Match"), Required] string? ifMatch,
        [FromHeader(Name = "Idempotency-Key"), Required] string? idempotencyKey,
        CancellationToken ct)
    {
        await stockAccess.RequireAsync(Permission.ManageStock, ct);
        ValidateLines(body.Lines, requireDecrease: true);
        var lines = body.Lines.Select(line => new AdjustmentLineDto
        {
            ProductId = line.ProductId,
            VariantId = line.VariantId,
            QtyDelta = line.Quantity,
            UnitCost = line.UnitCost,
        }).ToList();
        var result = await ExecuteAsync("stock.consumption.v2", idempotencyKey, body, body.LocationId,
            body.Lines.Select(line => line.ProductId),
            () => sender.Send(new RecordConsumptionCommand
            {
                LocationId = body.LocationId,
                ReasonCode = body.ReasonCode,
                Note = body.Note,
                Lines = lines,
            }, ct), ct);
        return Ok(result);
    }

    [HttpPost("movements/{id:guid}/correct")]
    [Authorize(Roles = "Owner,Administrator,Manager")]
    [ProducesResponseType(typeof(StockWriteResult<InventoryX.Application.DTOs.Inventory.StockMovementDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    public async Task<ActionResult<StockWriteResult<InventoryX.Application.DTOs.Inventory.StockMovementDto>>> Correct(
        Guid id, CorrectionBody body,
        [FromHeader(Name = "If-Match"), Required] string? ifMatch,
        [FromHeader(Name = "Idempotency-Key"), Required] string? idempotencyKey,
        CancellationToken ct)
    {
        await stockAccess.RequireAsync(Permission.ManageStock, ct);
        if (body.Quantity <= 0) throw new FluentValidation.ValidationException("Correction quantity must be positive.");
        var original = await context.StockMovements.AsNoTracking().SingleOrDefaultAsync(row => row.Id == id, ct)
            ?? throw new NotFoundException("Stock movement not found.");
        var result = await ExecuteAsync("stock.movement-correction.v2", idempotencyKey, new { id, body },
            original.LocationId, [original.ProductId],
            () => sender.Send(new CorrectMovementCommand
            {
                MovementId = id,
                CorrectedQtyDelta = Signed(body.Quantity, body.Direction),
                ReasonCode = body.ReasonCode,
                Note = body.Note,
            }, ct), ct);
        return Ok(result);
    }

    private async Task<StockWriteResult<T>> ExecuteAsync<T>(string operationKind, string? key, object payload,
        Guid locationId, IEnumerable<Guid> productIds, Func<Task<T>> action, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 200)
            throw new FluentValidation.ValidationException("A valid Idempotency-Key is required.");
        var expectedVersion = ConcurrencyHeaders.RequireExpectedVersion(Request);
        var tenantId = tenantContext.TenantId ?? throw new ConflictException("A tenant is required for stock writes.");
        var actorId = tenantContext.UserId;
        if (string.IsNullOrWhiteSpace(actorId)) throw new ConflictException("An authenticated actor is required.");
        var productSet = productIds.Distinct().Order().ToArray();
        var payloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOptions))));

        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var existing = await context.OperationIdentities.SingleOrDefaultAsync(identity =>
            identity.TenantId == tenantId && identity.ActorId == actorId && identity.OperationKind == operationKind && identity.Key == key, ct);
        if (existing is not null)
        {
            if (existing.PayloadHash != payloadHash)
                throw new OperationIdentityConflictException("The Idempotency-Key was already used for a different stock request.");
            if (existing.State != OperationIdentityState.Completed || existing.ResultJson is null)
                throw new ConflictException("The stock operation is still being resolved. Check operation status before retrying.");
            var replay = JsonSerializer.Deserialize<StockWriteResult<T>>(existing.ResultJson, JsonOptions)
                ?? throw new ConflictException("The saved stock operation result is unavailable.");
            await transaction.CommitAsync(ct);
            ConcurrencyHeaders.SetResponseVersion(Response, replay.StockVersion);
            return replay;
        }

        var identity = new OperationIdentity
        {
            ActorId = actorId,
            OperationKind = operationKind,
            Key = key,
            PayloadHash = payloadHash,
            State = OperationIdentityState.InProgress,
            NextPollDelayMs = 750,
        };
        context.OperationIdentities.Add(identity);
        await context.SaveChangesAsync(ct);

        var currentVersion = await CurrentStockVersionAsync(locationId, productSet, ct);
        ConcurrencyHeaders.EnsureCurrentVersion(expectedVersion, currentVersion);
        var result = await action();
        var nextVersion = await CurrentStockVersionAsync(locationId, productSet, ct);
        var response = new StockWriteResult<T>(result, nextVersion);
        identity.State = OperationIdentityState.Completed;
        identity.ResultReferenceType = "StockEffect";
        identity.ResultJson = JsonSerializer.Serialize(response, JsonOptions);
        identity.ResultStatusCode = StatusCodes.Status200OK;
        identity.NextPollDelayMs = null;
        identity.UpdatedAtUtc = DateTime.UtcNow;
        await context.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        ConcurrencyHeaders.SetResponseVersion(Response, nextVersion);
        return response;
    }

    private async Task<string> CurrentStockVersionAsync(Guid locationId, Guid[] productIds, CancellationToken ct)
    {
        var rows = await context.StockLevels.AsNoTracking()
            .Where(level => level.LocationId == locationId && productIds.Contains(level.ProductId))
            .OrderBy(level => level.ProductId).ThenBy(level => level.VariantId).ThenBy(level => level.BatchId)
            .Select(level => new
            {
                level.ProductId,
                level.VariantId,
                level.BatchId,
                level.RowVersion,
            }).ToListAsync(ct);
        return StockVersionToken.Create(rows.Select(row =>
            new StockVersionComponent(row.ProductId, row.VariantId, row.BatchId, row.RowVersion)));
    }

    private static void ValidateLines(IReadOnlyList<QuantityLine> lines, bool requireDecrease = false)
    {
        if (lines.Count == 0 || lines.Any(line => line.Quantity <= 0))
            throw new FluentValidation.ValidationException("Stock quantities must be greater than zero.");
        if (lines.Any(line => line.Direction is not ("Increase" or "Decrease")))
            throw new FluentValidation.ValidationException("Direction must be Increase or Decrease.");
        if (requireDecrease && lines.Any(line => line.Direction != "Decrease"))
            throw new FluentValidation.ValidationException("Consumption quantities must use Decrease direction.");
    }

    private static decimal Signed(decimal quantity, string direction) => direction switch
    {
        "Increase" => quantity,
        "Decrease" => -quantity,
        _ => throw new FluentValidation.ValidationException("Direction must be Increase or Decrease."),
    };
}
