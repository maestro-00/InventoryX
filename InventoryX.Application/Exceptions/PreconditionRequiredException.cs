namespace InventoryX.Application.Exceptions;

public sealed class PreconditionRequiredException(string message = "The If-Match header is required.")
    : CustomException(message, 428);
