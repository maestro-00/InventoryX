using InventoryX.Application.DTOs.Common;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Queries.Requests.Common;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Common;
using InventoryX.Domain.Models.Tenancy;
using MediatR;

namespace InventoryX.Application.Queries.RequestHandlers.Common;

public sealed class GetOperationStatusQueryHandler(
    IOperationIdentityStore store, ITenantContext tenantContext, IPosAccess access)
    : IRequestHandler<GetOperationStatusQuery, OperationStatusDto>
{
    public async Task<OperationStatusDto> Handle(GetOperationStatusQuery request, CancellationToken cancellationToken)
    {
        if (tenantContext.TenantId is not Guid tenantId || string.IsNullOrWhiteSpace(tenantContext.UserId))
            throw new NotFoundException("Operation not found.");

        OperationIdentity? operation;
        if (request.OperationId is Guid operationId)
        {
            operation = await store.FindByIdAsync(tenantId, tenantContext.UserId, operationId, cancellationToken);
        }
        else if (!string.IsNullOrWhiteSpace(request.OperationKind) &&
                 !string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            operation = await store.FindAsync(tenantId, tenantContext.UserId,
                request.OperationKind, request.IdempotencyKey, cancellationToken);
        }
        else
        {
            throw new NotFoundException("Operation not found.");
        }

        if (operation is null)
            throw new NotFoundException("Operation not found.");

        await access.RequireAsync(RequiredPermission(operation.OperationKind), cancellationToken);
        var state = operation.State switch
        {
            OperationIdentityState.InProgress => "InProgress",
            OperationIdentityState.Unresolved => "Unresolved",
            OperationIdentityState.Completed => "Completed",
            OperationIdentityState.FailedNoEffect => "FailedNoEffect",
            _ => throw new InvalidOperationException("The operation status is unsupported."),
        };

        return new OperationStatusDto(operation.Id, operation.OperationKind, state,
            operation.SafeErrorCode, operation.ResultReferenceType, operation.ResultReferenceId,
            operation.ResultStatusCode, (int)Math.Ceiling(Math.Clamp(operation.NextPollDelayMs ?? 750, 250, 30_000) / 1000d),
            operation.UpdatedAtUtc);
    }

    private static Permission RequiredPermission(string operationKind)
    {
        if (operationKind.StartsWith("inventory.", StringComparison.Ordinal) ||
            operationKind.StartsWith("stock.", StringComparison.Ordinal) ||
            operationKind.StartsWith("transfer.", StringComparison.Ordinal) ||
            operationKind.StartsWith("count.", StringComparison.Ordinal))
            return Permission.ManageStock;
        if (operationKind.StartsWith("purchase.", StringComparison.Ordinal) ||
            operationKind.StartsWith("supplier.", StringComparison.Ordinal))
            return Permission.ManagePurchasing;
        if (operationKind.StartsWith("return.", StringComparison.Ordinal) ||
            operationKind.StartsWith("refund.", StringComparison.Ordinal) ||
            operationKind.StartsWith("void.", StringComparison.Ordinal))
            return Permission.Refund;
        if (operationKind.StartsWith("sale.", StringComparison.Ordinal))
            return Permission.Sell;
        throw new CustomException("You are not permitted to view this operation.", 403);
    }
}
