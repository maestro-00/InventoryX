using InventoryX.Application.DTOs.Common;
using MediatR;

namespace InventoryX.Application.Queries.Requests.Common;

/// <summary>Resolve one operation by its opaque ID or by the caller's safe idempotency key.</summary>
public sealed record GetOperationStatusQuery(
    Guid? OperationId,
    string? OperationKind,
    string? IdempotencyKey) : IRequest<OperationStatusDto>;
