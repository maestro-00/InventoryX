using System.Text.Json;
using InventoryX.Application.Behaviors;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Common;
using MediatR;

namespace InventoryX.Application.Tests;

/// <summary>
/// Application-level contract for durable guarded mutation identity.
/// </summary>
public sealed class UxOperationIdentityBehaviorTests
{
    private static readonly Guid TenantId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private const string ActorId = "actor-1";
    private static readonly Guid OperationId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");

    [Fact]
    public async Task Validation_failure_is_recorded_as_no_effect_and_is_not_replayed_as_success()
    {
        var store = new Mock<IOperationIdentityStore>(MockBehavior.Strict);
        store.Setup(x => x.FindAsync(TenantId, ActorId, "inventory.adjust", "key-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync((OperationIdentity?)null);
        store.Setup(x => x.BeginAsync(It.IsAny<OperationIdentity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OperationIdentity identity, CancellationToken _) =>
            { identity.Id = OperationId; identity.State = OperationIdentityState.InProgress; return identity; });
        store.Setup(x => x.MarkFailedNoEffectAsync(OperationId, "validation_failed", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var behavior = CreateBehavior(store.Object);
        var request = new GuardedRequest("key-1", "payload-a", "v1");
        var exception = await Assert.ThrowsAsync<FluentValidation.ValidationException>(() => Invoke(behavior, request, _ =>
            Task.FromException<string>(new FluentValidation.ValidationException("invalid quantity"))));

        Assert.Equal("invalid quantity", exception.Message);
        store.VerifyAll();
    }

    [Fact]
    public async Task Completed_same_key_and_payload_replays_saved_response_without_running_stale_guard()
    {
        var saved = JsonSerializer.Serialize("committed-result");
        var store = new Mock<IOperationIdentityStore>(MockBehavior.Strict);
        store.Setup(x => x.FindAsync(TenantId, ActorId, "inventory.adjust", "key-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OperationIdentity
            {
                Id = OperationId,
                PayloadHash = "payload-a",
                State = OperationIdentityState.Completed,
                ResultJson = saved,
                ResultStatusCode = 200,
            });

        var behavior = CreateBehavior(store.Object);
        var handlerCalled = false;
        var result = await Invoke(behavior, new GuardedRequest("key-1", "payload-a", "obsolete-v0"), _ =>
        {
            handlerCalled = true;
            return Task.FromException<string>(new StaleVersionException());
        });

        Assert.Equal("committed-result", result);
        Assert.False(handlerCalled);
    }

    [Fact]
    public async Task Reusing_key_with_different_payload_returns_conflict_without_effect()
    {
        var store = ExistingIdentity("payload-original", OperationIdentityState.Completed);
        var behavior = CreateBehavior(store.Object);
        var handlerCalled = false;

        await Assert.ThrowsAsync<OperationIdentityConflictException>(() => Invoke(
            behavior, new GuardedRequest("key-1", "payload-changed", "v1"), _ =>
            {
                handlerCalled = true;
                return Task.FromResult("must-not-run");
            }));

        Assert.False(handlerCalled);
    }

    [Theory]
    [InlineData(OperationIdentityState.InProgress)]
    [InlineData(OperationIdentityState.Unresolved)]
    public async Task Pending_or_unresolved_identity_returns_status_reference_without_repeating_effect(
        OperationIdentityState state)
    {
        var store = ExistingIdentity("payload-a", state);
        var behavior = CreateBehavior(store.Object);
        var handlerCalled = false;

        var exception = await Assert.ThrowsAsync<OperationInProgressException>(() => Invoke(
            behavior, new GuardedRequest("key-1", "payload-a", "v1"), _ =>
            {
                handlerCalled = true;
                return Task.FromResult("duplicate-effect");
            }));

        Assert.Equal(OperationId, exception.OperationId);
        Assert.False(handlerCalled);
    }

    [Fact]
    public async Task Store_completion_failure_does_not_report_mutation_as_completed()
    {
        var store = new Mock<IOperationIdentityStore>(MockBehavior.Strict);
        store.Setup(x => x.FindAsync(TenantId, ActorId, "inventory.adjust", "key-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync((OperationIdentity?)null);
        store.Setup(x => x.BeginAsync(It.IsAny<OperationIdentity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OperationIdentity identity, CancellationToken _) =>
            { identity.Id = OperationId; identity.State = OperationIdentityState.InProgress; return identity; });
        store.Setup(x => x.CompleteAsync(OperationId, It.IsAny<string>(), 200, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("identity store unavailable"));

        var behavior = CreateBehavior(store.Object);

        await Assert.ThrowsAsync<IOException>(() => Invoke(behavior,
            new GuardedRequest("key-1", "payload-a", "v1"), _ => Task.FromResult("effect-result")));
        store.Verify(x => x.CompleteAsync(OperationId, It.IsAny<string>(), 200, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Successful_result_persists_a_typed_effect_reference()
    {
        var store = new Mock<IOperationIdentityStore>(MockBehavior.Strict);
        store.Setup(x => x.FindAsync(TenantId, ActorId, "inventory.adjust", "key-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync((OperationIdentity?)null);
        store.Setup(x => x.BeginAsync(It.IsAny<OperationIdentity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OperationIdentity identity, CancellationToken _) =>
            { identity.Id = OperationId; identity.State = OperationIdentityState.InProgress; return identity; });
        store.Setup(x => x.CompleteWithReferenceAsync(OperationId, It.IsAny<string>(), 200,
                "StockAdjustment", "adjustment-1", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var tenant = new Mock<ITenantContext>();
        tenant.SetupGet(x => x.TenantId).Returns(TenantId);
        tenant.SetupGet(x => x.UserId).Returns(ActorId);
        var behavior = new OperationIdentityBehavior<GuardedRequest, ReferencedResult>(store.Object, tenant.Object);

        var result = await behavior.Handle(new GuardedRequest("key-1", "payload-a", "v1"),
            _ => Task.FromResult(new ReferencedResult("adjustment-1")), CancellationToken.None);

        Assert.Equal("adjustment-1", result.ResultReferenceId);
        store.VerifyAll();
    }

    private static Mock<IOperationIdentityStore> ExistingIdentity(string payloadHash, OperationIdentityState state)
    {
        var store = new Mock<IOperationIdentityStore>(MockBehavior.Strict);
        store.Setup(x => x.FindAsync(TenantId, ActorId, "inventory.adjust", "key-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OperationIdentity
            {
                Id = OperationId,
                PayloadHash = payloadHash,
                State = state,
                NextPollDelayMs = 750,
            });
        return store;
    }

    private static OperationIdentityBehavior<GuardedRequest, string> CreateBehavior(IOperationIdentityStore store)
    {
        var tenant = new Mock<ITenantContext>();
        tenant.SetupGet(x => x.TenantId).Returns(TenantId);
        tenant.SetupGet(x => x.UserId).Returns(ActorId.ToString());
        return new OperationIdentityBehavior<GuardedRequest, string>(store, tenant.Object);
    }

    private static Task<string> Invoke(OperationIdentityBehavior<GuardedRequest, string> behavior,
        GuardedRequest request, Func<CancellationToken, Task<string>> handler) =>
        behavior.Handle(request, (ct) => handler(ct), CancellationToken.None);

    private sealed record GuardedRequest(string IdempotencyKey, string PayloadHash, string ExpectedVersion)
        : IGuardedOperationRequest
    {
        public string OperationKind => "inventory.adjust";
    }

    private sealed record ReferencedResult(string ResultReferenceId) : IOperationResultReference
    {
        public string ResultReferenceType => "StockAdjustment";
    }

    private sealed class StaleVersionException : Exception { }
}
