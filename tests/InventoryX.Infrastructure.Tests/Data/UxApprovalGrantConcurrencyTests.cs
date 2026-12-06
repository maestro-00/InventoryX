using FluentAssertions;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Selling;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Infrastructure.Tests.Data;

public sealed class UxApprovalGrantConcurrencyTests
{
    [Fact]
    public async Task Tenant_operation_key_is_unique_for_approval_grants()
    {
        using var db = new TestDb(Guid.NewGuid(), "cashier-1");
        await using var context = db.CreateContext();
        var first = CreateGrant("operation-1");
        context.ApprovalGrants.Add(first);
        await context.SaveChangesAsync();

        var duplicate = CreateGrant("operation-1");
        context.ApprovalGrants.Add(duplicate);
        var act = () => context.SaveChangesAsync();
        await act.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public void Approval_grant_has_a_concurrency_token_and_durable_unique_scope_index()
    {
        using var db = new TestDb(Guid.NewGuid(), "cashier-1");
        using var context = db.CreateContext();
        var entity = context.Model.FindEntityType(typeof(ApprovalGrant))!;
        entity.FindProperty(nameof(ApprovalGrant.RowVersion))!.IsConcurrencyToken.Should().BeTrue();
        entity.GetIndexes().Should().Contain(index => index.IsUnique
            && index.Properties.Select(property => property.Name).SequenceEqual(new[] { nameof(ApprovalGrant.TenantId), nameof(ApprovalGrant.OperationKey) }));
    }

    private static ApprovalGrant CreateGrant(string operationKey) => new()
    {
        RequesterUserId = "cashier-1",
        ApproverUserId = "manager-1",
        Action = "return",
        ReviewDigest = "review-digest",
        SourceVersion = "source-version",
        OperationKey = operationKey,
        Amount = 12m,
        ReviewExpiresAtUtc = DateTime.UtcNow.AddMinutes(5),
        ExpiresAtUtc = DateTime.UtcNow.AddMinutes(2),
    };
}
