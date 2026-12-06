using System.Security.Cryptography;
using System.Text;
using InventoryX.Application.Behaviors;
using MediatR;

namespace InventoryX.Application.Commands.Requests.Inventory;

public sealed record CreateIncrementalTransferResult(Guid Id, string Version, string Status) : IOperationResultReference
{
    public string ResultReferenceType => "StockTransfer";
    public string ResultReferenceId => Id.ToString("D");
}

public sealed record IncrementalTransferResult(Guid Id, string Version, string Status, bool FinalShortage);
public sealed record IncrementalReceiptLineInput(Guid LineId, decimal QuantityReceived, string? DiscrepancyReason = null);

public sealed record CreateIncrementalTransferCommand(Guid FromLocationId, Guid ToLocationId,
    IReadOnlyList<TransferLineInput> Lines, string IdempotencyKey)
    : IRequest<CreateIncrementalTransferResult>, ITenantWriteCommand, IGuardedOperationRequest
{
    public string OperationKind => "inventory.transfer.create.v2";
    public string PayloadHash => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{FromLocationId:N}|{ToLocationId:N}|{string.Join(';', Lines.OrderBy(x => x.ProductId).ThenBy(x => x.VariantId).ThenBy(x => x.BatchId).Select(x => $"{x.ProductId:N},{x.VariantId:N},{x.BatchId:N},{x.Quantity}"))}")));
    public string? AggregateIds => $"{FromLocationId:D},{ToLocationId:D}";
}

public sealed record DispatchIncrementalTransferCommand(Guid TransferId, string ExpectedVersion, string IdempotencyKey)
    : IRequest<IncrementalTransferResult>, ITenantWriteCommand, IGuardedOperationRequest
{
    public string OperationKind => "inventory.transfer.dispatch.v2";
    public string PayloadHash => Hash($"{TransferId:N}|{ExpectedVersion}");
    public string? AggregateIds => TransferId.ToString("D");
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

public sealed record CancelIncrementalTransferCommand(Guid TransferId, string ExpectedVersion, string IdempotencyKey)
    : IRequest<IncrementalTransferResult>, ITenantWriteCommand, IGuardedOperationRequest
{
    public string OperationKind => "inventory.transfer.cancel.v2";
    public string PayloadHash => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{TransferId:N}|{ExpectedVersion}")));
    public string? AggregateIds => TransferId.ToString("D");
}

public sealed record ReceiveIncrementalTransferCommand(Guid TransferId, string ExpectedVersion, string IdempotencyKey,
    IReadOnlyList<IncrementalReceiptLineInput> Lines, bool IsFinal, string? DiscrepancyReason)
    : IRequest<IncrementalTransferResult>, ITenantWriteCommand, IGuardedOperationRequest
{
    public string OperationKind => "inventory.transfer.receive.v2";
    public string PayloadHash => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{TransferId:N}|{ExpectedVersion}|{IsFinal}|{DiscrepancyReason?.Trim()}|{string.Join(';', Lines.OrderBy(x => x.LineId).Select(x => $"{x.LineId:N},{x.QuantityReceived},{x.DiscrepancyReason?.Trim()}"))}")));
    public string? AggregateIds => TransferId.ToString("D");
}
