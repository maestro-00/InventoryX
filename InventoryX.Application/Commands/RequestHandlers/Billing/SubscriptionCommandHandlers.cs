using InventoryX.Application.Commands.Requests.Billing;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Queries.RequestHandlers.Billing;
using InventoryX.Application.Queries.Requests.Billing;
using InventoryX.Application.Repository;
using InventoryX.Application.Services;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Tenancy;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Commands.RequestHandlers.Billing;

internal static class SubscriptionCommands
{
    public static async Task<Subscription> CurrentAsync(IAppDbContext context, CancellationToken cancellationToken) =>
        await context.Subscriptions.Include(item => item.Plan).OrderByDescending(item => item.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken) ?? throw new NotFoundException("Subscription not found.");

    public static BillingSubscriptionDto ToDto(Subscription subscription)
    {
        var now = DateTime.UtcNow;
        return new(subscription.Id, subscription.Plan?.Name ?? string.Empty,
            SubscriptionAccessPolicy.EffectiveStatus(subscription, now).ToString(), subscription.BillingCycle.ToString(),
            subscription.CurrentPeriodStart, subscription.CurrentPeriodEnd, subscription.TrialEndsAt, subscription.GraceExpiresAt,
            subscription.CancelledAt, subscription.PurgeAt, [], null, null, null,
            SubscriptionAccessPolicy.CanPerformPaidMutations(subscription, now),
            SubscriptionAccessPolicy.WriteBlockReason(subscription, now));
    }
}

public sealed class UpgradeSubscriptionCommandHandler(IAppDbContext context,
    IRequestHandler<CreatePaymentIntentCommand, CreatePaymentIntentDto> payments)
    : IRequestHandler<UpgradeSubscriptionCommand, CreatePaymentIntentDto>
{
    public async Task<CreatePaymentIntentDto> Handle(UpgradeSubscriptionCommand request, CancellationToken cancellationToken)
    {
        var quote = await context.BillingQuotes.SingleOrDefaultAsync(q => q.Id == request.QuoteId, cancellationToken);
        if (quote is null || quote.Purpose != PaymentIntentPurpose.Upgrade)
            throw new ConflictException("Preview an upgrade quote before confirming payment.");
        return await payments.Handle(new CreatePaymentIntentCommand(request.QuoteId, "card",
            IdempotencyKey: request.IdempotencyKey), cancellationToken);
    }
}

public sealed class DowngradeSubscriptionCommandHandler(IAppDbContext context)
    : IRequestHandler<DowngradeSubscriptionCommand, BillingSubscriptionDto>
{
    public async Task<BillingSubscriptionDto> Handle(DowngradeSubscriptionCommand request, CancellationToken cancellationToken)
    {
        var quote = await context.BillingQuotes.SingleOrDefaultAsync(q => q.Id == request.QuoteId, cancellationToken);
        if (quote is null || quote.Purpose != PaymentIntentPurpose.Downgrade)
            throw new ConflictException("Preview a downgrade quote and its exceeded limits before confirming.");
        return await new ScheduleSubscriptionChangeCommandHandler(context).Handle(
            new ScheduleSubscriptionChangeCommand(request.QuoteId, request.AcknowledgeOverLimit), cancellationToken);
    }
}

public sealed class CancelSubscriptionCommandHandler(IAppDbContext context) : IRequestHandler<CancelSubscriptionCommand, BillingSubscriptionDto>
{
    public async Task<BillingSubscriptionDto> Handle(CancelSubscriptionCommand request, CancellationToken cancellationToken)
    {
        var subscription = await SubscriptionCommands.CurrentAsync(context, cancellationToken);
        var currentChange = await context.ScheduledSubscriptionChanges.SingleOrDefaultAsync(change =>
            change.SubscriptionId == subscription.Id && change.Status == ScheduledChangeStatus.Scheduled,
            cancellationToken);
        currentChange?.Reverse();
        context.ScheduledSubscriptionChanges.Add(new ScheduledSubscriptionChange
        {
            TenantId = subscription.TenantId,
            SubscriptionId = subscription.Id,
            Kind = ScheduledChangeKind.Cancel,
            EffectiveAt = subscription.CurrentPeriodEnd,
        });
        subscription.PendingPlanDefinitionId = null;
        SubscriptionStateMachine.CancelAtPeriodEnd(subscription, DateTime.UtcNow);
        await context.SaveChangesAsync(cancellationToken);
        return SubscriptionCommands.ToDto(subscription);
    }
}

