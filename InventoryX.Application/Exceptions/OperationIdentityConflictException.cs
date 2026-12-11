namespace InventoryX.Application.Exceptions;

public sealed class OperationIdentityConflictException(string message)
    : ConflictException(message);
