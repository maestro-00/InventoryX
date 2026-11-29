namespace InventoryX.Application.Exceptions;

/// <summary>No collection was prepared by this recovery request; the owner must review the current price.</summary>
public sealed class RecoveryQuoteChangedException()
    : ConflictException("The recovery amount or currency changed. Review the current billing price before starting a new payment.");
