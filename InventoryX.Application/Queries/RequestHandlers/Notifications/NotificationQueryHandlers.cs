using AutoMapper;
using InventoryX.Application.DTOs.Common;
using InventoryX.Application.DTOs.Notifications;
using InventoryX.Application.Queries.Requests.Notifications;
using InventoryX.Application.Repository;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Auditing;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Queries.RequestHandlers.Notifications;

public sealed class GetNotificationsQueryHandler(IAppDbContext context, ITenantContext tenantContext, IMapper mapper)
    : IRequestHandler<GetNotificationsQuery, PagedResult<NotificationDto>>
{
    public async Task<PagedResult<NotificationDto>> Handle(GetNotificationsQuery request, CancellationToken cancellationToken)
    {
        var userId = NotificationUser.Require(tenantContext);
        var disabledTypes = await context.NotificationPreferences.AsNoTracking()
            .Where(item => item.UserId == userId && item.Channel == NotificationChannel.InApp && !item.IsEnabled)
            .Select(item => item.Type).ToListAsync(cancellationToken);
        var readIds = context.NotificationReadStates.AsNoTracking()
            .Where(item => item.UserId == userId).Select(item => item.NotificationId);
        var query = context.Notifications.AsNoTracking()
            .Where(item => item.Channel == NotificationChannel.InApp &&
                           (item.UserId == null || item.UserId == userId) &&
                           !disabledTypes.Contains(item.Type));
        if (request.UnreadOnly) query = query.Where(item => !item.IsRead && !readIds.Contains(item.Id));

        var total = await query.LongCountAsync(cancellationToken);
        var notifications = await query.OrderByDescending(item => item.LastRaisedAt).ThenByDescending(item => item.Id)
            .Skip(request.Skip).Take(request.PageSize).ToListAsync(cancellationToken);
        var pageIds = notifications.Select(item => item.Id).ToList();
        var pageReadIds = (await readIds.Where(item => pageIds.Contains(item)).ToListAsync(cancellationToken)).ToHashSet();
        var items = new List<NotificationDto>(notifications.Count);
        foreach (var item in notifications)
        {
            var dto = mapper.Map<NotificationDto>(item);
            dto.IsRead = item.IsRead || pageReadIds.Contains(item.Id);
            (dto.TargetPath, dto.FallbackMessage) = await ResolveTargetAsync(item, tenantContext, context, cancellationToken);
            if (dto.FallbackMessage is not null) dto.TargetId = null;
            items.Add(dto);
        }
        return PagedResult<NotificationDto>.Create(items, request.Page, request.PageSize, total);
    }

    private static async Task<(string? Path, string? Fallback)> ResolveTargetAsync(
        Notification item, ITenantContext tenantContext, IAppDbContext context, CancellationToken cancellationToken)
    {
        if (item.TargetKind is null || string.IsNullOrWhiteSpace(item.TargetId))
            return (null, "No contextual action is available for this older alert.");
        var targetKind = item.TargetKind.Value;
        var id = item.TargetId;
        var existsAndScoped = targetKind switch
        {
            NotificationTargetKind.Product when Guid.TryParse(id, out var productId) =>
                await context.Products.AsNoTracking().AnyAsync(product => product.Id == productId, cancellationToken)
                && await LocationIsAllowed(item.TargetLocationId, tenantContext, context, cancellationToken),
            NotificationTargetKind.Location when Guid.TryParse(id, out var locationId) =>
                await LocationIsAllowed(locationId, tenantContext, context, cancellationToken),
            NotificationTargetKind.Batch when Guid.TryParse(id, out var batchId) =>
                await context.Batches.AsNoTracking().AnyAsync(batch => batch.Id == batchId, cancellationToken)
                && await LocationIsAllowed(item.TargetLocationId, tenantContext, context, cancellationToken),
            NotificationTargetKind.Sale when Guid.TryParse(id, out var saleId) =>
                await SaleIsAllowed(saleId, tenantContext, context, cancellationToken),
            NotificationTargetKind.Shift when Guid.TryParse(id, out var shiftId) =>
                await ShiftIsAllowed(shiftId, tenantContext, context, cancellationToken),
            NotificationTargetKind.Billing => string.Equals(tenantContext.Role, "Owner", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
        if (!existsAndScoped)
            return (FallbackPath(targetKind), "This alert's original item is unavailable or outside your current access. Review the current records in this area.");
        var path = targetKind switch
        {
            NotificationTargetKind.Product => "/inventory/alerts",
            NotificationTargetKind.Location => "/locations",
            NotificationTargetKind.Batch => "/inventory/batches",
            NotificationTargetKind.Sale => $"/sales/{id}",
            NotificationTargetKind.Shift => "/registers",
            NotificationTargetKind.Billing => "/settings/billing",
            _ => null,
        };
        return (path, null);
    }

    private static string FallbackPath(NotificationTargetKind kind) => kind switch
    {
        NotificationTargetKind.Product or NotificationTargetKind.Batch => "/inventory/alerts",
        NotificationTargetKind.Location => "/locations",
        NotificationTargetKind.Sale => "/sales",
        NotificationTargetKind.Shift => "/registers",
        NotificationTargetKind.Billing => "/notifications",
        _ => "/notifications",
    };

    private static async Task<bool> LocationIsAllowed(Guid? locationId, ITenantContext tenantContext,
        IAppDbContext context, CancellationToken cancellationToken)
    {
        if (locationId is not Guid id) return false;
        if (!LocationIsAllowed(id, tenantContext)) return false;
        return await context.Locations.AsNoTracking().AnyAsync(location => location.Id == id && location.IsActive && !location.IsDeleted, cancellationToken);
    }

    private static async Task<bool> SaleIsAllowed(Guid saleId, ITenantContext tenantContext,
        IAppDbContext context, CancellationToken cancellationToken)
    {
        var locationId = await context.Sales.AsNoTracking().Where(sale => sale.Id == saleId)
            .Select(sale => (Guid?)sale.LocationId).SingleOrDefaultAsync(cancellationToken);
        return await LocationIsAllowed(locationId, tenantContext, context, cancellationToken);
    }

    private static async Task<bool> ShiftIsAllowed(Guid shiftId, ITenantContext tenantContext,
        IAppDbContext context, CancellationToken cancellationToken)
    {
        var locationId = await context.Shifts.AsNoTracking().Where(shift => shift.Id == shiftId)
            .Select(shift => (Guid?)shift.Register!.LocationId).SingleOrDefaultAsync(cancellationToken);
        return await LocationIsAllowed(locationId, tenantContext, context, cancellationToken);
    }

    private static bool LocationIsAllowed(Guid locationId, ITenantContext tenantContext) =>
        tenantContext.LocationScope == "*" || (tenantContext.LocationScope ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(locationId.ToString(), StringComparer.OrdinalIgnoreCase);
}

public sealed class GetNotificationPreferencesQueryHandler(IAppDbContext context, ITenantContext tenantContext, IMapper mapper)
    : IRequestHandler<GetNotificationPreferencesQuery, IReadOnlyList<NotificationPreferenceDto>>
{
    public async Task<IReadOnlyList<NotificationPreferenceDto>> Handle(
        GetNotificationPreferencesQuery request, CancellationToken cancellationToken)
    {
        var userId = NotificationUser.Require(tenantContext);
        var preferences = await context.NotificationPreferences.AsNoTracking()
            .Where(item => item.UserId == userId).ToListAsync(cancellationToken);
        return NotificationPreferenceMatrix.Build(preferences, mapper);
    }
}

internal static class NotificationPreferenceMatrix
{
    public static IReadOnlyList<NotificationPreferenceDto> Build(IEnumerable<NotificationPreference> preferences, IMapper mapper)
    {
        var overrides = preferences.ToDictionary(item => (item.Type, item.Channel));
        return (from type in Enum.GetValues<NotificationType>()
                from channel in Enum.GetValues<NotificationChannel>()
                let key = (type, channel)
                select overrides.TryGetValue(key, out var preference)
                    ? mapper.Map<NotificationPreferenceDto>(preference)
                    : new NotificationPreferenceDto
                    {
                        Type = type,
                        Channel = channel,
                        IsEnabled = channel == NotificationChannel.InApp,
                    }).ToList();
    }
}

internal static class NotificationUser
{
    public static string Require(ITenantContext tenantContext) =>
        tenantContext.UserId ?? throw new UnauthorizedAccessException("A user identity is required for notifications.");
}
