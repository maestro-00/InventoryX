namespace InventoryX.Application.Exceptions;

public sealed class StaleRecordVersionException(string message = "The record changed. Reload it and review your edits.")
    : Exception(message);
