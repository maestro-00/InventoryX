using InventoryX.Application.DTOs.Common;
using InventoryX.Domain.Models;
using MediatR;

namespace InventoryX.Application.DTOs.Users;

public sealed record UserListItemDto(
    string Id,
    string? Email,
    string? Name,
    Guid? RoleId,
    string? LocationScope,
    UserStatus Status,
    bool IsOwner,
    string? ConcurrencyStamp)
{
    public string? RoleName { get; init; }
    public IReadOnlyList<string> Capabilities { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AllowedActions { get; init; } = Array.Empty<string>();
}

public sealed record AuditLogItemDto(string Actor, DateTime OccurredAt, string Action, string TargetType, string? TargetId, bool TargetAvailable, string? TargetPath, IReadOnlyList<string> Changes);

public sealed record RoleDto(
    Guid Id,
    string Name,
    string Permissions,
    decimal? MaxDiscountPercent,
    decimal? MaxUnauthorizedRefundAmount);

public sealed record InviteUserResultDto(string UserId, string? InviteToken);

public sealed record TwoFactorVerifyResultDto(bool Enabled);

public sealed record GetUsersQuery : PageRequest, IRequest<PagedResult<UserListItemDto>>;
