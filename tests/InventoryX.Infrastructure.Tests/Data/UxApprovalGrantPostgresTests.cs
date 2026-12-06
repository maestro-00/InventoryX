using System.Security.Claims;
using System.Security.Cryptography;
using FluentAssertions;
using InventoryX.Application.Commands.RequestHandlers.Selling;
using InventoryX.Application.Commands.RequestHandlers.Sync;
using InventoryX.Application.Commands.Requests.Selling;
using InventoryX.Application.Commands.Requests.Sync;
using InventoryX.Application.DTOs.Selling;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Queries.RequestHandlers.Sync;
using InventoryX.Application.Queries.Requests.Sync;
using InventoryX.Application.Services;
using InventoryX.Application.Services.IServices;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models;
using InventoryX.Domain.Models.Catalog;
using InventoryX.Domain.Models.Inventory;
using InventoryX.Domain.Models.Selling;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.Data;
using InventoryX.Infrastructure.Services;
using MediatR;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace InventoryX.Infrastructure.Tests.Data;

[Collection("UX approval PostgreSQL")]
public sealed class UxApprovalGrantPostgresTests
{
    [PostgresFact]
    public async Task Offline_ingest_persists_replay_rejection_and_stock_conflict_without_duplicate_sales()
    {
        await using var fixture = await PostgresFixture.CreateAsync(twoFactor: false);
        var context = fixture.Context;
        var productId = fixture.Sale.Lines.Single().ProductId;
        var locationId = fixture.Sale.LocationId;
        var ledger = new StockLedger(context);
        await ledger.AppendAsync([new StockMovementRequest(MovementType.Adjustment, productId, locationId, 10m)]);
        await context.SaveChangesAsync();
        var snapshot = await new GetSyncSnapshotQueryHandler(context, fixture.TenantContext)
            .Handle(new GetSyncSnapshotQuery(fixture.Sale.RegisterId), CancellationToken.None);
        snapshot.Products.Should().Contain(item => item.Id == productId);
        snapshot.Stock.Should().Contain(item => item.ProductId == productId);
        var access = InventoryX.Common.Tests.TestPosAccess.Cashier(context, fixture.TenantContext);
        var plan = new Mock<IPlanEnforcer>();
        var handler = new IngestOfflineSalesCommandHandler(context, ledger, new TaxCalculator(),
            fixture.TenantContext, plan.Object, access);
        var replayId = Guid.NewGuid();
        var command = new CreateSaleCommand
        {
            ClientSaleId = replayId,
            RegisterId = fixture.Sale.RegisterId,
            ShiftId = fixture.Sale.ShiftId,
            OfflineOrigin = true,
            OccurredAt = DateTime.UtcNow.AddMinutes(-4),
            Lines = [new CreateSaleLineDto { ProductId = productId, Qty = 2m, UnitPrice = 12m, TaxComponentsJson = "[]" }],
            Payments = [new CreateSalePaymentDto { Tender = "Cash", Amount = 24m }],
        };

        var first = await handler.Handle(new IngestOfflineSalesCommand { Sales = [command] }, CancellationToken.None);
        var replay = await handler.Handle(new IngestOfflineSalesCommand { Sales = [command] }, CancellationToken.None);
        first.Single().Status.Should().Be("applied");
        replay.Single().SaleId.Should().Be(first.Single().SaleId);
        (await context.Sales.CountAsync(item => item.ClientSaleId == replayId)).Should().Be(1);
        (await context.StockMovements.CountAsync(item => item.Type == MovementType.Sale && item.ProductId == productId)).Should().Be(1);

        var rejectedId = Guid.NewGuid();
        var invalid = new CreateSaleCommand
        {
            ClientSaleId = rejectedId,
            RegisterId = fixture.Sale.RegisterId,
            ShiftId = fixture.Sale.ShiftId,
            Lines = [new CreateSaleLineDto { ProductId = Guid.NewGuid(), Qty = 1m, UnitPrice = 12m, TaxComponentsJson = "[]" }],
            Payments = [new CreateSalePaymentDto { Tender = "Cash", Amount = 12m }],
        };
        (await handler.Handle(new IngestOfflineSalesCommand { Sales = [invalid] }, CancellationToken.None)).Single().Status.Should().Be("rejected");
        (await context.RejectedOfflineSales.CountAsync(item => item.ClientSaleId == rejectedId)).Should().Be(1);

        var conflictId = Guid.NewGuid();
        var conflict = new CreateSaleCommand
        {
            ClientSaleId = conflictId,
            RegisterId = fixture.Sale.RegisterId,
            ShiftId = fixture.Sale.ShiftId,
            OfflineOrigin = true,
            Lines = [new CreateSaleLineDto { ProductId = productId, Qty = 9m, UnitPrice = 12m, TaxComponentsJson = "[]" }],
            Payments = [new CreateSalePaymentDto { Tender = "Cash", Amount = 108m }],
        };
        var conflictResult = await handler.Handle(new IngestOfflineSalesCommand { Sales = [conflict] }, CancellationToken.None);
        conflictResult.Single().Status.Should().Be("applied_with_conflict");
        (await context.Sales.CountAsync(item => item.ClientSaleId == conflictId && item.StockConflictFlag)).Should().Be(1);
    }

