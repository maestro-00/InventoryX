using InventoryX.Application.Exceptions;

namespace InventoryX.Application.Options;

/// <summary>Collection is disabled until the merchant and release checks pass.</summary>
public sealed class BillingRolloutOptions
{
    public bool EnableCollection { get; set; }
    public bool EnableRenewals { get; set; }
    public bool EnablePurging { get; set; }

    public void EnsureCollectionEnabled()
    {
        if (!EnableCollection)
            throw new CustomException("Billing collection is temporarily unavailable. Your current subscription is unchanged. Try again later or contact support.", 503);
    }
}
