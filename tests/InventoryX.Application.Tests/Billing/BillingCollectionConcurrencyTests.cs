using System.Data.Common;
using FluentAssertions;
using InventoryX.Application.Commands.RequestHandlers.Billing;
using InventoryX.Application.Commands.Requests.Billing;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Options;
using InventoryX.Application.Services.IServices;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace InventoryX.Application.Tests.Billing;

public sealed class BillingCollectionConcurrencyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Concurrent_recovery_requests_share_one_collection_and_replay_the_same_owner_action(bool sameKey)
    {
        var path = Path.Combine(Path.GetTempPath(), $"billing-collection-{Guid.NewGuid():N}.db");
        var tenant = new TestTenantContext { TenantId = Guid.NewGuid(), Role = "Owner", UserId = "owner" };
        var connection = $"Data Source={path};Pooling=False;Default Timeout=15";
        try
        {
            await using (var seed = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(connection).AddInterceptors(new TenantSaveChangesInterceptor(tenant)).Options, tenant))
            {
                await seed.Database.EnsureCreatedAsync();
                await seed.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
                var due = DateTime.UtcNow.AddDays(-10);
                var plan = new PlanDefinition { Name = "Standard", Tier = PlanTier.Standard, MonthlyPrice = 199m };
                var subscription = new Subscription
                {
                    TenantId = tenant.TenantId!.Value,
                    PlanDefinitionId = plan.Id,
                    Status = SubscriptionStatus.ReadOnly,
                    BillingAnchor = due.AddMonths(-1),
                    CurrentPeriodStart = due.AddMonths(-1),
                    CurrentPeriodEnd = due
                };
                var period = new BillingPeriod
                {
                    TenantId = subscription.TenantId,
                    SubscriptionId = subscription.Id,
                    PlanDefinitionId = plan.Id,
                    StartAt = due,
                    EndAt = due.AddMonths(1),
                    BaseAmount = 199m,
                    TotalAmount = 199m
                };
                period.MarkPastDue();
                seed.AddRange(new Tenant { Id = subscription.TenantId, Name = "Concurrent shop", BillingEmail = "owner@example.com" }, plan, subscription, period);
                await seed.SaveChangesAsync();
            }
            var barrier = new PendingReadBarrier(sameKey);
            var gateway = new Gateway();
            async Task<(CreatePaymentIntentDto? Payment, Exception? Error)> Start(string key)
            {
                await using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                    .UseSqlite(connection).AddInterceptors(new TenantSaveChangesInterceptor(tenant), barrier).Options, tenant);
                try
                {
                    var payment = new CreatePaymentIntentCommandHandler(context, tenant, gateway,
                        Microsoft.Extensions.Options.Options.Create(new PaystackOptions { CallbackUrl = "https://billing.example/settings/billing" }), new Protector());
                    return (await new StartRecoveryCommandHandler(context, payment).Handle(
                        new StartRecoveryCommand("card", IdempotencyKey: key), CancellationToken.None), null);
                }
                catch (Exception error) { return (null, error); }
            }
            var results = await Task.WhenAll(Task.Run(() => Start("recovery-a")), Task.Run(() => Start(sameKey ? "recovery-a" : "recovery-b")));
            gateway.Calls.Should().Be(1, "the pending-intent read is deliberately raced before either request saves");
            results.Count(result => result.Payment is not null).Should().Be(sameKey ? 2 : 1,
                string.Join("; ", results.Where(r => r.Error is not null).Select(r => r.Error!.Message)));
            if (sameKey)
                results.Select(result => result.Payment!.IntentId).Distinct().Should().ContainSingle();
            else results.Single(result => result.Error is not null).Error.Should().BeOfType<ConflictException>();
            await using var check = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options, tenant);
            (await check.BillingQuotes.CountAsync()).Should().Be(sameKey ? 1 : 2);
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" }) if (File.Exists(path + suffix)) File.Delete(path + suffix);
        }
    }

    private sealed class PendingReadBarrier(bool raceQuotes) : DbCommandInterceptor
    {
        private int observed;
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (raceQuotes ? command.CommandText.Contains("FROM \"BillingQuotes\"", StringComparison.Ordinal) :
                command.CommandText.Contains("EXISTS", StringComparison.Ordinal) && command.CommandText.Contains("\"PaymentIntents\"", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref observed) == 2) ready.TrySetResult();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            }
            return result;
        }
    }
    private sealed class Protector : IBillingSecretProtector
    {
        public string Protect(Guid tenantId, string secret) => "v1:" + secret;
        public string Unprotect(Guid tenantId, string ciphertext) => ciphertext[3..];
    }
    private sealed class Gateway : IPaymentGateway
    {
        private int calls;
        public int Calls => calls;
        public Task<PaymentInitializationResult> InitializeAuthorizationAsync(PaymentInitializationRequest request, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref calls); return Task.FromResult(new PaymentInitializationResult(request.Reference!, "https://checkout.example", "unused")); }
        public Task<PaymentChargeResult> ChargeAsync(PaymentChargeRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<PaymentVerificationResult> VerifyAsync(string reference, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
