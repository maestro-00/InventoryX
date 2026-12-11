using InventoryX.Application.DTOs.Common;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Queries.RequestHandlers.Common;
using InventoryX.Application.Queries.Requests.Common;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Common;
using InventoryX.Domain.Models.Tenancy;

namespace InventoryX.Application.Tests;

public sealed class UxOperationStatusTests
{
    private static readonly Guid TenantId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private const string ActorId = "operation-owner";
    private static readonly Guid OperationId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");

    [Fact]
    public async Task Lost_first_response_can_be_recovered_by_safe_key_after_reload()
    {
        var store = StoreFor(OperationIdentityState.InProgress);
        var handler = Handler(store.Object);

        var status = await handler.Handle(new GetOperationStatusQuery(null, "inventory.adjust", "safe-key"), default);

        Assert.Equal(OperationId, status.OperationId);
        Assert.Equal("InProgress", status.State);
        store.Verify(x => x.FindAsync(TenantId, ActorId, "inventory.adjust", "safe-key", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(OperationIdentityState.InProgress, "InProgress")]
    [InlineData(OperationIdentityState.Unresolved, "Unresolved")]
    [InlineData(OperationIdentityState.Completed, "Completed")]
    [InlineData(OperationIdentityState.FailedNoEffect, "FailedNoEffect")]
    public async Task Status_maps_durable_states_to_four_safe_canonical_states(
        OperationIdentityState identityState, string expected)
    {
        var store = StoreFor(identityState);
        var handler = Handler(store.Object);

        var status = await handler.Handle(new GetOperationStatusQuery(OperationId, null, null), default);

        Assert.Equal(expected, status.State);
        Assert.Equal(2, status.PollAfterSeconds);
    }

    [Fact]
    public async Task Approval_requirement_is_reported_as_awaiting_approval()
    {
        var store = StoreFor(OperationIdentityState.Unresolved, "approval_required");
        var handler = Handler(store.Object);

        var status = await handler.Handle(new GetOperationStatusQuery(OperationId, null, null), default);

        Assert.Equal("Unresolved", status.State);
        Assert.Equal("approval_required", status.SafeErrorCode);
    }

    [Fact]
    public async Task Status_lookup_requires_current_permission_and_does_not_disclose_result_when_revoked()
    {
        var store = StoreFor(OperationIdentityState.Completed);
        var access = new Mock<IPosAccess>(MockBehavior.Strict);
        access.Setup(x => x.RequireAsync(Permission.ManageStock, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CustomException("permission revoked", StatusCodes.Status403Forbidden));
        var handler = Handler(store.Object, access.Object);

        await Assert.ThrowsAsync<CustomException>(() => handler.Handle(
            new GetOperationStatusQuery(OperationId, null, null), default));
    }

    [Fact]
    public async Task Foreign_or_missing_operation_is_not_found_within_actor_scope()
    {
        var store = new Mock<IOperationIdentityStore>(MockBehavior.Strict);
        store.Setup(x => x.FindByIdAsync(TenantId, ActorId, OperationId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((OperationIdentity?)null);
        var handler = Handler(store.Object);

        await Assert.ThrowsAsync<NotFoundException>(() => handler.Handle(
            new GetOperationStatusQuery(OperationId, null, null), default));
    }

    private static Mock<IOperationIdentityStore> StoreFor(OperationIdentityState state, string? safeErrorCode = null)
    {
        var operation = new OperationIdentity
        {
            Id = OperationId,
            TenantId = TenantId,
            ActorId = ActorId,
            OperationKind = "inventory.adjust",
            Key = "safe-key",
            PayloadHash = "hash",
            State = state,
            ResultReferenceType = "StockAdjustment",
            ResultReferenceId = "result-1",
            ResultStatusCode = 200,
            NextPollDelayMs = 1250,
            SafeErrorCode = safeErrorCode,
        };
        var store = new Mock<IOperationIdentityStore>(MockBehavior.Strict);
        store.Setup(x => x.FindByIdAsync(TenantId, ActorId, OperationId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(operation);
        store.Setup(x => x.FindAsync(TenantId, ActorId, "inventory.adjust", "safe-key", It.IsAny<CancellationToken>()))
            .ReturnsAsync(operation);
        return store;
    }

    private static GetOperationStatusQueryHandler Handler(IOperationIdentityStore store, IPosAccess? access = null)
    {
        var tenant = new Mock<ITenantContext>();
        tenant.SetupGet(x => x.TenantId).Returns(TenantId);
        tenant.SetupGet(x => x.UserId).Returns(ActorId);
        access ??= Mock.Of<IPosAccess>(x => x.RequireAsync(Permission.ManageStock, It.IsAny<CancellationToken>()) == Task.CompletedTask);
        return new GetOperationStatusQueryHandler(store, tenant.Object, access);
    }
}
