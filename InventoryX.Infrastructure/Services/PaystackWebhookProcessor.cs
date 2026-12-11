using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InventoryX.Application.Options;
using InventoryX.Application.Services;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InventoryX.Infrastructure.Services;

public sealed record PaystackWebhookResult(bool AlreadyProcessed, string EventType, string? Reference);

/// <summary>Verifies Paystack callbacks and applies charge events exactly once.</summary>
public sealed class PaystackWebhookProcessor(
    AppDbContext context, IOptions<PaystackOptions> options, IBillingInvoiceService invoiceService,
    IPaymentGateway? gateway = null, ITenantContext? tenantContext = null,
    IBillingSettlementService? settlement = null)
{
    private readonly string _secretKey = options.Value.SecretKey;
    private readonly PaystackOptions _options = options.Value;

    public PaystackSignatureMode? VerifySignature(byte[] payload, string? signingHeader, string? legacyHeader)
    {
        if (!string.IsNullOrWhiteSpace(signingHeader))
        {
            if (string.IsNullOrWhiteSpace(_options.WebhookSigningSecret)) return null;
            long? timestamp = null;
            var signatures = new List<string>();
            foreach (var part in signingHeader.Split(','))
            {
                var pair = part.Trim().Split('=', 2);
                if (pair.Length != 2) continue;
                if (pair[0] == "t")
                {
                    if (timestamp is not null || !long.TryParse(pair[1], out var seconds)) return null;
                    timestamp = seconds;
                }
                else if (pair[0] == "v1")
                {
                    var signature = pair[1].Split(':', 2);
                    if (signature.Length == 2 && signature[0].StartsWith("whk_", StringComparison.Ordinal))
                        signatures.Add(signature[1]);
                }
            }
            if (timestamp is null || Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - timestamp.Value) > 300)
                return null;
            var prefix = Encoding.ASCII.GetBytes($"{timestamp}.");
            var signedBytes = new byte[prefix.Length + payload.Length];
            prefix.CopyTo(signedBytes, 0);
            payload.CopyTo(signedBytes, prefix.Length);
            var expected = HMACSHA512.HashData(Encoding.UTF8.GetBytes(_options.WebhookSigningSecret), signedBytes);
            foreach (var signature in signatures)
            {
                if (signature.Length != 128) continue;
                try
                {
                    if (CryptographicOperations.FixedTimeEquals(expected, Convert.FromHexString(signature)))
                        return PaystackSignatureMode.SigningSecret;
                }
                catch (FormatException) { }
            }
            return null;
        }

        return _options.AcceptLegacyWebhookSignature &&
               VerifySignature(Encoding.UTF8.GetString(payload), legacyHeader)
            ? PaystackSignatureMode.LegacySecret : null;
    }

    public bool VerifySignature(string payload, string? signature)
    {
        if (string.IsNullOrWhiteSpace(_secretKey) || string.IsNullOrWhiteSpace(signature)) return false;
        var expected = HMACSHA512.HashData(Encoding.UTF8.GetBytes(_secretKey), Encoding.UTF8.GetBytes(payload));
        try
        {
            var supplied = Convert.FromHexString(signature);
            return CryptographicOperations.FixedTimeEquals(expected, supplied);
        }
        catch (FormatException) { return false; }
    }

    /// <summary>Writes a signed delivery durably without calling Paystack.</summary>
    public async Task<PaystackWebhookResult> EnqueueAsync(string payload,
        PaystackSignatureMode signatureMode, CancellationToken cancellationToken = default)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        var eventType = GetRequiredString(root, "event");
        BillingMetrics.WebhooksReceived.Add(1,
            new KeyValuePair<string, object?>("event", eventType));
        var data = root.TryGetProperty("data", out var parsedData) ? parsedData : default;
        var reference = GetOptionalString(data, "reference");
        var payloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        var eventId = GetOptionalIdentifier(root, "id") ?? GetOptionalIdentifier(data, "id")
            ?? $"{eventType}:{payloadHash}";

        var existingInbox = await context.PaystackEventInbox.IgnoreQueryFilters()
            .SingleOrDefaultAsync(item => item.ProviderEventId == eventId, cancellationToken);
        if (existingInbox is not null)
        {
            BillingMetrics.WebhookDuplicates.Add(1);
            return new PaystackWebhookResult(true, eventType, reference);
        }

        var attempt = string.IsNullOrWhiteSpace(reference) ? null :
            await context.PaymentAttempts.IgnoreQueryFilters()
                .SingleOrDefaultAsync(item => item.Reference == reference, cancellationToken);
        var inbox = new PaystackEventInbox
        {
            TenantId = attempt?.TenantId,
            ProviderEventId = eventId,
            PayloadHash = payloadHash,
            // Reconciliation uses provider verification and the safe columns below.
            // Keep a digest of the signed bytes, never their reusable authorization or customer fields.
            Payload = JsonSerializer.Serialize(new
            {
                @event = eventType,
                data = new { id = GetOptionalIdentifier(data, "id"), reference }
            }),
            Reference = reference,
            EventType = eventType,
            ReceivedAt = DateTime.UtcNow,
            SignatureMode = signatureMode,
        };
        context.PaystackEventInbox.Add(inbox);
        await context.SaveChangesAsync(cancellationToken);
        return new PaystackWebhookResult(false, eventType, reference);
    }

    /// <summary>Processes durable deliveries; unresolved references stay in the inbox.</summary>
    public async Task ReconcilePendingAsync(CancellationToken cancellationToken = default)
    {
        if (gateway is null || tenantContext is null || settlement is null) return;
        var pending = await context.PaystackEventInbox.IgnoreQueryFilters()
            .Where(item => item.Status == PaystackEventStatus.Received && item.Reference != null &&
                context.PaymentAttempts.IgnoreQueryFilters().Any(attempt => attempt.Reference == item.Reference))
            .OrderBy(item => item.ReceivedAt).Take(50).ToListAsync(cancellationToken);
        foreach (var pendingInbox in pending)
        {
            try { await ReconcileInboxItemAsync(pendingInbox.Id, pendingInbox.TenantId, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                // Settlement may have rolled back while leaving modified tracked entities. Never save those mutations.
                context.ChangeTracker.Clear();
                var retry = await context.PaystackEventInbox.IgnoreQueryFilters().SingleOrDefaultAsync(i => i.Id == pendingInbox.Id, cancellationToken);
                if (retry is null || retry.Status != PaystackEventStatus.Received) continue;
                tenantContext.TenantId = retry.TenantId;
                retry.SafeErrorSummary = error is DbUpdateConcurrencyException
                    ? "Concurrent billing update; verification will be retried."
                    : "Settlement unavailable; verification will be retried.";
                await context.SaveChangesAsync(cancellationToken);
            }
        }
        await ReconcileUnconfirmedAttemptsAsync(cancellationToken);
    }

    private async Task ReconcileInboxItemAsync(Guid inboxId, Guid? pendingTenantId, CancellationToken cancellationToken)
    {
        if (gateway is null || tenantContext is null || settlement is null) return;
        if (tenantContext.TenantId != pendingTenantId) context.ChangeTracker.Clear();
        var inbox = await context.PaystackEventInbox.IgnoreQueryFilters().SingleOrDefaultAsync(i => i.Id == inboxId, cancellationToken);
        if (inbox is null || inbox.Status != PaystackEventStatus.Received || string.IsNullOrWhiteSpace(inbox.Reference)) return;
        var attempt = await context.PaymentAttempts.IgnoreQueryFilters()
            .SingleOrDefaultAsync(item => item.Reference == inbox.Reference, cancellationToken);
        if (attempt is null) return;
        inbox.TenantId = attempt.TenantId;
        tenantContext.TenantId = attempt.TenantId;
        var intent = await context.PaymentIntents.SingleAsync(i => i.Id == attempt.PaymentIntentId, cancellationToken);
        var waived = intent.BillingPeriodId is { } periodId && await context.BillingPeriods.AnyAsync(
            p => p.Id == periodId && p.Status == BillingPeriodStatus.Waived, cancellationToken);
        if (intent.Status is PaymentIntentStatus.Cancelled or PaymentIntentStatus.Superseded || waived)
        {
            inbox.Status = PaystackEventStatus.Failed;
            inbox.ProcessedAt = DateTime.UtcNow;
            inbox.SafeErrorSummary = "Payment intent no longer collectible; review the retained ledger reference.";
            await context.SaveChangesAsync(cancellationToken);
            return;
        }
        if (inbox.EventType is not ("charge.success" or "charge.failed"))
        {
            inbox.Status = PaystackEventStatus.Processed;
            inbox.ProcessedAt = DateTime.UtcNow;
            await context.SaveChangesAsync(cancellationToken);
            return;
        }

        PaymentVerificationResult verification;
        try { verification = await gateway.VerifyAsync(attempt.Reference, cancellationToken); }
        catch
        {
            inbox.SafeErrorSummary = "Provider verification unavailable.";
            await context.SaveChangesAsync(cancellationToken);
            return;
        }
        if (verification.Reference == attempt.Reference &&
            verification.Amount == attempt.Amount &&
            string.Equals(verification.Currency, attempt.Currency, StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(verification.Status, "success", StringComparison.OrdinalIgnoreCase))
            {
                await settlement.SettleAsync(attempt.Reference, verification.Amount, verification.Currency,
                    verification.PaidAt ?? DateTime.UtcNow, cancellationToken, verification.AuthorizationCode,
                    verification.CardBrand, verification.CardLast4,
                    verification.CardExpiryMonth, verification.CardExpiryYear);
                inbox.Status = PaystackEventStatus.Processed;
                inbox.ProcessedAt = DateTime.UtcNow;
            }
            else if (string.Equals(verification.Status, "failed", StringComparison.OrdinalIgnoreCase))
            {
                await BillingPaymentFailure.ApplyAsync(context, attempt, DateTime.UtcNow, cancellationToken);
                inbox.Status = PaystackEventStatus.Processed;
                inbox.ProcessedAt = DateTime.UtcNow;
            }
            await context.SaveChangesAsync(cancellationToken);
        }
        else
        {
            BillingMetrics.WebhookMismatches.Add(1);
            inbox.Status = PaystackEventStatus.Failed;
            inbox.SafeErrorSummary = "Provider verification mismatch.";
            await context.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>Polls unresolved attempts even when the provider webhook is delayed or lost.</summary>
    private async Task ReconcileUnconfirmedAttemptsAsync(CancellationToken cancellationToken)
    {
        if (gateway is null || tenantContext is null || settlement is null) return;
        var before = DateTime.UtcNow.AddSeconds(-30);
        var ids = await context.PaymentAttempts.IgnoreQueryFilters().AsNoTracking()
            .Where(a => (a.Status == PaymentAttemptStatus.Created || a.Status == PaymentAttemptStatus.Unknown ||
                a.Status == PaymentAttemptStatus.AwaitingApproval) && a.InitiatedAt <= before &&
                (a.UpdatedAt == null || a.UpdatedAt <= before) &&
                context.PaymentIntents.IgnoreQueryFilters().Any(i => i.Id == a.PaymentIntentId &&
                    i.Status == PaymentIntentStatus.Pending &&
                    (i.BillingPeriodId == null || context.BillingPeriods.IgnoreQueryFilters().Any(p =>
                        p.Id == i.BillingPeriodId && p.Status != BillingPeriodStatus.Waived))) &&
                !context.PaystackEventInbox.IgnoreQueryFilters().Any(i => i.Reference == a.Reference && i.Status == PaystackEventStatus.Received))
            .OrderBy(a => a.UpdatedAt ?? a.InitiatedAt).Select(a => a.Id).Take(50).ToListAsync(cancellationToken);
        foreach (var id in ids)
        {
            var attemptTenant = await context.PaymentAttempts.IgnoreQueryFilters().Where(a => a.Id == id)
                .Select(a => (Guid?)a.TenantId).SingleOrDefaultAsync(cancellationToken);
            if (attemptTenant is null) continue;
            if (tenantContext.TenantId != attemptTenant) context.ChangeTracker.Clear();
            var attempt = await context.PaymentAttempts.IgnoreQueryFilters().SingleOrDefaultAsync(a => a.Id == id, cancellationToken);
            if (attempt is null) continue;
            tenantContext.TenantId = attempt.TenantId;
            // Persist a retry interval without creating a new collection or changing the provider reference.
            attempt.UpdatedAt = DateTime.UtcNow;
            try
            {
                var verified = await gateway.VerifyAsync(attempt.Reference, cancellationToken);
                if (verified.Reference == attempt.Reference && verified.Amount == attempt.Amount &&
                    string.Equals(verified.Currency, attempt.Currency, StringComparison.OrdinalIgnoreCase))
                {
                    if (verified.Status.Equals("success", StringComparison.OrdinalIgnoreCase))
                        await settlement.SettleAsync(attempt.Reference, verified.Amount, verified.Currency,
                            verified.PaidAt ?? DateTime.UtcNow, cancellationToken, verified.AuthorizationCode,
                            verified.CardBrand, verified.CardLast4, verified.CardExpiryMonth, verified.CardExpiryYear);
                    else if (verified.Status.Equals("failed", StringComparison.OrdinalIgnoreCase))
                        await BillingPaymentFailure.ApplyAsync(context, attempt, DateTime.UtcNow, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (DbUpdateConcurrencyException) { context.ChangeTracker.Clear(); continue; }
            catch
            {
                // A failed settlement must not leak in-memory financial changes into this retry save.
                context.ChangeTracker.Clear();
                var retry = await context.PaymentAttempts.SingleOrDefaultAsync(a => a.Id == id, cancellationToken);
                if (retry is null) continue;
                retry.UpdatedAt = DateTime.UtcNow;
                retry.MarkUnknown();
            }
            await context.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>Compatibility entry point for focused settlement tests.</summary>
    public async Task<PaystackWebhookResult> ProcessAsync(string payload, CancellationToken cancellationToken = default,
        PaystackSignatureMode signatureMode = PaystackSignatureMode.LegacySecret)
    {
        var result = await EnqueueAsync(payload, signatureMode, cancellationToken);
        if (!result.AlreadyProcessed) await ReconcilePendingAsync(cancellationToken);
        return result;
    }

    private static string GetRequiredString(JsonElement element, string property) =>
        GetOptionalString(element, property) ?? throw new InvalidOperationException($"Paystack webhook has no {property}.");

    private static string? GetOptionalString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static string? GetOptionalIdentifier(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? value.ToString() : null;

}
