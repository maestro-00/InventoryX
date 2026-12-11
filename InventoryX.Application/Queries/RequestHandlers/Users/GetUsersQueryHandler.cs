using InventoryX.Application.DTOs.Common;
using InventoryX.Application.DTOs.Users;
using InventoryX.Application.Repository;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Tenancy;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Queries.RequestHandlers.Users;

public sealed class GetUsersQueryHandler(IAppDbContext context, ITenantContext tenantContext, IPosAccess posAccess)
    : IRequestHandler<GetUsersQuery, PagedResult<UserListItemDto>>
{
    public async Task<PagedResult<UserListItemDto>> Handle(GetUsersQuery request, CancellationToken cancellationToken)
    {
        await posAccess.RequireAsync(Permission.ManageUsers, cancellationToken);
        var tenantId = tenantContext.TenantId
            ?? throw new UnauthorizedAccessException("Tenant context is required.");

        var query = context.Users.AsNoTracking()
            .Where(item => item.TenantId == tenantId)
            .OrderBy(item => item.Email);
        var total = await query.LongCountAsync(cancellationToken);
        var users = await query
            .Skip(request.Skip)
            .Take(request.PageSize)
            .ToListAsync(cancellationToken);
        var roleIds = users.Where(item => item.RoleId.HasValue).Select(item => item.RoleId!.Value).Distinct().ToArray();
        var roles = await context.AppRoles.AsNoTracking().Where(item => roleIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        var items = users.Select(item =>
        {
            var role = item.RoleId is { } roleId && roles.TryGetValue(roleId, out var found) ? found : null;
            var actions = item.Status switch
            {
                InventoryX.Domain.Models.UserStatus.Invited => new[] { "revokeInvitation" },
                InventoryX.Domain.Models.UserStatus.Active when !item.IsOwner => new[] { "editAccess", "deactivate" },
                _ => Array.Empty<string>(),
            };
            return new UserListItemDto(item.Id, item.Email, item.Name, item.RoleId, item.LocationScope,
                item.Status, item.IsOwner, item.ConcurrencyStamp)
            {
                RoleName = role?.Name,
                Capabilities = role is null ? Array.Empty<string>() : Enum.GetValues<Permission>()
                    .Where(permission => permission != Permission.None && role.Permissions.HasFlag(permission))
                    .Select(permission => permission.ToString()).ToArray(),
                AllowedActions = actions,
            };
        }).ToList();
        return PagedResult<UserListItemDto>.Create(items, request.Page, request.PageSize, total);
    }
}
