using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InventoryX.Application.Commands.Requests.Billing;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Repository;
using InventoryX.Application.Services;
using InventoryX.Domain.Models.Tenancy;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Commands.RequestHandlers.Billing;

public sealed class StartRecoveryCommandHandler(
    IAppDbContext context, IRequestHandler<CreatePaymentIntentCommand, CreatePaymentIntentDto> paymentIntent)
    : IRequestHandler<StartRecoveryCommand, CreatePaymentIntentDto>
{
    public async Task<CreatePaymentIntentDto> Handle(StartRecoveryCommand request, CancellationToken cancellationToken)
    {
        var subscription = await context.Subscriptions.Include(s => s.Plan).SingleOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException("Subscription not found.");
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Length > 200)
            throw new ConflictException("A valid Idempotency-Key is required.");
        var actionKey = "__billing:recovery:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.IdempotencyKey)));
        var requestHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            kind = request.MethodKind.Trim().ToLowerInvariant(),
            request.Provider,
            request.PhoneNumber,
            request.ExpectedTotalAmount,
            request.ExpectedCurrency,
        }))));
        var claim = await context.BillingIdempotencyRecords.SingleOrDefaultAsync(r => r.Key == actionKey, cancellationToken);
        if (claim is not null && claim.RequestHash != requestHash)
            throw new ConflictException("The Idempotency-Key was already used for another recovery request.");
        var claimedQuoteId = claim is not null ? JsonSerializer.Deserialize<Guid>(claim.ResponseJson) : (Guid?)null;
        var quote = claimedQuoteId is not null
            ? await context.BillingQuotes.SingleAsync(q => q.Id == claimedQuoteId, cancellationToken)
            : await context.BillingQuotes.FirstOrDefaultAsync(q => q.SubscriptionId == subscription.Id &&
                q.PriceVersion == "recovery:" + request.IdempotencyKey, cancellationToken);
        var prepared = await context.PaymentIntents.AnyAsync(i => i.IdempotencyKey == request.IdempotencyKey, cancellationToken);
        if (prepared && quote is not null)
        {
            if (!MatchesPreview(request, quote)) throw new ConflictException("The same recovery payment has a different confirmed amount. Check its status.");
            return await StartAsync(request, quote, subscription.BillingAnchor, cancellationToken);
        }
        if (SubscriptionAccessPolicy.EffectiveStatus(subscription, DateTime.UtcNow) is not (SubscriptionStatus.ReadOnly or SubscriptionStatus.PastDue))
            throw new ConflictException("There is no outstanding recovery payment. A cancelled subscription requires a new plan quote.");
        var plan = subscription.Plan ?? throw new NotFoundException("Subscription plan not found.");
        var now = DateTime.UtcNow;
        var anchor = subscription.BillingAnchor == default ? subscription.CurrentPeriodStart : subscription.BillingAnchor;
        var bounds = BillingPeriodService.Containing(new DateTimeOffset(DateTime.SpecifyKind(anchor, DateTimeKind.Utc)),
            subscription.BillingCycle, new DateTimeOffset(now));
        var unpaid = await context.BillingPeriods.SingleOrDefaultAsync(p => p.SubscriptionId == subscription.Id &&
            p.StartAt == bounds.StartAt.UtcDateTime && p.Cycle == subscription.BillingCycle, cancellationToken);
        var amount = BillingQuotePolicy.Money(subscription.BillingCycle == BillingCycle.Annual ? plan.AnnualPrice : plan.MonthlyPrice);
        quote ??= new BillingQuote { TenantId = subscription.TenantId, SubscriptionId = subscription.Id };
        quote.TargetPlanDefinitionId = subscription.PlanDefinitionId;
        quote.TargetCycle = subscription.BillingCycle;
        quote.Purpose = PaymentIntentPurpose.Recovery;
        quote.PriceVersion = "recovery:" + request.IdempotencyKey;
        quote.BaseAmount = unpaid?.BaseAmount ?? amount;
        quote.TaxAmount = unpaid?.TaxAmount ?? 0;
        quote.TotalAmount = unpaid?.TotalAmount ?? amount;
        quote.Currency = unpaid?.Currency ?? "GHS";
        quote.EffectiveAt = bounds.StartAt.UtcDateTime;
        quote.NextRenewalAt = bounds.EndAt.UtcDateTime;
        quote.NextRenewalTotal = amount;
        quote.ExpiresAt = now.AddMinutes(15);
        if (quote.TotalAmount <= 0) throw new ConflictException("There is no payable recovery balance. Refresh billing or contact support.");
        if (!MatchesPreview(request, quote)) throw new RecoveryQuoteChangedException();
        if (claim is null)
        {
            claim = new BillingIdempotencyRecord
            {
                TenantId = subscription.TenantId,
                Key = actionKey,
                RequestHash = requestHash,
                ResponseJson = JsonSerializer.Serialize(quote.Id),
                CompletedAt = now
            };
            context.BillingIdempotencyRecords.Add(claim);
        }
        if (!await context.BillingQuotes.AnyAsync(q => q.Id == quote.Id, cancellationToken)) context.BillingQuotes.Add(quote);
        try { await context.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException)
        {
            context.DiscardChanges();
            var winner = await context.BillingIdempotencyRecords.AsNoTracking().SingleOrDefaultAsync(r => r.Key == actionKey, cancellationToken);
            if (winner is null) throw;
            if (winner.RequestHash != requestHash) throw new ConflictException("The Idempotency-Key was already used for another recovery request.");
            var quoteId = JsonSerializer.Deserialize<Guid>(winner.ResponseJson);
            quote = await context.BillingQuotes.SingleAsync(q => q.Id == quoteId, cancellationToken);
        }
        return await StartAsync(request, quote, anchor, cancellationToken);
    }

    private static bool MatchesPreview(StartRecoveryCommand request, BillingQuote quote) =>
        (request.ExpectedTotalAmount is null || request.ExpectedTotalAmount == quote.TotalAmount) &&
        (request.ExpectedCurrency is null || string.Equals(request.ExpectedCurrency, quote.Currency, StringComparison.OrdinalIgnoreCase));

    private async Task<CreatePaymentIntentDto> StartAsync(StartRecoveryCommand request, BillingQuote quote, DateTime anchor, CancellationToken cancellationToken)
    {
        var result = await paymentIntent.Handle(new CreatePaymentIntentCommand(quote.Id, request.MethodKind,
            request.Provider, request.PhoneNumber, request.IdempotencyKey), cancellationToken);
        return result with
        {
            Amount = quote.TotalAmount,
            Currency = quote.Currency,
            PeriodStart = quote.EffectiveAt,
            PeriodEnd = quote.NextRenewalAt,
            BillingAnchor = anchor,
            NextRenewalAt = quote.NextRenewalAt
        };
    }
}
