using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InventoryX.Domain.Models.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace InventoryX.Infrastructure.Data;

/// <summary>Explicit audit allowlist: never serialize a billing entity or command wholesale.</summary>
internal static class BillingAuditSnapshot
{
    private static readonly IReadOnlyDictionary<Type, string[]> Fields = new Dictionary<Type, string[]>
    {
        [typeof(Subscription)] = ["PlanDefinitionId", "Status", "BillingCycle", "BillingAnchor", "CurrentPeriodStart", "CurrentPeriodEnd", "TrialEndsAt", "GraceExpiresAt", "CancelledAt", "PurgeAt", "RetentionWarningAcceptedAt", "CurrentPaymentMethodId", "PendingPlanDefinitionId", "FailedChargeAttempts"],
        [typeof(BillingPeriod)] = ["SubscriptionId", "PlanDefinitionId", "StartAt", "EndAt", "Cycle", "Status", "BaseAmount", "TaxAmount", "TotalAmount", "Currency", "PaidAt"],
        [typeof(PaymentIntent)] = ["CreatedBy", "SubscriptionId", "BillingPeriodId", "Purpose", "Status", "BaseAmount", "TaxAmount", "TotalAmount", "Currency", "TargetPlanDefinitionId", "TargetCycle", "ExpectedPeriodStart", "ExpectedPeriodEnd", "SettledAt"],
        [typeof(PaymentAttempt)] = ["CreatedBy", "PaymentIntentId", "PaymentMethodId", "Status", "Amount", "Currency", "SafeFailureCode", "VerifiedAt", "SettledAt"],
        [typeof(PaymentMethod)] = ["Kind", "Status", "Provider", "RenewalMode"],
        [typeof(ScheduledSubscriptionChange)] = ["SubscriptionId", "Kind", "Status", "EffectiveAt", "TargetPlanDefinitionId", "TargetCycle"],
        [typeof(BillingInvoice)] = ["SubscriptionId", "BillingPeriodId", "PaymentIntentId", "Status", "Amount", "TaxAmount", "Currency", "PeriodStart", "PeriodEnd"],
    };

    public static (string Before, string After)? Capture(EntityEntry entry)
    {
        if (entry.Entity is Tenant && entry.State == EntityState.Modified &&
            new[] { "BillingEmail", "BillingTaxNumber", "Currency" }.Any(name => entry.Property(name).IsModified))
        {
            object Contact(bool original) => new
            {
                HasBillingContact = !string.IsNullOrWhiteSpace((string?)(original ? entry.Property("BillingEmail").OriginalValue : entry.Property("BillingEmail").CurrentValue)),
                HasTaxDetails = !string.IsNullOrWhiteSpace((string?)(original ? entry.Property("BillingTaxNumber").OriginalValue : entry.Property("BillingTaxNumber").CurrentValue)),
                BillingContactDigest = Digest((string?)(original ? entry.Property("BillingEmail").OriginalValue : entry.Property("BillingEmail").CurrentValue)),
                TaxDetailsDigest = Digest((string?)(original ? entry.Property("BillingTaxNumber").OriginalValue : entry.Property("BillingTaxNumber").CurrentValue)),
                Currency = original ? entry.Property("Currency").OriginalValue : entry.Property("Currency").CurrentValue,
                ChangedFields = new[] { "BillingEmail", "BillingTaxNumber", "Currency" }.Where(name => entry.Property(name).IsModified).ToArray(),
            };
            return (JsonSerializer.Serialize(Contact(true)), JsonSerializer.Serialize(Contact(false)));
        }
        if (!Fields.TryGetValue(entry.Metadata.ClrType, out var names)) return null;
        object Snapshot(bool original)
        {
            if (original && entry.State == EntityState.Added || !original && entry.State == EntityState.Deleted)
                return new Dictionary<string, object?>();
            return names.Where(name => entry.Metadata.FindProperty(name) is not null).ToDictionary(name => name, name =>
            {
                var property = entry.Property(name);
                var value = original ? property.OriginalValue : property.CurrentValue;
                return value is Enum state ? state.ToString() : value;
            });
        }
        return (JsonSerializer.Serialize(Snapshot(true)), JsonSerializer.Serialize(Snapshot(false)));
    }
    private static string? Digest(string? value) => value is null ? null :
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.Trim().ToUpperInvariant())));
}
