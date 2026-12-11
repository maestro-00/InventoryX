using System.Text.Json;
using InventoryX.Application.Commands.Requests.Auth;
using InventoryX.Application.DTOs.Common;
using InventoryX.Application.DTOs.Users;
using InventoryX.Application.Repository;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models;
using InventoryX.Domain.Models.Tenancy;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Presentation.Controllers.v1;

[Route("api/v1/users")]
[Authorize]
[Tags("Users")]
public sealed class UsersController(
    ISender sender,
    UserManager<User> userManager,
    IAppDbContext context,
    IPosAccess posAccess,
    ITenantContext tenantContext) : ApiControllerBase
{
    public sealed record SetPinRequest(string Pin);
    public sealed record InviteUserRequest(string Email, Guid? RoleId, string? LocationScope);
    public sealed record AcceptInvitationRequest(string Token, string Password);
    public sealed record UpdateUserRequest(Guid? RoleId, string? LocationScope, UserStatus? Status);

    [HttpGet]
    [ProducesResponseType(typeof(PagedResult<UserListItemDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<PagedResult<UserListItemDto>>> List(
        [FromQuery] GetUsersQuery query,
        CancellationToken cancellationToken) =>
        Ok(await sender.Send(query, cancellationToken));

    [HttpPost("invitations")]
    [ProducesResponseType(typeof(InviteUserResultDto), StatusCodes.Status201Created)]
    public async Task<ActionResult<InviteUserResultDto>> Invite(
        InviteUserRequest request,
        CancellationToken cancellationToken)
    {
        await posAccess.RequireAsync(Permission.ManageUsers, cancellationToken);
        var tenantId = TenantId ?? throw new UnauthorizedAccessException();
        if (request.RoleId is { } roleId && !await context.AppRoles.AsNoTracking()
                .AnyAsync(role => role.Id == roleId && role.IsSystem, cancellationToken))
            return NotFound();
        if (!CanAssignScope(request.LocationScope, tenantContext.LocationScope))
            return Forbid();
        if (request.LocationScope is { Length: > 0 } scope && scope.Trim() != "*")
        {
            var ids = scope.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(value => Guid.TryParse(value, out var id) ? id : Guid.Empty).Distinct().ToArray();
            if (ids.Contains(Guid.Empty) || await context.Locations.AsNoTracking()
                    .CountAsync(location => location.TenantId == tenantId && location.IsActive && !location.IsDeleted && ids.Contains(location.Id), cancellationToken) != ids.Length)
                return BadRequest(new { message = "One or more selected locations are no longer available." });
        }
        var user = new User
        {
            UserName = request.Email,
            Email = request.Email,
            TenantId = tenantId,
            RoleId = request.RoleId,
            LocationScope = request.LocationScope,
            Status = UserStatus.Invited,
        };
        var result = await userManager.CreateAsync(user);
        if (!result.Succeeded) return ValidationProblem(new ValidationProblemDetails(result.Errors
            .GroupBy(item => item.Code).ToDictionary(group => group.Key, group => group.Select(item => item.Description).ToArray())));
        var token = await userManager.GeneratePasswordResetTokenAsync(user);
        return CreatedAtAction(nameof(List), new InviteUserResultDto(user.Id, token));
    }

    [HttpPost("invitations/{id}/accept")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Accept(string id, AcceptInvitationRequest request)
    {
        var user = await userManager.FindByIdAsync(id);
        if (user is null || user.Status != UserStatus.Invited) return NotFound();
        var result = await userManager.ResetPasswordAsync(user, request.Token, request.Password);
        if (!result.Succeeded) return BadRequest(result.Errors);
        user.Status = UserStatus.Active;
        await userManager.UpdateAsync(user);
        return NoContent();
    }

    [HttpPatch("{id}")]
    [Authorize(Roles = "Owner,Administrator")]
    [ProducesResponseType(typeof(UserListItemDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<UserListItemDto>> Update(
        string id,
        UpdateUserRequest request,
        CancellationToken cancellationToken)
    {
        var result = await sender.Send(new UpdateUserAccessCommand
        {
            UserId = id,
            RoleId = request.RoleId,
            LocationScope = request.LocationScope,
            Status = request.Status,
            ExpectedConcurrencyStamp = ParseIfMatchOpaque(),
        }, cancellationToken);
        SetETag(result.ConcurrencyStamp);
        return Ok(result);
    }

    [HttpGet("/api/v1/roles")]
    [ProducesResponseType(typeof(List<RoleDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<RoleDto>>> Roles(CancellationToken cancellationToken)
    {
        await posAccess.RequireAsync(Permission.ManageUsers, cancellationToken);
        return Ok(await context.AppRoles.AsNoTracking().OrderBy(item => item.Name).Select(item => new RoleDto(
            item.Id, item.Name, item.Permissions.ToString(), item.MaxDiscountPercent, item.MaxUnauthorizedRefundAmount))
            .ToListAsync(cancellationToken));
    }

    [HttpGet("/api/v1/audit-log")]
    [Authorize(Roles = "Owner,Administrator")]
    public async Task<ActionResult<PagedResult<object>>> AuditLog(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var query = context.AuditLogEntries.AsNoTracking().OrderByDescending(item => item.OccurredAt);
        var totalCount = await query.LongCountAsync(cancellationToken);
        var rows = await query.Skip((page - 1) * pageSize)
            .Select(item => new { item.Actor, item.OccurredAt, item.Action, item.EntityType, item.EntityId, item.BeforeJson, item.AfterJson })
            .ToListAsync(cancellationToken);
        var userTargetIds = rows.Where(item => string.Equals(item.EntityType, "User", StringComparison.OrdinalIgnoreCase))
            .Select(item => item.EntityId).Distinct().ToArray();
        var permittedUserTargetIds = await context.Users.AsNoTracking()
            .Where(user => user.TenantId == tenantContext.TenantId && userTargetIds.Contains(user.Id))
            .Select(user => user.Id).ToListAsync(cancellationToken);
        var permittedTargets = permittedUserTargetIds.ToHashSet(StringComparer.Ordinal);
        var items = rows.Select(item =>
        {
            var available = string.Equals(item.EntityType, "User", StringComparison.OrdinalIgnoreCase)
                && permittedTargets.Contains(item.EntityId);
            return new AuditLogItemDto(item.Actor, item.OccurredAt, item.Action, item.EntityType,
                available ? item.EntityId : null, available, available ? "/staff" : null,
                SafeAuditChanges(item.Action, item.EntityType, item.BeforeJson, item.AfterJson));
        }).ToList();
        return Ok(PagedResult<AuditLogItemDto>.Create(items, page, pageSize, totalCount));
    }

    private static IReadOnlyList<string> SafeAuditChanges(string action, string entityType, string? beforeJson, string? afterJson)
    {
        if (!string.Equals(action, "staff.access.update", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(entityType, "User", StringComparison.OrdinalIgnoreCase)) return Array.Empty<string>();
        var allowed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["roleId"] = "Role",
            ["roleName"] = "Role",
            ["status"] = "Status",
            ["locationScope"] = "Location access",
            ["isOwner"] = "Owner status",
        };
        var before = SafeFields(beforeJson, allowed);
        var after = SafeFields(afterJson, allowed);
        return allowed.Where(field => before.TryGetValue(field.Key, out var oldValue)
                && after.TryGetValue(field.Key, out var newValue)
                ? !string.Equals(oldValue, newValue, StringComparison.Ordinal)
                : before.ContainsKey(field.Key) || after.ContainsKey(field.Key))
            .Select(field => field.Value).Distinct().ToArray();
    }

    private static Dictionary<string, string> SafeFields(string? json, IReadOnlyDictionary<string, string> allowed)
    {
        if (string.IsNullOrWhiteSpace(json)) return new(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return new(StringComparer.OrdinalIgnoreCase);
            return document.RootElement.EnumerateObject().Where(property => allowed.ContainsKey(property.Name))
                .ToDictionary(property => property.Name, property => property.Value.GetRawText(), StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException) { return new(StringComparer.OrdinalIgnoreCase); }
    }

    [HttpPut("{userId}/pin")]
    public async Task<IActionResult> SetPin(string userId, SetPinRequest request, CancellationToken cancellationToken)
    {
        await sender.Send(new SetRegisterPinCommand { UserId = userId, Pin = request.Pin }, cancellationToken);
        return NoContent();
    }

    private static bool CanAssignScope(string? requestedScope, string? callerScope)
    {
        if (string.IsNullOrWhiteSpace(requestedScope) || requestedScope.Trim() == "*")
            return callerScope == "*";
        if (callerScope == "*") return true;
        var allowed = (callerScope ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var requested = requestedScope.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return requested.Length > 0 && requested.All(allowed.Contains);
    }
}