public sealed class ReactivateSubscriptionCommandHandler(IAppDbContext context) : IRequestHandler<ReactivateSubscriptionCommand, BillingSubscriptionDto>
{
    public async Task<BillingSubscriptionDto> Handle(ReactivateSubscriptionCommand request, CancellationToken cancellationToken)
    {
        var subscription = await SubscriptionCommands.CurrentAsync(context, cancellationToken);
        var cancellation = await context.ScheduledSubscriptionChanges.SingleOrDefaultAsync(change =>
            change.SubscriptionId == subscription.Id && change.Status == ScheduledChangeStatus.Scheduled &&
            change.Kind == ScheduledChangeKind.Cancel, cancellationToken);
        if (cancellation is null || cancellation.EffectiveAt <= DateTime.UtcNow ||
            subscription.CurrentPeriodEnd <= DateTime.UtcNow ||
            subscription.Status is SubscriptionStatus.Cancelled or SubscriptionStatus.PurgePending)
            throw new ConflictException("Paid access has ended. Request an initial payment quote to reactivate.");
        cancellation.Reverse();
        try { SubscriptionStateMachine.Reactivate(subscription, DateTime.UtcNow); }
        catch (InvalidOperationException exception) { throw new ConflictException(exception.Message); }
        await context.SaveChangesAsync(cancellationToken);
        return SubscriptionCommands.ToDto(subscription);
    }
}

