using InventoryX.Application.Options;
using InventoryX.Application.Services;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.Data;
using InventoryX.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace InventoryX.Infrastructure.BackgroundJobs;

/// <summary>Drives subscription time transitions and records retry/purge work in the durable outbox.</summary>
public sealed class BillingWorker(IServiceScopeFactory scopeFactory, ILogger<BillingWorker> logger, TimeProvider? clock = null) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await ProcessAsync(stoppingToken); }
            catch (Exception exception) { logger.LogError(exception, "Billing worker iteration failed."); }
            await Task.Delay(Interval, stoppingToken);
        }
    }

    internal async Task ProcessAsync(CancellationToken cancellationToken)
    {
        using var discovery = scopeFactory.CreateScope();
        var discoveryContext = discovery.ServiceProvider.GetRequiredService<AppDbContext>();
        var targets = await discoveryContext.Subscriptions.IgnoreQueryFilters().AsNoTracking()
            .Select(s => new { s.Id, s.TenantId }).ToListAsync(cancellationToken);
        foreach (var target in targets)
        {
            try { await ProcessSubscriptionAsync(target.Id, target.TenantId, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception error) { logger.LogError(error, "Billing subscription transition failed; remaining businesses will still be processed."); }
        }
    }

    private async Task ProcessSubscriptionAsync(Guid subscriptionId, Guid tenantId, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tenantContext = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        tenantContext.TenantId = tenantId;
        var subscription = await context.Subscriptions.Include(s => s.Plan).SingleOrDefaultAsync(s => s.Id == subscriptionId, cancellationToken);
        if (subscription is null) return;
        var gateway = scope.ServiceProvider.GetRequiredService<IPaymentGateway>();
        var protector = scope.ServiceProvider.GetRequiredService<IBillingSecretProtector>();
        var settlement = scope.ServiceProvider.GetRequiredService<IBillingSettlementService>();
        var rollout = scope.ServiceProvider.GetService<IOptions<BillingRolloutOptions>>()?.Value ?? new BillingRolloutOptions();
        var renewalsEnabled = rollout.EnableCollection && rollout.EnableRenewals;
        var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        var prepaid = await context.BillingPeriods.Where(period => period.SubscriptionId == subscription.Id &&
                period.Status == BillingPeriodStatus.Paid && period.StartAt <= now && period.EndAt > now &&
                period.StartAt > subscription.CurrentPeriodStart && period.EndAt >= subscription.CurrentPeriodEnd &&
                context.PaymentIntents.Any(intent => intent.BillingPeriodId == period.Id &&
                    intent.Purpose == PaymentIntentPurpose.Renewal && intent.Status == PaymentIntentStatus.Succeeded))
            .OrderByDescending(period => period.StartAt).FirstOrDefaultAsync(cancellationToken);
        if (prepaid is not null && SubscriptionStateMachine.ApplyPaidRenewalAtBoundary(subscription, prepaid, now))
            subscription.Plan = await context.PlanDefinitions.SingleAsync(plan => plan.Id == prepaid.PlanDefinitionId, cancellationToken);
        var freePlan = await context.PlanDefinitions.FirstOrDefaultAsync(item => item.Tier == PlanTier.Free, cancellationToken);
        var scheduledChange = await context.ScheduledSubscriptionChanges.IgnoreQueryFilters()
            .SingleOrDefaultAsync(change => change.SubscriptionId == subscription.Id &&
                change.Status == ScheduledChangeStatus.Scheduled, cancellationToken);
        if (scheduledChange is not null && scheduledChange.EffectiveAt <= now)
        {
            if (scheduledChange.Kind == ScheduledChangeKind.Cancel)
            {
                scheduledChange.Apply();
                subscription.Status = SubscriptionStatus.Cancelled;
                SubscriptionStateMachine.StartPurgeClock(subscription, now);
                await context.SaveChangesAsync(cancellationToken);
                return;
            }
            if (scheduledChange.TargetPlanDefinitionId is { } targetPlanId)
            {
                subscription.PlanDefinitionId = targetPlanId;
                subscription.PendingPlanDefinitionId = null;
                subscription.Plan = await context.PlanDefinitions.SingleAsync(plan => plan.Id == targetPlanId, cancellationToken);
            }
            if (scheduledChange.TargetCycle is { } targetCycle)
            {
                if (targetCycle != subscription.BillingCycle)
                    subscription.BillingAnchor = scheduledChange.EffectiveAt;
                subscription.BillingCycle = targetCycle;
            }
            scheduledChange.Apply();
        }
        if (subscription.CancelledAt <= now)
        {
            SubscriptionStateMachine.StartPurgeClock(subscription, now);
            await BillingRetentionPolicy.ProcessAsync(context, subscription, now, cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            return;
        }
        if (subscription.Status == SubscriptionStatus.Trialing && freePlan is not null)
            SubscriptionStateMachine.ExpireTrialToFree(subscription, freePlan.Id, now);
        if (subscription.Status == SubscriptionStatus.Active && subscription.CancelledAt is null
            && subscription.PlanDefinitionId == freePlan?.Id)
        {
            await context.SaveChangesAsync(cancellationToken);
            return;
        }
        if (subscription.Status == SubscriptionStatus.PastDue)
        {
            if (subscription.GraceExpiresAt <= now)
            {
                SubscriptionStateMachine.ExhaustGrace(subscription, now);
                BillingMetrics.GraceLocks.Add(1, new KeyValuePair<string, object?>("state", "readonly"));
                await BillingNoticeDelivery.QueueAsync(context, subscription,
                    $"billing:locked:{subscription.Id:N}:{subscription.GraceExpiresAt:O}", "Paid actions locked",
                    await BillingMessageAsync(context, subscription, "The payment deadline has passed. Viewing and export remain available.", cancellationToken), now, cancellationToken);
            }
            else if (renewalsEnabled && (subscription.LastChargeAttemptAt is null || subscription.LastChargeAttemptAt <= now.AddDays(-1)))
                await RetryChargeAsync(context, gateway, protector, settlement, subscription, now, cancellationToken);
        }
        if (subscription.Status == SubscriptionStatus.PastDue && subscription.GraceExpiresAt is not null &&
            subscription.GraceExpiresAt <= now.AddDays(1))
            await BillingNoticeDelivery.QueueAsync(context, subscription,
                $"billing:lock-warning:{subscription.Id:N}:{subscription.GraceExpiresAt:O}", "Billing grace period ending",
                await BillingMessageAsync(context, subscription, "Paid actions lock at the deadline.", cancellationToken), now, cancellationToken);
        if (renewalsEnabled && subscription.Status == SubscriptionStatus.Active && subscription.CancelledAt is null && subscription.CurrentPeriodEnd <= now)
            await RetryChargeAsync(context, gateway, protector, settlement, subscription, now, cancellationToken);
        else if (renewalsEnabled && subscription.Status == SubscriptionStatus.Active && subscription.CancelledAt is null &&
            subscription.CurrentPeriodEnd > now && subscription.CurrentPeriodEnd <= now.AddDays(1) &&
            subscription.CurrentPaymentMethodId is not null &&
            await context.PaymentMethods.IgnoreQueryFilters().AnyAsync(method =>
                method.Id == subscription.CurrentPaymentMethodId &&
                method.Kind == PaymentMethodKind.MobileMoney && method.Status == PaymentMethodStatus.Active,
                cancellationToken))
            await RetryChargeAsync(context, gateway, protector, settlement, subscription, now, cancellationToken);
        else if (subscription.CancelledAt <= now && subscription.Status != SubscriptionStatus.PurgePending)
        {
            subscription.Status = SubscriptionStatus.Cancelled;
            SubscriptionStateMachine.StartPurgeClock(subscription, now);
        }

        if (subscription.Status == SubscriptionStatus.PastDue)
            await BillingNoticeDelivery.QueueAsync(context, subscription,
                $"billing:failure:{subscription.Id:N}:{subscription.GraceExpiresAt:O}", "Payment recovery required",
                await BillingMessageAsync(context, subscription, "Payment remains unpaid. Daily retry or owner approval may be required.", cancellationToken), now, cancellationToken);

        await BillingRetentionPolicy.ProcessAsync(context, subscription, now, cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
    }

    private static async Task RetryChargeAsync(AppDbContext context, IPaymentGateway gateway,
        IBillingSecretProtector protector, IBillingSettlementService settlement,
        Subscription subscription, DateTime now, CancellationToken cancellationToken)
    {
        var wasPastDue = subscription.Status == SubscriptionStatus.PastDue;
        var tenant = await context.Tenants.SingleAsync(item => item.Id == subscription.TenantId, cancellationToken);
        var method = subscription.CurrentPaymentMethodId is { } methodId
            ? await context.PaymentMethods.IgnoreQueryFilters().SingleOrDefaultAsync(item =>
                item.Id == methodId && item.TenantId == subscription.TenantId &&
                item.Status == PaymentMethodStatus.Active, cancellationToken) : null;
        if (method is null || string.IsNullOrWhiteSpace(tenant.BillingEmail))
        {
            if (subscription.CurrentPeriodEnd <= now)
            {
                SubscriptionStateMachine.RecordChargeFailure(subscription, subscription.CurrentPeriodEnd);
                subscription.LastChargeAttemptAt = now;
            }
            return;
        }

        var nextChange = await context.ScheduledSubscriptionChanges.SingleOrDefaultAsync(change =>
            change.SubscriptionId == subscription.Id &&
            (change.Status == ScheduledChangeStatus.Scheduled || change.Status == ScheduledChangeStatus.Applied) &&
            change.EffectiveAt == subscription.CurrentPeriodEnd && change.Kind != ScheduledChangeKind.Cancel,
            cancellationToken);
        var cycle = nextChange?.TargetCycle ?? subscription.BillingCycle;
        var plan = nextChange?.TargetPlanDefinitionId is { } nextPlanId
            ? await context.PlanDefinitions.SingleAsync(item => item.Id == nextPlanId, cancellationToken)
            : subscription.Plan!;
        if (plan.Tier == PlanTier.Free) return;
        var anchor = nextChange is not null && cycle != subscription.BillingCycle ? nextChange.EffectiveAt : subscription.BillingAnchor == default
            ? subscription.CurrentPeriodEnd : subscription.BillingAnchor;
        var (startOffset, endOffset) = BillingPeriodService.Containing(
            new DateTimeOffset(DateTime.SpecifyKind(anchor, DateTimeKind.Utc)), cycle,
            new DateTimeOffset(now < subscription.CurrentPeriodEnd ? subscription.CurrentPeriodEnd : now));
        var start = startOffset.UtcDateTime;
        var end = endOffset.UtcDateTime;
        var period = await context.BillingPeriods.IgnoreQueryFilters().SingleOrDefaultAsync(item =>
            item.SubscriptionId == subscription.Id && item.StartAt == start &&
            item.Cycle == cycle, cancellationToken);
        if (period is null)
        {
            var amount = BillingQuotePolicy.Money(nextChange?.QuotedNextPeriodAmount ??
                (cycle == BillingCycle.Annual ? plan.AnnualPrice : plan.MonthlyPrice));
            period = new BillingPeriod
            {
                TenantId = subscription.TenantId,
                SubscriptionId = subscription.Id,
                StartAt = start,
                EndAt = end,
                Cycle = cycle,
                PlanDefinitionId = plan.Id,
                BaseAmount = amount,
                TotalAmount = amount,
                Currency = "GHS",
                PriceVersion = $"renewal:{plan.Id:N}:{cycle}:{amount}",
            };
            context.BillingPeriods.Add(period);
        }
        if (period.Status is BillingPeriodStatus.Paid or BillingPeriodStatus.Waived) return;
        var intent = await context.PaymentIntents.IgnoreQueryFilters().SingleOrDefaultAsync(item =>
            item.BillingPeriodId == period.Id && item.Purpose == PaymentIntentPurpose.Renewal,
            cancellationToken);
        if (intent is null)
        {
            intent = new PaymentIntent
            {
                TenantId = subscription.TenantId,
                SubscriptionId = subscription.Id,
                BillingPeriodId = period.Id,
                Purpose = PaymentIntentPurpose.Renewal,
                BaseAmount = period.BaseAmount,
                TaxAmount = period.TaxAmount,
                TotalAmount = period.TotalAmount,
                Currency = period.Currency,
                ExpectedPeriodStart = start,
                ExpectedPeriodEnd = end,
                IdempotencyKey = $"renewal:{subscription.Id:N}:{start:O}",
            };
            context.PaymentIntents.Add(intent);
        }
        if (intent.Status is PaymentIntentStatus.Succeeded or PaymentIntentStatus.Cancelled or PaymentIntentStatus.Superseded) return;
        var attempt = await context.PaymentAttempts.IgnoreQueryFilters()
            .Where(item => item.PaymentIntentId == intent.Id)
            .OrderByDescending(item => item.InitiatedAt).FirstOrDefaultAsync(cancellationToken);
        if (attempt is not null && attempt.Status is PaymentAttemptStatus.Created or
            PaymentAttemptStatus.Unknown or PaymentAttemptStatus.AwaitingApproval)
        {
            var priorOutcome = attempt.Status;
            await VerifyAttemptAsync(context, gateway, settlement, subscription, period, intent, attempt,
                now, cancellationToken);
            if (wasPastDue && priorOutcome != attempt.Status)
                await BillingNoticeDelivery.QueueAsync(context, subscription, $"billing:retry:{attempt.Id:N}",
                    "Billing retry update", await BillingMessageAsync(context, subscription, $"Retry outcome: {attempt.Status}.", cancellationToken), now, cancellationToken);
            if (method.Kind == PaymentMethodKind.MobileMoney &&
                attempt.Status == PaymentAttemptStatus.AwaitingApproval && start <= now &&
                subscription.Status == SubscriptionStatus.Active)
            {
                period.MarkPastDue();
                SubscriptionStateMachine.RecordChargeFailure(subscription, start);
                subscription.LastChargeAttemptAt = now;
            }
            if (method.Kind == PaymentMethodKind.MobileMoney && attempt.Status == PaymentAttemptStatus.AwaitingApproval &&
                (subscription.LastChargeAttemptAt is null || subscription.LastChargeAttemptAt <= now.AddDays(-1)))
            {
                await BillingNoticeDelivery.QueueAsync(context, subscription,
                    $"billing:approval:{intent.Id:N}:{now:yyyy-MM-dd}", "Approve your renewal payment",
                    $"Approve {period.TotalAmount} {period.Currency}, due {period.StartAt:O}, at /settings/billing. Deadline: {subscription.GraceExpiresAt:O}.", now, cancellationToken);
                subscription.LastChargeAttemptAt = now;
            }
            return;
        }
        attempt = new PaymentAttempt
        {
            TenantId = subscription.TenantId,
            PaymentIntentId = intent.Id,
            PaymentMethodId = method.Id,
            Reference = $"renewal-{Guid.NewGuid():N}",
            Amount = period.TotalAmount,
            Currency = period.Currency,
            InitiatedAt = now,
        };
        if (intent.Status == PaymentIntentStatus.Failed) intent.RetryAfterConfirmedFailure();
        try { await BillingCollectionReservation.AcquireAsync(context, intent, cancellationToken); }
        catch (InventoryX.Application.Exceptions.ConflictException) { context.ChangeTracker.Clear(); return; }
        context.PaymentAttempts.Add(attempt);
        subscription.LastChargeAttemptAt = now;
        BillingMetrics.RenewalAttempts.Add(1,
            new KeyValuePair<string, object?>("method", method.Kind.ToString()));
        try { await context.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException)
        {
            context.ChangeTracker.Clear();
            if (await BillingCollectionReservation.IsHeldAsync(context, subscription.Id, cancellationToken)) return;
            throw;
        }

        try
        {
            var charge = await gateway.ChargeAsync(new PaymentChargeRequest(
                tenant.BillingEmail, period.TotalAmount, period.Currency,
                AuthorizationCode: method.Kind == PaymentMethodKind.Card
                    ? protector.Unprotect(subscription.TenantId, method.EncryptedAuthorizationCode!) : null,
                MobileMoneyProvider: method.Kind == PaymentMethodKind.MobileMoney ? method.Provider : null,
                Msisdn: method.Kind == PaymentMethodKind.MobileMoney
                    ? protector.Unprotect(subscription.TenantId, method.EncryptedPhoneNumber!) : null,
                Reference: attempt.Reference), cancellationToken);
            if (charge.Reference != attempt.Reference)
                throw new InvalidOperationException("Paystack returned an unexpected renewal reference.");
            if (charge.Status is "pay_offline" or "pending")
            {
                attempt.Status = PaymentAttemptStatus.AwaitingApproval;
                attempt.ApprovalMessage = charge.DisplayText;
                if (method.Kind == PaymentMethodKind.MobileMoney && start <= now)
                {
                    period.MarkPastDue();
                    SubscriptionStateMachine.RecordChargeFailure(subscription, start);
                    subscription.LastChargeAttemptAt = now;
                }
            }
            else if (charge.Status == "failed")
            {
                BillingMetrics.RenewalFailures.Add(1,
                    new KeyValuePair<string, object?>("outcome", "provider_failed"));
                attempt.MarkFailed(now, "provider_failed");
                intent.MarkFailed();
                await BillingCollectionReservation.ReleaseAsync(context, intent, cancellationToken);
                period.MarkPastDue();
                SubscriptionStateMachine.RecordChargeFailure(subscription, start);
                subscription.LastChargeAttemptAt = now;
            }
            else
            {
                attempt.MarkUnknown();
                await context.SaveChangesAsync(cancellationToken);
                await VerifyAttemptAsync(context, gateway, settlement, subscription, period, intent,
                    attempt, now, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            // A rejected settlement may leave rolled-back financial mutations tracked in this scope.
            context.DiscardChanges();
            var unresolved = await context.PaymentAttempts.SingleAsync(a => a.Id == attempt.Id, cancellationToken);
            unresolved.MarkUnknown();
            await context.SaveChangesAsync(cancellationToken);
            throw;
        }
        if (wasPastDue)
            await BillingNoticeDelivery.QueueAsync(context, subscription, $"billing:retry:{attempt.Id:N}",
                "Billing retry update", await BillingMessageAsync(context, subscription, $"Retry outcome: {attempt.Status}.", cancellationToken), now, cancellationToken);
        else if (method.Kind == PaymentMethodKind.MobileMoney && attempt.Status == PaymentAttemptStatus.AwaitingApproval)
            await BillingNoticeDelivery.QueueAsync(context, subscription, $"billing:approval:{intent.Id:N}:{now:yyyy-MM-dd}",
                "Approve your renewal payment", $"Approve {period.TotalAmount} {period.Currency}, due {period.StartAt:O}, at /settings/billing. Deadline: {subscription.GraceExpiresAt:O}.", now, cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
    }

    private static async Task<string> BillingMessageAsync(AppDbContext context, Subscription subscription,
        string outcome, CancellationToken cancellationToken)
    {
        var unpaid = await context.BillingPeriods.AsNoTracking().Where(p => p.SubscriptionId == subscription.Id &&
            p.Status != BillingPeriodStatus.Paid && p.Status != BillingPeriodStatus.Waived)
            .OrderByDescending(p => p.StartAt).FirstOrDefaultAsync(cancellationToken);
        var amount = unpaid?.TotalAmount ?? (subscription.BillingCycle == BillingCycle.Annual
            ? subscription.Plan?.AnnualPrice : subscription.Plan?.MonthlyPrice);
        return $"{outcome} Amount due: {amount} {unpaid?.Currency ?? "GHS"}. Deadline: {subscription.GraceExpiresAt:O}. Recover billing at /settings/billing.";
    }

    private static async Task VerifyAttemptAsync(AppDbContext context, IPaymentGateway gateway,
        IBillingSettlementService settlement, Subscription subscription, BillingPeriod period,
        PaymentIntent intent, PaymentAttempt attempt, DateTime now, CancellationToken cancellationToken)
    {
        PaymentVerificationResult verified;
        try { verified = await gateway.VerifyAsync(attempt.Reference, cancellationToken); }
        catch { attempt.MarkUnknown(); return; }
        if (verified.Reference != attempt.Reference || verified.Amount != attempt.Amount ||
            !string.Equals(verified.Currency, attempt.Currency, StringComparison.OrdinalIgnoreCase))
        {
            attempt.MarkUnknown();
            return;
        }
        if (verified.Status == "success")
            await settlement.SettleAsync(attempt.Reference, verified.Amount, verified.Currency,
                verified.PaidAt ?? now, cancellationToken);
        else if (verified.Status == "failed")
            await BillingPaymentFailure.ApplyAsync(context, attempt, now, cancellationToken);
    }

}
