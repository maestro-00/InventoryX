using FluentAssertions;
using InventoryX.Application.Commands.RequestHandlers.Auth;
using InventoryX.Application.Commands.Requests.Auth;
using InventoryX.Application.DTOs.Users;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Queries.RequestHandlers.Users;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models;
using InventoryX.Domain.Models.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Tests.Auth;

public sealed class UxAdministrationHandlerTests : IDisposable
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly TestDb _db;

    public UxAdministrationHandlerTests() => _db = new TestDb(_tenantId);

    [Fact]
    public async Task User_list_projects_fixed_role_capabilities_and_safe_invitation_actions()
    {
        await using var context = _db.CreateContext();
        var role = new Role
        {
            Id = Guid.NewGuid(),
            Name = "Cashier",
            Permissions = Permission.Sell | Permission.Refund,
            IsSystem = true,
        };
        context.AppRoles.Add(role);
        context.Users.Add(new User
        {
            Id = "invited-user",
            TenantId = _tenantId,
            UserName = "staff@example.com",
            Email = "staff@example.com",
            RoleId = role.Id,
            Status = UserStatus.Invited,
        });
        await context.SaveChangesAsync();

        var access = TestPosAccess.For(context, _db.TenantContext, "Admin", Permission.ManageUsers);
        var result = await new GetUsersQueryHandler(context, _db.TenantContext, access)
            .Handle(new GetUsersQuery { Page = 1, PageSize = 20 }, CancellationToken.None);

        var user = result.Items.Single();
        user.GetType().GetProperty("RoleName").Should().NotBeNull("staff need a readable fixed-role label");
        user.GetType().GetProperty("Capabilities").Should().NotBeNull("permission names need a safe capability projection");
        user.GetType().GetProperty("AllowedActions").Should().NotBeNull("invitation actions depend on current state");
        var capabilities = user.GetType().GetProperty("Capabilities")!.GetValue(user) as IEnumerable<string>;
        capabilities.Should().NotBeNull();
        capabilities.Should().Contain("Sell").And.Contain("Refund");
        var actions = user.GetType().GetProperty("AllowedActions")!.GetValue(user) as IEnumerable<string>;
        actions.Should().NotBeNull();
        actions.Should().Contain("revokeInvitation");
    }

    [Fact]
    public async Task Update_rejects_a_role_that_is_not_one_of_the_fixed_system_roles()
    {
        await using var context = _db.CreateContext();
        var user = new User
        {
            Id = "staff-user",
            TenantId = _tenantId,
            UserName = "staff@example.com",
            Email = "staff@example.com",
        };
        context.Users.Add(user);
        await context.SaveChangesAsync();
        var handler = new UpdateUserAccessCommandHandler(
            context, _db.TenantContext,
            TestPosAccess.For(context, _db.TenantContext, "Admin", Permission.ManageUsers));

        var act = () => handler.Handle(new UpdateUserAccessCommand
        {
            UserId = user.Id,
            RoleId = Guid.NewGuid(),
        }, CancellationToken.None);

        await act.Should().ThrowAsync<NotFoundException>();
        (await context.Users.SingleAsync()).RoleId.Should().BeNull();
    }

    [Fact]
    public async Task Update_rejects_a_location_scope_outside_the_authoritys_scope_without_effects()
    {
        _db.TenantContext.LocationScope = "33333333-3333-4333-8333-333333333333";
        await using var context = _db.CreateContext();
        var user = new User
        {
            Id = "staff-user",
            TenantId = _tenantId,
            UserName = "staff@example.com",
            Email = "staff@example.com",
        };
        context.Users.Add(user);
        await context.SaveChangesAsync();
        var handler = new UpdateUserAccessCommandHandler(
            context, _db.TenantContext,
            TestPosAccess.For(context, _db.TenantContext, "Admin", Permission.ManageUsers));

        var act = () => handler.Handle(new UpdateUserAccessCommand
        {
            UserId = user.Id,
            LocationScope = "44444444-4444-4444-8444-444444444444",
        }, CancellationToken.None);

        await act.Should().ThrowAsync<CustomException>().Where(error => error.StatusCode == 403);
        (await context.Users.SingleAsync()).LocationScope.Should().BeNull();
    }

    [Fact]
    public async Task Update_rejects_an_unknown_access_state_without_effects()
    {
        await using var context = _db.CreateContext();
        var user = new User { Id = "state-user", TenantId = _tenantId, UserName = "state@example.com", Email = "state@example.com" };
        context.Users.Add(user);
        await context.SaveChangesAsync();
        var handler = new UpdateUserAccessCommandHandler(
            context, _db.TenantContext,
            TestPosAccess.For(context, _db.TenantContext, "Admin", Permission.ManageUsers));

        var act = () => handler.Handle(new UpdateUserAccessCommand
        {
            UserId = user.Id,
            Status = (UserStatus)999,
        }, CancellationToken.None);

        await act.Should().ThrowAsync<CustomException>().Where(error => error.StatusCode == 400);
        (await context.Users.SingleAsync()).Status.Should().Be(UserStatus.Active);
    }

    public void Dispose() => _db.Dispose();
}