    [PostgresFact]
    public async Task Reviewed_exchange_persists_replacement_sale_and_return_in_one_request_scope()
    {
        await using var fixture = await PostgresFixture.CreateAsync(twoFactor: false);
        var context = fixture.Context;
        context.DiscardChanges();
        var tenant = await context.Tenants.SingleAsync(item => item.Id == fixture.TenantId);
        tenant.ReturnAuthorizationThreshold = 100m;
        var replacement = new Product { Name = "Exchange replacement", SellingPrice = 15m };
        context.Products.Add(replacement);
        await context.SaveChangesAsync();
        var ledger = new StockLedger(context);
        await ledger.AppendAsync([new StockMovementRequest(MovementType.Adjustment, replacement.Id,
            fixture.Sale.LocationId, 3m, UnitCost: 8m, ReasonCode: "Correction")]);
        await context.SaveChangesAsync();

        var request = new AfterSaleReviewRequest
        {
            SaleId = fixture.Sale.Id,
            Action = "exchange",
            RegisterId = fixture.Sale.RegisterId,
            ShiftId = fixture.Sale.ShiftId,
            Lines = [new AfterSaleReviewLineRequest(fixture.Sale.Lines.Single().Id, 1m, "Quarantine")],
            ReplacementLines = [new AfterSaleReplacementLineRequest(replacement.Id, null, 1m)],
            Payments = [new AfterSaleReviewPaymentRequest("Cash", 15m)],
        };
        var reviews = new AfterSaleReviewService(context, fixture.TenantContext, fixture.Tokens, new TaxCalculator());
        var review = await reviews.ReviewAsync(request, CancellationToken.None);
        review.ReplacementTotal.Should().Be(15m);
        review.BalanceDue.Should().Be(3m);
        var plan = new Mock<IPlanEnforcer>();
        plan.Setup(item => item.IncrementUsageAsync(UsageMetric.SalesThisMonth, 1, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var saleHandler = new CreateSaleCommandHandler(context, ledger, new TaxCalculator(), fixture.TenantContext,
            plan.Object, new TestPosAccess());
        var sender = new Mock<ISender>();
        sender.Setup(item => item.Send(It.IsAny<CreateSaleCommand>(), It.IsAny<CancellationToken>()))
            .Returns<IRequest<SaleDto>, CancellationToken>((command, cancellationToken) =>
                saleHandler.Handle((CreateSaleCommand)command, cancellationToken));
        var handler = new ReviewedReturnCommandHandler(context, ledger, reviews, new TestPosAccess(),
            fixture.TenantContext, sender.Object);

        var result = await handler.Handle(new CommitReviewedReturnCommand
        {
            ReviewToken = review.ReviewToken,
            Review = request,
            IfMatch = review.SourceVersion,
            IdempotencyKey = "postgres-reviewed-exchange",
        }, CancellationToken.None);

        result.ExchangeSaleId.Should().NotBeNull();
        (await context.Sales.CountAsync()).Should().Be(2);
        (await context.ReturnTransactions.CountAsync()).Should().Be(1);
        var returnTransaction = await context.ReturnTransactions.Include(item => item.Lines).SingleAsync();
        returnTransaction.OriginalSaleId.Should().Be(fixture.Sale.Id);
        returnTransaction.Lines.Should().ContainSingle().Which.SaleLineId.Should().Be(fixture.Sale.Lines.Single().Id);
        var replacementSale = await context.Sales.Include(item => item.Lines).Include(item => item.Payments)
            .SingleAsync(item => item.Id == result.ExchangeSaleId);
        replacementSale.Lines.Should().ContainSingle().Which.UnitPrice.Should().Be(15m);
        replacementSale.Payments.Should().ContainSingle().Which.Amount.Should().Be(15m);
        var replay = await handler.Handle(new CommitReviewedReturnCommand
        {
            ReviewToken = review.ReviewToken,
            Review = request,
            IfMatch = review.SourceVersion,
            IdempotencyKey = "postgres-reviewed-exchange",
        }, CancellationToken.None);
        replay.Id.Should().Be(result.Id);
        (await context.Sales.CountAsync()).Should().Be(2);
        (await context.ReturnTransactions.CountAsync()).Should().Be(1);
    }

    [PostgresFact]
    public async Task Challenge_created_by_one_api_provider_verifies_on_another_provider()
    {
        await using var fixture = await PostgresFixture.CreateAsync(twoFactor: true);
        var (reviewRequest, review, handler) = await fixture.CreateApprovalHandlerAsync(fixture.Scope);
        var challenge = await handler.Handle(fixture.RequestApproval(review, reviewRequest, "two-instance"), CancellationToken.None);
        challenge.Status.Should().Be("two_factor_required");

        await using var secondProvider = fixture.CreateProvider();
        await using var secondScope = secondProvider.CreateAsyncScope();
        var secondContext = secondScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var secondTokenService = new PassThroughReviewTokenService();
        var secondReviews = new AfterSaleReviewService(secondContext, fixture.TenantContext, secondTokenService, new TaxCalculator());
        var secondAuth = new ApprovalAuthenticator(secondScope.ServiceProvider.GetRequiredService<UserManager<User>>(),
            secondScope.ServiceProvider.GetRequiredService<SignInManager<User>>(), fixture.TenantContext);
        var secondHandler = new ApprovalGrantCommandHandlers(secondContext, fixture.TenantContext, secondReviews, secondAuth, secondTokenService);
        var code = await fixture.AuthenticatorCodeAsync(fixture.Scope);

        var result = await secondHandler.Handle(new VerifyApprovalCommand
        {
            ChallengeId = challenge.ChallengeId!.Value,
            TwoFactorCode = code,
        }, CancellationToken.None);

        result.Status.Should().Be("approved");
        (await secondContext.ApprovalGrants.IgnoreQueryFilters().CountAsync(item => item.TenantId == fixture.TenantId)).Should().Be(1);
    }

    [PostgresFact]
    public async Task Expired_challenge_and_revoked_manager_permission_cannot_create_a_grant()
    {
        await using var fixture = await PostgresFixture.CreateAsync(twoFactor: true);
        var (reviewRequest, review, handler) = await fixture.CreateApprovalHandlerAsync(fixture.Scope);
        var challenge = await handler.Handle(fixture.RequestApproval(review, reviewRequest, "expiry"), CancellationToken.None);
        var row = await fixture.Context.ApprovalChallenges.SingleAsync(item => item.Id == challenge.ChallengeId);
        row.ExpiresAtUtc = DateTime.UtcNow.AddSeconds(-1);
        await fixture.Context.SaveChangesAsync();
        var code = await fixture.AuthenticatorCodeAsync(fixture.Scope);
        var expired = () => handler.Handle(new VerifyApprovalCommand
        {
            ChallengeId = challenge.ChallengeId!.Value,
            TwoFactorCode = code,
        }, CancellationToken.None);
        await expired.Should().ThrowAsync<ConflictException>();
        (await fixture.Context.ApprovalGrants.CountAsync()).Should().Be(0);

        var (nextRequest, nextReview, nextHandler) = await fixture.CreateApprovalHandlerAsync(fixture.Scope);
        var nextChallenge = await nextHandler.Handle(fixture.RequestApproval(nextReview, nextRequest, "revoked"), CancellationToken.None);
        var revokedRole = await fixture.Context.AppRoles.SingleAsync(item => item.Id == fixture.ManagerRole.Id);
        revokedRole.Permissions = Permission.None;
        await fixture.Context.SaveChangesAsync();
        var revoked = () => nextHandler.Handle(new VerifyApprovalCommand
        {
            ChallengeId = nextChallenge.ChallengeId!.Value,
            TwoFactorCode = code,
        }, CancellationToken.None);
        await revoked.Should().ThrowAsync<ConflictException>();
        (await fixture.Context.ApprovalGrants.CountAsync()).Should().Be(0);
    }

    [PostgresFact]
    public async Task Concurrent_identical_commits_consume_one_grant_and_return_one_result()
    {
        await using var fixture = await PostgresFixture.CreateAsync(twoFactor: false);
        var (reviewRequest, review, approvalHandler) = await fixture.CreateApprovalHandlerAsync(fixture.Scope);
        var approval = await approvalHandler.Handle(fixture.RequestApproval(review, reviewRequest, "concurrent-return"), CancellationToken.None);
        var command = new CommitReviewedReturnCommand
        {
            ReviewToken = review.ReviewToken,
            Review = reviewRequest,
            IfMatch = review.SourceVersion,
            IdempotencyKey = "concurrent-return",
            ApprovalId = approval.ApprovalId,
        };
        await using var providerOne = fixture.CreateProvider();
        await using var providerTwo = fixture.CreateProvider();
        await using var scopeOne = providerOne.CreateAsyncScope();
        await using var scopeTwo = providerTwo.CreateAsyncScope();
        var first = fixture.CreateReturnHandler(scopeOne);
        var second = fixture.CreateReturnHandler(scopeTwo);

        var results = await Task.WhenAll(first.Handle(command, CancellationToken.None), second.Handle(command, CancellationToken.None));

        results[0].Id.Should().Be(results[1].Id);
        fixture.Context.DiscardChanges();
        (await fixture.Context.ReturnTransactions.IgnoreQueryFilters().CountAsync(item => item.TenantId == fixture.TenantId)).Should().Be(1);
        (await fixture.Context.ApprovalGrants.SingleAsync()).ConsumedAtUtc.Should().NotBeNull();
        (await fixture.Context.StockMovements.IgnoreQueryFilters().CountAsync(item => item.TenantId == fixture.TenantId)).Should().Be(1);
    }

    [PostgresFact]
    public async Task Failure_after_approval_validation_rolls_back_consumption_and_retry_completes_once()
    {
        await using var fixture = await PostgresFixture.CreateAsync(twoFactor: false);
        var (reviewRequest, review, approvalHandler) = await fixture.CreateApprovalHandlerAsync(fixture.Scope);
        var approval = await approvalHandler.Handle(fixture.RequestApproval(review, reviewRequest, "rollback-return"), CancellationToken.None);
        var command = new CommitReviewedReturnCommand
        {
            ReviewToken = review.ReviewToken,
            Review = reviewRequest,
            IfMatch = review.SourceVersion,
            IdempotencyKey = "rollback-return",
            ApprovalId = approval.ApprovalId,
        };
        var failing = fixture.CreateReturnHandler(fixture.Scope, new FailingStockLedger());
        var failed = () => failing.Handle(command, CancellationToken.None);
        await failed.Should().ThrowAsync<InvalidOperationException>();
        (await fixture.Context.ApprovalGrants.SingleAsync()).ConsumedAtUtc.Should().BeNull();
        (await fixture.Context.ReturnTransactions.CountAsync()).Should().Be(0);
        (await fixture.Context.OperationIdentities.CountAsync()).Should().Be(0);

        var result = await fixture.CreateReturnHandler(fixture.Scope).Handle(command, CancellationToken.None);

        result.Id.Should().NotBeEmpty();
        (await fixture.Context.ApprovalGrants.SingleAsync()).ConsumedAtUtc.Should().NotBeNull();
        (await fixture.Context.ReturnTransactions.CountAsync()).Should().Be(1);
    }

    [PostgresFact]
    public async Task Expired_grant_is_rejected_before_effects_and_a_completed_key_replays_after_expiry()
    {
        await using var fixture = await PostgresFixture.CreateAsync(twoFactor: false);
        var (reviewRequest, review, approvalHandler) = await fixture.CreateApprovalHandlerAsync(fixture.Scope);
        var approval = await approvalHandler.Handle(fixture.RequestApproval(review, reviewRequest, "grant-expiry"), CancellationToken.None);
        var grant = await fixture.Context.ApprovalGrants.SingleAsync(item => item.Id == approval.ApprovalId);
        grant.ExpiresAtUtc = DateTime.UtcNow.AddSeconds(-1);
        await fixture.Context.SaveChangesAsync();
        var command = new CommitReviewedReturnCommand
        {
            ReviewToken = review.ReviewToken,
            Review = reviewRequest,
            IfMatch = review.SourceVersion,
            IdempotencyKey = "grant-expiry",
            ApprovalId = approval.ApprovalId,
        };
        var handler = fixture.CreateReturnHandler(fixture.Scope);

        var expired = () => handler.Handle(command, CancellationToken.None);
        await expired.Should().ThrowAsync<ConflictException>();
        (await fixture.Context.ReturnTransactions.CountAsync()).Should().Be(0);
        fixture.Context.DiscardChanges();
        var persistedGrant = await fixture.Context.ApprovalGrants.SingleAsync(item => item.Id == approval.ApprovalId);
        persistedGrant.ConsumedAtUtc.Should().BeNull();

        // A completed operation is replayed by key before the now-expired or consumed proof is checked.
        persistedGrant.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(1);
        await fixture.Context.SaveChangesAsync();
        var completed = await handler.Handle(command, CancellationToken.None);
        fixture.Context.DiscardChanges();
        var consumedGrant = await fixture.Context.ApprovalGrants.SingleAsync(item => item.Id == approval.ApprovalId);
        consumedGrant.ExpiresAtUtc = DateTime.UtcNow.AddSeconds(-1);
        await fixture.Context.SaveChangesAsync();
        var replay = await handler.Handle(command, CancellationToken.None);
        replay.Id.Should().Be(completed.Id);
        (await fixture.Context.ReturnTransactions.CountAsync()).Should().Be(1);
    }

    private sealed class PassThroughReviewTokenService : IAfterSaleReviewTokenService
    {
        public string Protect(string payload) => payload;
        public string Unprotect(string token) => token;
    }

    private sealed class PostgresFixture : IAsyncDisposable
    {
        private readonly string _connectionString;
        private readonly ServiceProvider _provider;
        public Guid TenantId { get; } = Guid.NewGuid();
        public TestTenantContext TenantContext { get; }
        public IServiceScope Scope { get; }
        public AppDbContext Context => Scope.ServiceProvider.GetRequiredService<AppDbContext>();
        public Role ManagerRole { get; }
        public User Manager { get; }
        public Sale Sale { get; }
        public IAfterSaleReviewTokenService Tokens { get; } = new PassThroughReviewTokenService();

        private PostgresFixture(string connectionString, bool twoFactor)
        {
            _connectionString = connectionString;
            TenantContext = new TestTenantContext { TenantId = TenantId, UserId = "cashier-postgres", Role = "Cashier", LocationScope = "*" };
            _provider = BuildProvider(TenantContext);
            Scope = _provider.CreateScope();
            var context = Context;
            context.Database.Migrate();
            var tenant = new Tenant { Id = TenantId, Name = "Approval PostgreSQL test", ReturnAuthorizationThreshold = 1m };
            var location = new Location { Name = "Test location" };
            var product = new Product { Name = "Test product", SellingPrice = 12m };
            var register = new Register { Name = "Test register", LocationId = location.Id };
            var shift = new Shift { RegisterId = register.Id, OpenedBy = TenantContext.UserId!, OpenedAt = DateTime.UtcNow };
            ManagerRole = new Role { Name = $"Test manager {Guid.NewGuid():N}", Permissions = Permission.Refund };
            Sale = new Sale
            {
                LocationId = location.Id,
                RegisterId = register.Id,
                ShiftId = shift.Id,
                CashierId = TenantContext.UserId!,
                ClientSaleId = Guid.NewGuid(),
                OccurredAt = DateTime.UtcNow,
                Lines = [new SaleLine { ProductId = product.Id, ProductName = product.Name, Qty = 1m, UnitPrice = 12m, LineTotal = 12m }],
            };
            context.Tenants.Add(tenant);
            context.Locations.Add(location);
            context.Products.Add(product);
            context.Registers.Add(register);
            context.Shifts.Add(shift);
            context.AppRoles.Add(ManagerRole);
            context.Sales.Add(Sale);
            context.SaveChanges();
            Manager = CreateManagerAsync(twoFactor).GetAwaiter().GetResult();
            Manager.RoleId = ManagerRole.Id;
            Manager.LocationScope = "*";
            context.Update(Manager);
            context.SaveChanges();
        }

        public static async Task<PostgresFixture> CreateAsync(bool twoFactor)
        {
            var connection = Environment.GetEnvironmentVariable("UX_OPERATION_IDENTITY_TEST_CONNECTION")!;
            var fixture = new PostgresFixture(connection, twoFactor);
            await fixture.Context.Database.MigrateAsync();
            return fixture;
        }

        public AsyncServiceScope CreateAsyncScope() => _provider.CreateAsyncScope();
        public ServiceProvider CreateProvider() => BuildProvider(TenantContext);

        public async Task<(AfterSaleReviewRequest Request, AfterSaleReviewDto Review, ApprovalGrantCommandHandlers Handler)>
            CreateApprovalHandlerAsync(IServiceScope scope)
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            context.DiscardChanges();
            var reviews = new AfterSaleReviewService(context, TenantContext, Tokens, new TaxCalculator());
            var request = new AfterSaleReviewRequest
            {
                SaleId = Sale.Id,
                Lines = [new AfterSaleReviewLineRequest(Sale.Lines.Single().Id, 1m, "ToStock")],
            };
            var review = await reviews.ReviewAsync(request, CancellationToken.None);
            var auth = new ApprovalAuthenticator(scope.ServiceProvider.GetRequiredService<UserManager<User>>(),
                scope.ServiceProvider.GetRequiredService<SignInManager<User>>(), TenantContext);
            var handler = new ApprovalGrantCommandHandlers(context, TenantContext, reviews, auth, Tokens);
            return (request, review, handler);
        }

        public RequestApprovalCommand RequestApproval(AfterSaleReviewDto review, AfterSaleReviewRequest request, string key) => new()
        {
            ReviewToken = review.ReviewToken,
            Review = request,
            OperationKind = "return",
            OperationKey = key,
            ManagerIdentifier = Manager.Id,
            Password = "ManagerPass123!",
        };

        public ReviewedReturnCommandHandler CreateReturnHandler(IServiceScope scope, IStockLedger? ledger = null)
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var tokenService = new PassThroughReviewTokenService();
            var reviews = new AfterSaleReviewService(context, TenantContext, tokenService, new TaxCalculator());
            return new ReviewedReturnCommandHandler(context, ledger ?? new StockLedger(context), reviews,
                new TestPosAccess(), TenantContext);
        }

        public async Task<string> AuthenticatorCodeAsync(IServiceScope scope)
        {
            var manager = await scope.ServiceProvider.GetRequiredService<UserManager<User>>().FindByIdAsync(Manager.Id);
            var key = await scope.ServiceProvider.GetRequiredService<UserManager<User>>().GetAuthenticatorKeyAsync(manager!);
            return GenerateAuthenticatorCode(key!);
        }

        private async Task<User> CreateManagerAsync(bool twoFactor)
        {
            var manager = new User
            {
                UserName = $"manager-{Guid.NewGuid():N}@example.test",
                Email = $"manager-{Guid.NewGuid():N}@example.test",
                TenantId = TenantId,
                Status = UserStatus.Active,
                LockoutEnabled = true,
            };
            var userManager = Scope.ServiceProvider.GetRequiredService<UserManager<User>>();
            (await userManager.CreateAsync(manager, "ManagerPass123!")).Succeeded.Should().BeTrue();
            if (twoFactor)
            {
                (await userManager.ResetAuthenticatorKeyAsync(manager)).Succeeded.Should().BeTrue();
                (await userManager.SetTwoFactorEnabledAsync(manager, true)).Succeeded.Should().BeTrue();
            }
            return manager;
        }

        private static ServiceProvider BuildProvider(ITenantContext tenant)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDataProtection();
            services.AddHttpContextAccessor();
            services.AddSingleton(tenant);
            services.AddSingleton<ITenantContext>(tenant);
            services.AddDbContext<AppDbContext>((_, options) => options.UseNpgsql(
                Environment.GetEnvironmentVariable("UX_OPERATION_IDENTITY_TEST_CONNECTION"))
                .AddInterceptors(new TenantSaveChangesInterceptor(tenant)));
            services.AddAuthentication(IdentityConstants.ApplicationScheme).AddCookie(IdentityConstants.ApplicationScheme);
            services.AddIdentityCore<User>(options =>
            {
                options.Password.RequiredLength = 8;
                options.Lockout.AllowedForNewUsers = true;
                options.Lockout.MaxFailedAccessAttempts = 3;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
            }).AddEntityFrameworkStores<AppDbContext>().AddSignInManager().AddDefaultTokenProviders();
            return services.BuildServiceProvider();
        }

