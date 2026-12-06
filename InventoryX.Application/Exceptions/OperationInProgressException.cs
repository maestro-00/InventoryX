namespace InventoryX.Application.Exceptions;

public sealed class OperationInProgressException(Guid operationId, int nextPollDelayMs)
    : Exception("The operation is still being reconciled.")
{
    public Guid OperationId { get; } = operationId;
    public int NextPollDelayMs { get; } = Math.Clamp(nextPollDelayMs, 250, 30_000);
}
