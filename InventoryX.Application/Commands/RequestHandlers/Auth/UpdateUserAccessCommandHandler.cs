using InventoryX.Application.Commands.Requests.Auth;
using InventoryX.Application.DTOs.Users;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Repository;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Tenancy;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Commands.RequestHandlers.Auth;

public sealed class UpdateUserAccessCommandHandler(IAppDbContext context, ITenantContext tenantContext, IPosAccess posAccess)
    : IRequestHandler<UpdateUserAccessCommand, UserListItemDto>
{
    public async Task<UserListItemDto> Handle(UpdateUserAccessCommand request, CancellationToken cancellationToken)
    {
        await posAccess.RequireAsync(Permission.ManageUsers, cancellationToken);
        var tenantId = tenantContext.TenantId
            ?? throw new UnauthorizedAccessException("Tenant context is required.");

        var user = await context.Users.SingleOrDefaultAsync(
                item => item.Id == request.UserId && item.TenantId == tenantId,
                cancellationToken)
            ?? throw new NotFoundException("User not found.");

        if (!string.IsNullOrEmpty(request.ExpectedConcurrencyStamp)
            && !string.Equals(user.ConcurrencyStamp, request.ExpectedConcurrencyStamp, StringComparison.Ordinal))
            throw new ConflictException("The resource was modified by another request. Reload and retry with the latest ETag.");

        if (user.IsOwner && request.Status == Domain.Models.UserStatus.Deactivated)
            throw new ConflictException("The tenant owner cannot be deactivated.");
        if (request.Status is { } status && !Enum.IsDefined(status))
            throw new CustomException("Select a supported staff access state.", 400);

        if (request.RoleId is { } roleId && !await context.AppRoles.AsNoTracking()
                .AnyAsync(role => role.Id == roleId && role.IsSystem, cancellationToken))
            throw new NotFoundException("Fixed system role not found.");

        if (request.LocationScope is { } requestedScope)
        {
            var requested = ParseScope(requestedScope);
            var allowed = ParseScope(tenantContext.LocationScope);
            if (tenantContext.LocationScope != "*" && requestedScope.Trim() != "*" && !requested.IsSubsetOf(allowed))
                throw new CustomException("You cannot assign locations outside your access scope.", 403);
            if (tenantContext.LocationScope != "*" && requestedScope.Trim() == "*")
                throw new CustomException("You cannot assign all locations outside your access scope.", 403);
            if (requestedScope.Trim() != "*")
            {
                if (requested.Any(value => !Guid.TryParse(value, out _)))
                    throw new CustomException("Location scope contains an invalid location.", 400);
                var locationIds = requested.Select(Guid.Parse).ToArray();
                var found = await context.Locations.AsNoTracking()
                    .CountAsync(location => location.TenantId == tenantId && location.IsActive && !location.IsDeleted && locationIds.Contains(location.Id), cancellationToken);
                if (found != locationIds.Length)
                    throw new CustomException("One or more selected locations are no longer available.", 400);
            }
        }

        user.RoleId = request.RoleId ?? user.RoleId;
        user.LocationScope = request.LocationScope ?? user.LocationScope;
        user.Status = request.Status ?? user.Status;
        user.ConcurrencyStamp = Guid.NewGuid().ToString();

        await context.SaveChangesAsync(cancellationToken);
        var role = user.RoleId is { } assignedRoleId
            ? await context.AppRoles.AsNoTracking().SingleOrDefaultAsync(item => item.Id == assignedRoleId, cancellationToken)
            : null;
        return new UserListItemDto(user.Id, user.Email, user.Name, user.RoleId, user.LocationScope, user.Status, user.IsOwner, user.ConcurrencyStamp)
        {
            RoleName = role?.Name,
            Capabilities = role is null ? Array.Empty<string>() : Enum.GetValues<Permission>()
                .Where(permission => permission != Permission.None && role.Permissions.HasFlag(permission))
                .Select(permission => permission.ToString()).ToArray(),
            AllowedActions = user.Status switch
            {
                Domain.Models.UserStatus.Invited => new[] { "revokeInvitation" },
                Domain.Models.UserStatus.Active when !user.IsOwner => new[] { "editAccess", "deactivate" },
                _ => Array.Empty<string>(),
            },
        };
    }

    private static HashSet<string> ParseScope(string? scope) => (scope ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
}