        public async ValueTask DisposeAsync()
        {
            Scope.Dispose();
            await _provider.DisposeAsync();
        }
    }

    private sealed class TestPosAccess : IPosAccess
    {
        public string? UserId => "cashier-postgres";
        public Task<bool> HasAsync(Permission permission, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task RequireAsync(Permission permission, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> CanViewOthersAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task EnsureCanViewSalesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task EnsureCanOperateShiftAsync(Shift shift, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task EnsureCanViewShiftAsync(Shift shift, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FailingStockLedger : IStockLedger
    {
        public Task AppendAsync(IReadOnlyList<StockMovementRequest> movements, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated failure before stock commit.");
        public Task<IReadOnlyList<BatchAllocation>> AllocateFefoAsync(Guid productId, Guid? variantId, Guid locationId,
            decimal quantity, Guid? explicitBatchId = null, bool allowNegative = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private static string GenerateAuthenticatorCode(string base32Key)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>();
        var buffer = 0;
        var bits = 0;
        foreach (var character in base32Key.TrimEnd('='))
        {
            buffer = (buffer << 5) | alphabet.IndexOf(character);
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                bytes.Add((byte)(buffer >> bits));
                buffer &= (1 << bits) - 1;
            }
        }
        var counter = BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30));
        var hash = HMACSHA1.HashData(bytes.ToArray(), counter);
        var offset = hash[^1] & 0x0f;
        var binary = ((hash[offset] & 0x7f) << 24) | ((hash[offset + 1] & 0xff) << 16)
            | ((hash[offset + 2] & 0xff) << 8) | (hash[offset + 3] & 0xff);
        return (binary % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }
}

[CollectionDefinition("UX approval PostgreSQL", DisableParallelization = true)]
public sealed class UxApprovalPostgresCollection { }
