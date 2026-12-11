using System.Security.Cryptography;
using System.Text;
using InventoryX.Application.Behaviors;
using MediatR;

namespace InventoryX.Application.Commands.Requests.Inventory;

public record StockCountLineInput(Guid LineId, decimal CountedQty);
public record StockCountLineResult(Guid Id, Guid ProductId, decimal ExpectedQty, decimal? CountedQty, decimal VarianceQty, decimal VarianceValue);
public record StockCountResult(Guid Id, string Scope, string Status, Guid LocationId, List<StockCountLineResult> Lines);

public sealed class OpenStockCountCommand : IRequest<StockCountResult>, ITenantWriteCommand
{
    public Guid LocationId { get; init; }
    public string Scope { get; init; } = "Full";
    public List<Guid> ProductIds { get; init; } = [];
    public Guid? CategoryId { get; init; }
}

public sealed record OpenV2StockCountResult(Guid Id) : IOperationResultReference
{
    public string ResultReferenceType => "StockCount";
    public string ResultReferenceId => Id.ToString("D");
}

public sealed record OpenV2StockCountCommand : IRequest<OpenV2StockCountResult>, ITenantWriteCommand, IGuardedOperationRequest
{
    public Guid LocationId { get; init; }
    public string Scope { get; init; } = "Full";
    public List<Guid> ProductIds { get; init; } = [];
    public Guid? CategoryId { get; init; }
    public string IdempotencyKey { get; init; } = string.Empty;
    public string OperationKind => "inventory.count.open";
    public string PayloadHash => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{LocationId:N}|{Scope.Trim().ToUpperInvariant()}|{CategoryId:N}|{string.Join(',', ProductIds.Order())}")));
    public string? AggregateIds => LocationId.ToString("D");
}

public sealed class UpdateStockCountLinesCommand : IRequest<StockCountResult>, ITenantWriteCommand
{
    public Guid CountId { get; init; }
    public string? ExpectedVersion { get; init; }
    public List<StockCountLineInput> Lines { get; init; } = [];
}

public abstract class StockCountActionCommand : IRequest<StockCountResult>, ITenantWriteCommand, IAuditedCommand
{
    public Guid CountId { get; init; }
    public string? ExpectedVersion { get; init; }
    public string? Reason { get; init; }
    public abstract string AuditAction { get; }
    public string AuditEntityType => "StockCount";
    public string AuditEntityId => CountId.ToString();
}

public sealed class SubmitStockCountCommand : StockCountActionCommand { public override string AuditAction => "stock.count.submit"; }
public sealed class ApproveStockCountCommand : StockCountActionCommand, IGuardedOperationRequest
{
    public override string AuditAction => "stock.count.approve";
    public string OperationKind => "inventory.count.approve";
    public string IdempotencyKey { get; init; } = string.Empty;
    public string PayloadHash => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{CountId:N}|{ExpectedVersion}|{Reason?.Trim()}")));
    public string? AggregateIds => CountId.ToString("D");
}
public sealed class RejectStockCountCommand : StockCountActionCommand { public override string AuditAction => "stock.count.reject"; }
