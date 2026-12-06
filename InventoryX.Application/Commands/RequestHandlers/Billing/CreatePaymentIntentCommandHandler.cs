using System.Security.Cryptography;
using System.Text;
using InventoryX.Application.Commands.Requests.Billing;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Options;
using InventoryX.Application.Repository;
using InventoryX.Application.Services;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Tenancy;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InventoryX.Application.Commands.RequestHandlers.Billing;

public sealed class CreatePaymentIntentCommandHandler(
    IAppDbContext context, ITenantContext tenantContext, IPaymentGateway gateway,
    IOptions<PaystackOptions> paystackOptions, IBillingSecretProtector secretProtector,
    IOptions<BillingRolloutOptions>? rollout = null)
    : IRequestHandler<CreatePaymentIntentCommand, CreatePaymentIntentDto>
{
    public async Task<CreatePaymentIntentDto> Handle(CreatePaymentIntentCommand request, CancellationToken cancellationToken)
    {
        if (tenantContext.TenantId is null || tenantContext.Role != "Owner")
            throw new UnauthorizedAccessException("Only the business owner can start a payment.");
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Length > 200)
            throw new ConflictException("A valid Idempotency-Key is required.");
        var methodKind = request.MethodKind.Trim().ToLowerInvariant();
        if (methodKind is not ("card" or "mobile_money"))
            throw new FluentValidation.ValidationException("Choose card or mobile_money.");
        if (methodKind == "mobile_money" &&
            (string.IsNullOrWhiteSpace(request.Provider) || string.IsNullOrWhiteSpace(request.PhoneNumber)))
            throw new FluentValidation.ValidationException("Mobile money requires provider and phone number.");
        var requestHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{request.QuoteId:N}|{methodKind}|{request.Provider}|{request.PhoneNumber}")));
        var replay = await ReplayAsync(request.IdempotencyKey, requestHash, cancellationToken);
        if (replay is not null) return replay;

        rollout?.Value.EnsureCollectionEnabled();
        var quote = await context.BillingQuotes.SingleOrDefaultAsync(q => q.Id == request.QuoteId, cancellationToken)
            ?? throw new NotFoundException("Quote not found.");
        if (quote.ExpiresAt <= DateTime.UtcNow || quote.Purpose is not (PaymentIntentPurpose.Initial or PaymentIntentPurpose.Recovery or PaymentIntentPurpose.Upgrade))
            throw new ConflictException("The quote has expired or is no longer valid.");
        var plan = await context.PlanDefinitions.SingleOrDefaultAsync(p => p.Id == quote.TargetPlanDefinitionId && p.IsActive,
            cancellationToken) ?? throw new ConflictException("The selected plan is no longer published.");
        var subscription = await context.Subscriptions.Include(s => s.Plan)
            .SingleAsync(s => s.Id == quote.SubscriptionId, cancellationToken);
        var now = DateTime.UtcNow;
        var prepaidRenewal = quote.Purpose == PaymentIntentPurpose.Upgrade
            ? await BillingCoverageReader.PrepaidRenewalAsync(context, subscription, now, cancellationToken)
            : null;
        if (quote.Purpose != PaymentIntentPurpose.Recovery)
        {
            var currentPlan = subscription.Plan ?? throw new ConflictException("Refresh billing before confirming this quote.");
            BillingQuotePolicy.Validate(subscription, currentPlan, plan, quote.TargetCycle, quote.Purpose, now);
            if (quote.PriceVersion != BillingQuotePolicy.SnapshotVersion(subscription, currentPlan, plan, quote.TargetCycle, quote.Purpose))
                throw new ConflictException("The quote no longer matches current prices or subscription state. Request a new quote.");
        }
        var quoteClaimKey = $"billing-quote:{quote.Id:N}";
        if (await context.BillingIdempotencyRecords.AnyAsync(r => r.Key == quoteClaimKey, cancellationToken))
        {
            replay = await ReplayAsync(request.IdempotencyKey, requestHash, cancellationToken);
            if (replay is not null) return replay;
            throw new ConflictException("This quote has already been confirmed. Check the existing payment status.");
        }
        var tenant = await context.Tenants.SingleAsync(t => t.Id == tenantContext.TenantId.Value, cancellationToken);
        if (string.IsNullOrWhiteSpace(tenant.BillingEmail))
            throw new FluentValidation.ValidationException("A billing email is required before payment.");
        if (quote.Purpose == PaymentIntentPurpose.Recovery)
        {
            var older = await context.BillingPeriods.Where(p => p.SubscriptionId == subscription.Id &&
                p.EndAt <= quote.EffectiveAt && p.Status != BillingPeriodStatus.Paid && p.Status != BillingPeriodStatus.Waived)
                .ToListAsync(cancellationToken);
            foreach (var old in older)
            {
                old.Waive(DateTime.UtcNow, "Locked periods are not collected on recovery.");
                var obsolete = await context.PaymentIntents.Where(i => i.BillingPeriodId == old.Id).ToListAsync(cancellationToken);
                foreach (var item in obsolete) item.Supersede();
            }
            await context.SaveChangesAsync(cancellationToken);
        }
        if (await context.PaymentIntents.AnyAsync(i => i.SubscriptionId == subscription.Id &&
            i.Status == PaymentIntentStatus.Pending, cancellationToken))
        {
            replay = await ReplayAsync(request.IdempotencyKey, requestHash, cancellationToken);
            if (replay is not null) return replay;
            throw new ConflictException("A payment is already pending; check its status before retrying.");
        }

        var start = quote.Purpose == PaymentIntentPurpose.Upgrade ? subscription.CurrentPeriodStart : quote.EffectiveAt;
        var upgradeEnd = prepaidRenewal?.StartAt ?? subscription.CurrentPeriodEnd;
        var end = quote.Purpose == PaymentIntentPurpose.Upgrade ? upgradeEnd : quote.NextRenewalAt;
        BillingPeriod period;
        if (quote.Purpose == PaymentIntentPurpose.Upgrade)
        {
            var existingPeriod = await context.BillingPeriods.SingleOrDefaultAsync(p => p.SubscriptionId == subscription.Id &&
                p.StartAt == subscription.CurrentPeriodStart && p.EndAt == upgradeEnd, cancellationToken);
            period = existingPeriod ?? new BillingPeriod
            {
                TenantId = subscription.TenantId,
                SubscriptionId = subscription.Id,
                StartAt = subscription.CurrentPeriodStart,
                EndAt = upgradeEnd,
                Cycle = subscription.BillingCycle,
                PlanDefinitionId = subscription.PlanDefinitionId,
                PriceVersion = $"existing:{subscription.PlanDefinitionId:N}",
                BaseAmount = currentPrice(subscription),
                TotalAmount = currentPrice(subscription),
                Currency = quote.Currency,
            };
            if (existingPeriod is null) { period.MarkPaid(DateTime.UtcNow); context.BillingPeriods.Add(period); }
        }
        else
        {
            var existingPeriod = quote.Purpose == PaymentIntentPurpose.Recovery
                ? await context.BillingPeriods.SingleOrDefaultAsync(p => p.SubscriptionId == subscription.Id &&
                    p.StartAt == start && p.Cycle == quote.TargetCycle, cancellationToken) : null;
            period = existingPeriod ?? new BillingPeriod
            {
                TenantId = subscription.TenantId,
                SubscriptionId = subscription.Id,
                StartAt = start,
                EndAt = end,
                Cycle = quote.TargetCycle,
                PlanDefinitionId = quote.TargetPlanDefinitionId,
                PriceVersion = quote.PriceVersion,
                BaseAmount = quote.BaseAmount,
                TaxAmount = quote.TaxAmount,
                TotalAmount = quote.TotalAmount,
                Currency = quote.Currency,
            };
            if (existingPeriod is null) context.BillingPeriods.Add(period);
            if (period.Status is BillingPeriodStatus.Paid or BillingPeriodStatus.Waived)
                throw new ConflictException("The billing period is no longer collectible.");
        }
        var intent = new PaymentIntent
        {
            TenantId = subscription.TenantId,
            SubscriptionId = subscription.Id,
            BillingPeriodId = period.Id,
            Purpose = quote.Purpose,
            TargetPlanDefinitionId = quote.TargetPlanDefinitionId,
            TargetCycle = quote.TargetCycle,
            BaseAmount = quote.BaseAmount,
            TaxAmount = quote.TaxAmount,
            TotalAmount = quote.TotalAmount,
            Currency = quote.Currency,
            QuoteExpiresAt = quote.ExpiresAt,
            ExpectedPeriodStart = start,
            ExpectedPeriodEnd = end,
            IdempotencyKey = request.IdempotencyKey,
            RequestHash = requestHash,
        };
        var attempt = new PaymentAttempt
        {
            TenantId = subscription.TenantId,
            PaymentIntentId = intent.Id,
            Reference = $"bill-{Guid.NewGuid():N}",
            Amount = quote.TotalAmount,
            Currency = quote.Currency,
            InitiatedAt = DateTime.UtcNow,
        };
        var savedCard = quote.Purpose == PaymentIntentPurpose.Recovery && methodKind == "card" && subscription.CurrentPaymentMethodId is { } savedMethodId
            ? await context.PaymentMethods.SingleOrDefaultAsync(m => m.Id == savedMethodId && m.Kind == PaymentMethodKind.Card &&
                m.Status == PaymentMethodStatus.Active && m.EncryptedAuthorizationCode != null, cancellationToken) : null;
        var useSavedMethod = quote.Purpose == PaymentIntentPurpose.Upgrade || savedCard is not null;
        var method = useSavedMethod
            ? (subscription.CurrentPaymentMethodId is { } currentMethodId
                ? await context.PaymentMethods.SingleOrDefaultAsync(m => m.Id == currentMethodId &&
                    m.Status == PaymentMethodStatus.Active, cancellationToken)
                : null)
            : new PaymentMethod
            {
                TenantId = subscription.TenantId,
                Kind = methodKind == "card" ? PaymentMethodKind.Card : PaymentMethodKind.MobileMoney,
                RenewalMode = methodKind == "card" ? PaymentRenewalMode.Automatic : PaymentRenewalMode.OwnerApproval,
                Provider = methodKind == "card" ? "paystack" : request.Provider!.Trim().ToLowerInvariant(),
                MaskedIdentifier = methodKind == "card" ? "Card awaiting verification" :
                    $"***{request.PhoneNumber![Math.Max(0, request.PhoneNumber!.Length - 4)..]}",
                EncryptedPhoneNumber = methodKind == "mobile_money"
                    ? secretProtector.Protect(subscription.TenantId, request.PhoneNumber!) : null,
            };
        if (method is null) throw new ConflictException("Add an active payment method before upgrading.");
        string? callbackUrl = null;
        if (methodKind == "card" && !useSavedMethod)
        {
            callbackUrl = paystackOptions.Value.CallbackUrl;
            if (!Uri.TryCreate(callbackUrl, UriKind.Absolute, out var callback) ||
                (callback.Scheme != Uri.UriSchemeHttps && !(callback.Scheme == Uri.UriSchemeHttp && callback.IsLoopback)) ||
                callback.AbsolutePath.TrimEnd('/') != "/settings/billing" ||
                !string.IsNullOrEmpty(callback.UserInfo))
                throw new FluentValidation.ValidationException(
                    "Paystack:CallbackUrl must be the absolute owner billing return URL.");
            callbackUrl = callback.AbsoluteUri;
        }
        attempt.PaymentMethodId = method.Id;
        subscription.UpdatedAt = DateTime.UtcNow;
        try { await BillingCollectionReservation.AcquireAsync(context, intent, cancellationToken); }
        catch (ConflictException)
        {
            context.DiscardChanges();
            replay = await ReplayAsync(request.IdempotencyKey, requestHash, cancellationToken);
            if (replay is not null) return replay;
            throw;
        }
        context.BillingIdempotencyRecords.Add(new BillingIdempotencyRecord
        {
            TenantId = subscription.TenantId,
            Key = quoteClaimKey,
            RequestHash = requestHash,
            ResponseJson = System.Text.Json.JsonSerializer.Serialize(new { intentId = intent.Id }),
            CompletedAt = DateTime.UtcNow,
        });
        context.PaymentIntents.Add(intent);
        if (!useSavedMethod) context.PaymentMethods.Add(method);
        context.PaymentAttempts.Add(attempt);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException error)
        {
            context.DiscardChanges();
            var winner = await context.PaymentIntents.AsNoTracking().SingleOrDefaultAsync(
                i => i.IdempotencyKey == request.IdempotencyKey, cancellationToken);
            if (winner is null)
            {
                if (await BillingCollectionReservation.IsHeldAsync(context, subscription.Id, cancellationToken))
                    throw new ConflictException("A payment was prepared concurrently. Check billing status before retrying.");
                if (await context.BillingIdempotencyRecords.AsNoTracking().AnyAsync(r => r.Key == quoteClaimKey, cancellationToken))
                    throw new ConflictException("This quote has already been confirmed. Check the existing payment status.");
                if (error is DbUpdateConcurrencyException)
                    throw new ConflictException("The subscription changed while preparing payment. Refresh billing before retrying.");
                throw;
            }
            if (winner.RequestHash != requestHash)
                throw new ConflictException("The Idempotency-Key was already used for another purchase.");
            var winnerAttempt = await context.PaymentAttempts.AsNoTracking().SingleAsync(
                a => a.PaymentIntentId == winner.Id, cancellationToken);
            return ToDto(winner.Id, winnerAttempt);
        }

        try
        {
            if (useSavedMethod)
            {
                var charged = await gateway.ChargeAsync(new PaymentChargeRequest(
                    tenant.BillingEmail, quote.TotalAmount, quote.Currency,
                    AuthorizationCode: method.Kind == PaymentMethodKind.Card && method.EncryptedAuthorizationCode is not null
                        ? secretProtector.Unprotect(subscription.TenantId, method.EncryptedAuthorizationCode) : null,
                    MobileMoneyProvider: method.Kind == PaymentMethodKind.MobileMoney ? method.Provider : null,
                    Msisdn: method.Kind == PaymentMethodKind.MobileMoney && method.EncryptedPhoneNumber is not null
                        ? secretProtector.Unprotect(subscription.TenantId, method.EncryptedPhoneNumber) : null,
                    Reference: attempt.Reference), cancellationToken);
                if (charged.Reference != attempt.Reference)
                    throw new InvalidOperationException("Paystack returned an unexpected payment reference.");
                attempt.ApprovalMessage = charged.DisplayText;
                if (charged.Status is "pay_offline" or "pending") attempt.Status = PaymentAttemptStatus.AwaitingApproval;
                else if (charged.Status == "failed") { attempt.MarkFailed(DateTime.UtcNow, "provider_failed"); intent.MarkFailed(); }
                else attempt.MarkUnknown();
            }
            else if (methodKind == "card")
            {
                var initialized = await gateway.InitializeAuthorizationAsync(new PaymentInitializationRequest(
                    tenant.BillingEmail, quote.TotalAmount, quote.Currency, "card", attempt.Reference,
                    callbackUrl), cancellationToken);
                if (initialized.Reference != attempt.Reference)
                    throw new InvalidOperationException("Paystack returned an unexpected payment reference.");
                attempt.AuthorizationUrl = initialized.AuthorizationUrl;
            }
            else
            {
                var charged = await gateway.ChargeAsync(new PaymentChargeRequest(
                    tenant.BillingEmail, quote.TotalAmount, quote.Currency,
                    MobileMoneyProvider: request.Provider, Msisdn: request.PhoneNumber,
                    Reference: attempt.Reference), cancellationToken);
                if (charged.Reference != attempt.Reference)
                    throw new InvalidOperationException("Paystack returned an unexpected payment reference.");
                attempt.ApprovalMessage = charged.DisplayText;
                if (charged.Status is "pay_offline" or "pending")
                    attempt.Status = PaymentAttemptStatus.AwaitingApproval;
                else if (charged.Status == "failed")
                {
                    attempt.MarkFailed(DateTime.UtcNow, "provider_failed");
                    intent.MarkFailed();
                    method.Invalidate();
                }
                else
                    attempt.MarkUnknown();
            }
            if (intent.Status == PaymentIntentStatus.Failed)
                await BillingCollectionReservation.ReleaseAsync(context, intent, cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            return ToDto(intent.Id, attempt);
        }
        catch
        {
            attempt.MarkUnknown();
            await context.SaveChangesAsync(cancellationToken);
            throw;
        }
    }

    private async Task<CreatePaymentIntentDto?> ReplayAsync(string key, string requestHash, CancellationToken cancellationToken)
    {
        var existing = await context.PaymentIntents.AsNoTracking().SingleOrDefaultAsync(i => i.IdempotencyKey == key, cancellationToken);
        if (existing is null) return null;
        if (existing.RequestHash != requestHash)
            throw new ConflictException("The Idempotency-Key was already used for another purchase.");
        var attempt = await context.PaymentAttempts.AsNoTracking().SingleAsync(a => a.PaymentIntentId == existing.Id, cancellationToken);
        return ToDto(existing.Id, attempt);
    }

    private static decimal currentPrice(Subscription subscription) => subscription.Plan is null
        ? 0m : subscription.BillingCycle == BillingCycle.Annual ? subscription.Plan.AnnualPrice : subscription.Plan.MonthlyPrice;

    private static CreatePaymentIntentDto ToDto(Guid intentId, PaymentAttempt attempt) =>
        new(intentId, attempt.Status switch
        {
            PaymentAttemptStatus.AwaitingApproval => "awaiting_approval",
            PaymentAttemptStatus.Failed => "failed",
            PaymentAttemptStatus.Succeeded => "succeeded",
            _ => "pending",
        },
            attempt.Status is PaymentAttemptStatus.Succeeded or PaymentAttemptStatus.Failed ? null : attempt.AuthorizationUrl,
            attempt.Status == PaymentAttemptStatus.AwaitingApproval ? attempt.ApprovalMessage : null,
            attempt.Status is PaymentAttemptStatus.Succeeded or PaymentAttemptStatus.Failed ? 0 : 5);
}
