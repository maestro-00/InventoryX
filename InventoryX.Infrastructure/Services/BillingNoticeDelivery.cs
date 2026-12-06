using System.Security.Cryptography;
using System.Text;
using InventoryX.Domain.Models.Auditing;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.BackgroundJobs;
using InventoryX.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Infrastructure.Services;

/// <summary>Queues owner-only in-app notices and durable, deduplicated owner/contact email.</summary>
internal static class BillingNoticeDelivery
{
    public static async Task QueueAsync(AppDbContext context, Subscription subscription, string key,
        string title, string message, DateTime now, CancellationToken cancellationToken, bool includeBillingContact = true)
    {
        var owners = await context.Users.Where(u => u.TenantId == subscription.TenantId && u.IsOwner)
            .Select(u => new { u.Id, u.Email }).ToListAsync(cancellationToken);
        foreach (var owner in owners)
        {
            if (!context.Notifications.Local.Any(n => n.TenantId == subscription.TenantId && n.ConsolidationKey == key && n.UserId == owner.Id) &&
                !await context.Notifications.AnyAsync(n => n.ConsolidationKey == key && n.UserId == owner.Id, cancellationToken))
                context.Notifications.Add(new Notification
                {
                    TenantId = subscription.TenantId,
                    UserId = owner.Id,
                    Type = NotificationType.BillingFailure,
                    ConsolidationKey = key,
                    Title = title,
                    Message = message,
                    LastRaisedAt = now,
                    Severity = NotificationSeverity.Critical,
                    TargetKind = NotificationTargetKind.Billing,
                    TargetId = subscription.TenantId.ToString()
                });
        }
        var contact = await context.Tenants.Where(t => t.Id == subscription.TenantId).Select(t => t.BillingEmail).SingleAsync(cancellationToken);
        var recipients = owners.Select(u => u.Email).Concat(includeBillingContact ? new[] { contact } : Array.Empty<string?>()).Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var recipient in recipients)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(recipient.ToUpperInvariant())));
            var deliveryKey = $"{key}:{hash}";
            if (context.OutboxMessages.Local.Any(m => m.TenantId == subscription.TenantId && m.IdempotencyKey == deliveryKey) ||
                await context.OutboxMessages.AnyAsync(m => m.IdempotencyKey == deliveryKey, cancellationToken)) continue;
            context.OutboxMessages.Add(EmailOutbox.Html(subscription.TenantId, deliveryKey, recipient, title,
                System.Net.WebUtility.HtmlEncode(message), now));
        }
    }
}
