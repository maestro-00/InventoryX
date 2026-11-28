using InventoryX.Application.Exceptions;
using InventoryX.Application.Repository;
using InventoryX.Domain.Models.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Services;

/// <summary>Separates the active benefit period from confirmed future paid coverage.</summary>
public static class BillingCoverageReader
{
    public static async Task<BillingPeriod?> PrepaidRenewalAsync(IAppDbContext context,
        Subscription subscription, DateTime now, CancellationToken cancellationToken)
    {
        var prepaid = await context.BillingPeriods.AsNoTracking().Where(period =>
                period.SubscriptionId == subscription.Id && period.Status == BillingPeriodStatus.Paid &&
                period.StartAt > subscription.CurrentPeriodStart && period.EndAt == subscription.CurrentPeriodEnd)
            .OrderBy(period => period.StartAt).FirstOrDefaultAsync(cancellationToken);
        if (prepaid is not null && prepaid.StartAt <= now)
            throw new ConflictException("Paid renewal terms have reached their boundary. Refresh billing before requesting this change.");
        return prepaid;
    }
}
