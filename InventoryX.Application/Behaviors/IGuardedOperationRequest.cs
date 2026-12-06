namespace InventoryX.Application.Behaviors;

/// <summary>Opt-in marker for effect-bearing v2 commands with durable retry identity.</summary>
public interface IGuardedOperationRequest
{
    string OperationKind { get; }
    string IdempotencyKey { get; }
    /// <summary>Server-canonical digest of the normalized command payload, including its expected version.</summary>
    string PayloadHash { get; }
    /// <summary>Optional serialized set of affected aggregate identifiers, never caller authorization proof.</summary>
    string? AggregateIds => null;
}

/// <summary>Typed durable reference returned when a guarded mutation creates or changes a record.</summary>
public interface IOperationResultReference
{
    string ResultReferenceType { get; }
    string ResultReferenceId { get; }
}
