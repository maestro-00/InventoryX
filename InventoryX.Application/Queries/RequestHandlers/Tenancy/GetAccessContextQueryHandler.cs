using System.Security.Cryptography;
using System.Text;
using InventoryX.Application.DTOs.Tenancy;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Queries.Requests.Tenancy;
using InventoryX.Application.Repository;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Inventory;
using InventoryX.Domain.Models.Tenancy;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Queries.RequestHandlers.Tenancy;

public sealed class GetAccessContextQueryHandler(IAppDbContext context, ITenantContext tenantContext)
    : IRequestHandler<GetAccessContextQuery, AccessContextDto>
{
    private sealed record Feature(string Key, Func<PlanDefinition, bool> Enabled);

    private static readonly Feature[] Features =
    [
        new("purchaseOrders", plan => plan.PurchaseOrders),
        new("batchExpiry", plan => plan.BatchExpiry),
        new("serials", plan => plan.Serials),
        new("multiCurrency", plan => plan.MultiCurrency),
        new("customRoles", plan => plan.CustomRoles),
        new("advancedReports", plan => plan.AdvancedReports),
        new("integrations", plan => plan.Integrations),
    ];

    public async Task<AccessContextDto> Handle(GetAccessContextQuery request, CancellationToken cancellationToken)
    {
        if (tenantContext.TenantId is not Guid tenantId || string.IsNullOrWhiteSpace(tenantContext.UserId) ||
            string.IsNullOrWhiteSpace(tenantContext.Role))
            throw new CustomException("Access could not be verified. Retry the request.", StatusCodes.Status503ServiceUnavailable);

        var role = await context.AppRoles.AsNoTracking().SingleOrDefaultAsync(
            item => item.IsSystem && item.Name == tenantContext.Role, cancellationToken);
        var subscription = await context.Subscriptions.AsNoTracking().Where(item => item.TenantId == tenantId)
            .Include(item => item.Plan)
            .SingleOrDefaultAsync(cancellationToken);
        if (role is null || subscription?.Plan is null)
            throw new CustomException("Access could not be verified. Retry the request.", StatusCodes.Status503ServiceUnavailable);

        var permissions = Enum.GetValues<Permission>()
            .Where(permission => permission != Permission.None && (role.Permissions & permission) == permission)
            .Select(permission => permission.ToString())
            .Order(StringComparer.Ordinal)
            .ToArray();
        var locationQuery = context.Locations.AsNoTracking()
            .Where(location => location.TenantId == tenantId && location.IsActive && !location.IsDeleted);
        if (tenantContext.LocationScope != "*")
        {
            var scopedIds = (tenantContext.LocationScope ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(value => Guid.TryParse(value, out var id) ? id : Guid.Empty)
                .Where(id => id != Guid.Empty)
                .Distinct()
                .ToArray();
            locationQuery = locationQuery.Where(location => scopedIds.Contains(location.Id));
        }
        var allowedLocationIds = await locationQuery.OrderBy(location => location.Id)
            .Select(location => location.Id).ToArrayAsync(cancellationToken);

        var plans = await context.PlanDefinitions.AsNoTracking().Where(plan => plan.IsActive)
            .OrderBy(plan => plan.MonthlyPrice).ThenBy(plan => plan.Name)
            .ToArrayAsync(cancellationToken);
        var effectiveFeatures = Features.ToDictionary(feature => feature.Key, feature => feature.Enabled(subscription.Plan));
        var requiredPlanLabels = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var feature in Features)
        {
            if (effectiveFeatures[feature.Key]) continue;
            var plan = plans.FirstOrDefault(feature.Enabled);
            if (plan is not null) requiredPlanLabels[feature.Key] = plan.Name;
        }

        var now = DateTime.UtcNow;
        var status = SubscriptionAccessPolicy.EffectiveStatus(subscription, now);
        var accessMode = status switch
        {
            SubscriptionStatus.PastDue => "grace",
            SubscriptionStatus.ReadOnly or SubscriptionStatus.Cancelled or SubscriptionStatus.PurgePending => "readOnly",
            _ => "normal",
        };
        var permissionRevision = Revision($"{role.Id:D}:{role.Name}:{(long)role.Permissions}");
        var entitlementRevision = Revision(
            $"{subscription.Plan.Id:D}:{status}:{string.Join(',', effectiveFeatures.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}={pair.Value}"))}");

        return new AccessContextDto(
            tenantContext.UserId,
            tenantId,
            tenantContext.Role,
            permissions,
            allowedLocationIds,
            permissionRevision,
            entitlementRevision,
            effectiveFeatures,
            requiredPlanLabels,
            accessMode,
            SubscriptionAccessPolicy.AuthorizationDeadline(subscription));
    }

    private static string Revision(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