public sealed class ScheduleSubscriptionChangeCommandHandler(IAppDbContext context)
    : IRequestHandler<ScheduleSubscriptionChangeCommand, BillingSubscriptionDto>
{
    public async Task<BillingSubscriptionDto> Handle(ScheduleSubscriptionChangeCommand request, CancellationToken cancellationToken)
    {
        var subscription = await SubscriptionCommands.CurrentAsync(context, cancellationToken);
        var quote = await context.BillingQuotes.SingleOrDefaultAsync(q => q.Id == request.QuoteId, cancellationToken)
            ?? throw new NotFoundException("Change quote not found.");
        if (quote.ExpiresAt <= DateTime.UtcNow || quote.Purpose is not (PaymentIntentPurpose.Downgrade or PaymentIntentPurpose.CycleSwitch))
            throw new ConflictException("The change quote has expired or is not schedulable.");
        if (quote.SubscriptionId != subscription.Id) throw new UnauthorizedAccessException("The quote belongs to another subscription.");
        if (quote.RequiresAcknowledgement && !request.AcknowledgeExceededLimits)
            throw new ConflictException("The selected plan exceeds current usage; acknowledge the listed limits before scheduling.");
        var target = await context.PlanDefinitions.SingleOrDefaultAsync(p => p.Id == quote.TargetPlanDefinitionId && p.IsActive, cancellationToken)
            ?? throw new ConflictException("The target plan is no longer published. Request a new quote.");
        var current = subscription.Plan ?? throw new NotFoundException("Subscription plan not found.");
        BillingQuotePolicy.Validate(subscription, current, target, quote.TargetCycle, quote.Purpose, DateTime.UtcNow);
        if (quote.PriceVersion != BillingQuotePolicy.SnapshotVersion(subscription, current, target, quote.TargetCycle, quote.Purpose))
            throw new ConflictException("This quote is stale. Request a new change quote.");
        if (quote.Purpose == PaymentIntentPurpose.Downgrade)
        {
            var exceeded = await BillingQuotePolicy.ExceededLimitsAsync(context, subscription.TenantId, target, cancellationToken);
            var previewed = System.Text.Json.JsonSerializer.Deserialize<List<string>>(quote.ExceededLimits) ?? [];
            if (exceeded.Except(previewed).Any())
                throw new ConflictException("Usage changed. Request a new quote to review every exceeded limit.");
            if (exceeded.Count > 0 && !request.AcknowledgeExceededLimits)
                throw new ConflictException("Acknowledge every exceeded limit before confirming this downgrade.");
        }
        var claimKey = $"billing-quote:{quote.Id:N}";
        if (await context.BillingIdempotencyRecords.AnyAsync(r => r.Key == claimKey, cancellationToken))
            throw new ConflictException("This quote has already been confirmed. Refresh billing to see the scheduled change.");
        context.BillingIdempotencyRecords.Add(new BillingIdempotencyRecord
        {
            TenantId = subscription.TenantId,
            Key = claimKey,
            RequestHash = quote.PriceVersion[3..],
            ResponseJson = "{}",
            CompletedAt = DateTime.UtcNow
        });
        var pending = await context.ScheduledSubscriptionChanges.SingleOrDefaultAsync(c => c.SubscriptionId == subscription.Id && c.Status == ScheduledChangeStatus.Scheduled, cancellationToken);
        pending?.Reverse();
        context.ScheduledSubscriptionChanges.Add(new ScheduledSubscriptionChange
        {
            TenantId = subscription.TenantId,
            SubscriptionId = subscription.Id,
            Kind = quote.Purpose == PaymentIntentPurpose.Downgrade ? ScheduledChangeKind.Downgrade : ScheduledChangeKind.CycleSwitch,
            TargetPlanDefinitionId = quote.TargetPlanDefinitionId,
            TargetCycle = quote.TargetCycle,
            QuotedNextPeriodAmount = quote.NextRenewalTotal,
            EffectiveAt = subscription.CurrentPeriodEnd,
            ExceededLimitsJson = quote.ExceededLimits,
            AcknowledgedAt = quote.RequiresAcknowledgement ? DateTime.UtcNow : null,
        });
        if (quote.Purpose == PaymentIntentPurpose.Downgrade) subscription.PendingPlanDefinitionId = quote.TargetPlanDefinitionId;
        try { await context.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException) { throw new ConflictException("This change was confirmed concurrently. Refresh billing before retrying."); }
        return await new GetCurrentBillingSubscriptionQueryHandler(context).Handle(new GetCurrentBillingSubscriptionQuery(), cancellationToken);
    }
}

public sealed class ReverseSubscriptionChangeCommandHandler(IAppDbContext context)
    : IRequestHandler<ReverseSubscriptionChangeCommand, BillingSubscriptionDto>
{
    public async Task<BillingSubscriptionDto> Handle(ReverseSubscriptionChangeCommand request, CancellationToken cancellationToken)
    {
        var subscription = await SubscriptionCommands.CurrentAsync(context, cancellationToken);
        var change = await context.ScheduledSubscriptionChanges.SingleOrDefaultAsync(c => c.SubscriptionId == subscription.Id && c.Status == ScheduledChangeStatus.Scheduled && (request.ChangeId == null || c.Id == request.ChangeId), cancellationToken)
            ?? throw new NotFoundException("No pending subscription change found.");
        if (change.EffectiveAt <= DateTime.UtcNow) throw new ConflictException("The subscription change is already effective.");
        change.Reverse();
        if (change.Kind == ScheduledChangeKind.Cancel) subscription.CancelledAt = null;
        if (change.Kind == ScheduledChangeKind.Downgrade) subscription.PendingPlanDefinitionId = null;
        await context.SaveChangesAsync(cancellationToken);
        return SubscriptionCommands.ToDto(subscription);
    }
}
