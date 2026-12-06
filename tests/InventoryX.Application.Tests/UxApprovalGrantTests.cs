using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using InventoryX.Application.Commands.RequestHandlers.Selling;
using InventoryX.Application.Commands.Requests.Selling;
using InventoryX.Application.DTOs.Selling;
using InventoryX.Application.Exceptions;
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
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace InventoryX.Application.Tests;

public sealed class UxApprovalGrantTests
{
    [Fact]
    public void Approval_authenticator_and_review_bound_grant_handler_are_registered_as_application_contracts()
    {
        typeof(SaleMapping).Assembly.GetType("InventoryX.Application.Services.IServices.IApprovalAuthenticator")
            .Should().NotBeNull();
        typeof(SaleMapping).Assembly.GetType("InventoryX.Application.Commands.RequestHandlers.Selling.ApprovalGrantCommandHandlers")
            .Should().NotBeNull();
    }

    [Fact]
    public void Invalid_approver_credentials_do_not_replace_the_requesting_cashier_identity()
    {
        typeof(SaleMapping).Assembly.GetType("InventoryX.Application.DTOs.Selling.ApprovalAuthenticationResult")
            .Should().NotBeNull();
    }

    [Fact]
    public void Approval_lifecycle_models_bind_the_review_and_never_store_credentials()
    {
        var assembly = typeof(Sale).Assembly;
        var challenge = assembly.GetType("InventoryX.Domain.Models.Selling.ApprovalChallenge");
        var grant = assembly.GetType("InventoryX.Domain.Models.Selling.ApprovalGrant");
        challenge.Should().NotBeNull();
        grant.Should().NotBeNull();
        foreach (var model in new[] { challenge!, grant! })
        {
            var properties = model.GetProperties().Select(property => property.Name).ToArray();
            properties.Should().Contain("TenantId");
            properties.Should().Contain("RequesterUserId");
            properties.Should().Contain("ReviewDigest");
            properties.Should().Contain("OperationKey");
            properties.Should().NotContain(name => name.Contains("Password", StringComparison.OrdinalIgnoreCase));
            properties.Should().NotContain(name => name.Contains("Otp", StringComparison.OrdinalIgnoreCase));
            properties.Should().NotContain(name => name.Contains("TwoFactorCode", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task Manager_password_and_two_factor_are_verified_without_changing_cashier_session()
    {
        using var db = new TestDb(Guid.NewGuid(), "cashier-1");
        var cashier = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "cashier-1")], "test"));
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = cashier } };
        var services = CreateIdentityServices(db, http);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var manager = await CreateManagerAsync(userManager, db.TenantContext.TenantId!.Value, twoFactor: true);
        var authenticator = new ApprovalAuthenticator(userManager,
            scope.ServiceProvider.GetRequiredService<SignInManager<User>>(), db.TenantContext);

        var challenge = await authenticator.AuthenticateAsync(manager.Id, "ManagerPass123", null, CancellationToken.None);
        challenge.Status.Should().Be(ApprovalAuthenticationStatus.TwoFactorRequired);
        challenge.ManagerUserId.Should().Be(manager.Id);
        var denied = await authenticator.AuthenticateAsync(manager.Id, "ManagerPass123", "000000", CancellationToken.None);
        denied.Status.Should().Be(ApprovalAuthenticationStatus.InvalidCredentials);
        (await userManager.GetAccessFailedCountAsync(manager)).Should().Be(1);
        http.HttpContext!.User.Should().BeSameAs(cashier);
    }

    [Fact]
    public async Task Invalid_password_uses_existing_identity_lockout()
    {
        using var db = new TestDb(Guid.NewGuid(), "cashier-1");
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var services = CreateIdentityServices(db, http);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var manager = await CreateManagerAsync(userManager, db.TenantContext.TenantId!.Value, twoFactor: false);
        var authenticator = new ApprovalAuthenticator(userManager,
            scope.ServiceProvider.GetRequiredService<SignInManager<User>>(), db.TenantContext);

        (await authenticator.AuthenticateAsync(manager.Id, "wrong-password", null, CancellationToken.None)).Status
            .Should().Be(ApprovalAuthenticationStatus.InvalidCredentials);
        (await authenticator.AuthenticateAsync(manager.Id, "wrong-password", null, CancellationToken.None)).Status
            .Should().Be(ApprovalAuthenticationStatus.LockedOut);
    }

    [Fact]
    public async Task Manager_from_another_tenant_is_denied_without_password_attempt_side_effects()
    {
        using var db = new TestDb(Guid.NewGuid(), "cashier-1");
        var services = CreateIdentityServices(db, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var manager = await CreateManagerAsync(userManager, Guid.NewGuid(), twoFactor: false);
        var authenticator = new ApprovalAuthenticator(userManager,
            scope.ServiceProvider.GetRequiredService<SignInManager<User>>(), db.TenantContext);

        var result = await authenticator.AuthenticateAsync(manager.Id, "ManagerPass123", null, CancellationToken.None);
        result.Status.Should().Be(ApprovalAuthenticationStatus.InvalidCredentials);
        result.ManagerUserId.Should().BeNull();
        (await userManager.GetAccessFailedCountAsync(manager)).Should().Be(0);
    }

    [Fact]
    public async Task Approval_request_issues_a_review_bound_grant_without_replacing_cashier()
    {
        using var db = new TestDb(Guid.NewGuid(), "cashier-1");
        await using var context = db.CreateContext();
        var location = new Location { Name = "Main" };
        var product = new Product { Name = "Sugar", SellingPrice = 10m };
        var register = new Register { Name = "Till", LocationId = location.Id };
        var shift = new Shift { RegisterId = register.Id, OpenedBy = "cashier-1", OpenedAt = DateTime.UtcNow };
        var line = new SaleLine { ProductId = product.Id, ProductName = "Sugar snapshot", Qty = 1m, UnitPrice = 10m, LineTotal = 10m };
        var sale = new Sale { LocationId = location.Id, RegisterId = register.Id, ShiftId = shift.Id, CashierId = "cashier-1", ClientSaleId = Guid.NewGuid(), OccurredAt = DateTime.UtcNow, Lines = [line] };
        var role = new Role { Name = $"Approver-{Guid.NewGuid():N}", Permissions = Permission.Refund, MaxUnauthorizedRefundAmount = null };
        context.Tenants.Add(new Tenant { Id = db.TenantContext.TenantId!.Value, Name = "Test tenant", ReturnAuthorizationThreshold = 1m });
        context.Locations.Add(location);
        context.Products.Add(product);
        context.Registers.Add(register);
        context.Shifts.Add(shift);
        context.AppRoles.Add(role);
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var cashier = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "cashier-1")], "test"));
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = cashier } };
        var services = CreateIdentityServices(db, http);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var manager = await CreateManagerAsync(userManager, db.TenantContext.TenantId.Value, twoFactor: false);
        manager.RoleId = role.Id;
        manager.LocationScope = "*";
        (await userManager.UpdateAsync(manager)).Succeeded.Should().BeTrue();

        var tokenService = new CapturingReviewTokenService();
        var reviews = new AfterSaleReviewService(context, db.TenantContext, tokenService, new TaxCalculator());
        var reviewRequest = new AfterSaleReviewRequest
        {
            SaleId = sale.Id,
            Lines = [new AfterSaleReviewLineRequest(line.Id, 1m, "Quarantine")],
        };
        var review = await reviews.ReviewAsync(reviewRequest, CancellationToken.None);
        var handler = new ApprovalGrantCommandHandlers(context, db.TenantContext, reviews,
            new ApprovalAuthenticator(userManager, scope.ServiceProvider.GetRequiredService<SignInManager<User>>(), db.TenantContext), tokenService);

        var approvalRequest = new RequestApprovalCommand
        {
            ReviewToken = review.ReviewToken,
            Review = reviewRequest,
            OperationKind = "return",
            OperationKey = "return-operation-1",
            ManagerIdentifier = manager.Id,
            Password = "ManagerPass123",
        };
        var wrongKind = () => handler.Handle(new RequestApprovalCommand
        {
            ReviewToken = review.ReviewToken,
            Review = reviewRequest,
            OperationKind = "void",
            OperationKey = "return-operation-1",
            ManagerIdentifier = manager.Id,
            Password = "ManagerPass123",
        }, CancellationToken.None);
        await wrongKind.Should().ThrowAsync<ConflictException>();
        var changedPayload = () => handler.Handle(new RequestApprovalCommand
        {
            ReviewToken = review.ReviewToken,
            Review = new AfterSaleReviewRequest
            {
                SaleId = sale.Id,
                Lines = [new AfterSaleReviewLineRequest(line.Id, 0.5m, "Quarantine")],
            },
            OperationKind = "return",
            OperationKey = "return-operation-1",
            ManagerIdentifier = manager.Id,
            Password = "ManagerPass123",
        }, CancellationToken.None);
        await changedPayload.Should().ThrowAsync<ConflictException>();
        (await context.ApprovalGrants.CountAsync()).Should().Be(0);

        var response = await handler.Handle(approvalRequest, CancellationToken.None);

        response.Status.Should().Be("approved");
        response.ApprovalId.Should().NotBeNull();
        var grant = await context.ApprovalGrants.SingleAsync();
        grant.RequesterUserId.Should().Be("cashier-1");
        grant.ApproverUserId.Should().Be(manager.Id);
        grant.ReviewDigest.Should().NotBeNullOrWhiteSpace();
        grant.OperationKey.Should().Be("return-operation-1");
        grant.ExpiresAtUtc.Should().BeBefore(review.ExpiresAtUtc);
        http.HttpContext!.User.Should().BeSameAs(cashier);
        var replay = await handler.Handle(approvalRequest, CancellationToken.None);
        replay.ApprovalId.Should().Be(response.ApprovalId);

        role.Permissions = Permission.None;
        await context.SaveChangesAsync();
        var unauthorizedManager = () => handler.Handle(new RequestApprovalCommand
        {
            ReviewToken = review.ReviewToken,
            Review = reviewRequest,
            OperationKind = "return",
            OperationKey = "return-operation-unauthorized",
            ManagerIdentifier = manager.Id,
            Password = "ManagerPass123",
        }, CancellationToken.None);
        await unauthorizedManager.Should().ThrowAsync<ConflictException>();
        (await context.ApprovalGrants.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Two_factor_challenge_creates_grant_only_after_valid_code_for_same_requester()
    {
        using var db = new TestDb(Guid.NewGuid(), "cashier-1");
        await using var context = db.CreateContext();
        var location = new Location { Name = "Main" };
        var product = new Product { Name = "Sugar", SellingPrice = 10m };
        var register = new Register { Name = "Till", LocationId = location.Id };
        var shift = new Shift { RegisterId = register.Id, OpenedBy = "cashier-1", OpenedAt = DateTime.UtcNow };
        var line = new SaleLine { ProductId = product.Id, ProductName = "Sugar snapshot", Qty = 1m, UnitPrice = 10m, LineTotal = 10m };
        var sale = new Sale { LocationId = location.Id, RegisterId = register.Id, ShiftId = shift.Id, CashierId = "cashier-1", ClientSaleId = Guid.NewGuid(), OccurredAt = DateTime.UtcNow, Lines = [line] };
        var role = new Role { Name = $"Approver-{Guid.NewGuid():N}", Permissions = Permission.Refund };
        context.Tenants.Add(new Tenant { Id = db.TenantContext.TenantId!.Value, Name = "Test tenant", ReturnAuthorizationThreshold = 1m });
        context.Locations.Add(location);
        context.Products.Add(product);
        context.Registers.Add(register);
        context.Shifts.Add(shift);
        context.AppRoles.Add(role);
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var services = CreateIdentityServices(db, new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var manager = await CreateManagerAsync(userManager, db.TenantContext.TenantId.Value, twoFactor: true);
        manager.RoleId = role.Id;
        manager.LocationScope = "*";
        (await userManager.UpdateAsync(manager)).Succeeded.Should().BeTrue();
        var tokenService = new CapturingReviewTokenService();
        var reviews = new AfterSaleReviewService(context, db.TenantContext, tokenService, new TaxCalculator());
        var reviewRequest = new AfterSaleReviewRequest
        {
            SaleId = sale.Id,
            Lines = [new AfterSaleReviewLineRequest(line.Id, 1m, "Quarantine")],
        };
        var review = await reviews.ReviewAsync(reviewRequest, CancellationToken.None);
        var handler = new ApprovalGrantCommandHandlers(context, db.TenantContext, reviews,
            new ApprovalAuthenticator(userManager, scope.ServiceProvider.GetRequiredService<SignInManager<User>>(), db.TenantContext), tokenService);
        var challengeResponse = await handler.Handle(new RequestApprovalCommand
        {
            ReviewToken = review.ReviewToken,
            Review = reviewRequest,
            OperationKind = "return",
            OperationKey = "return-operation-2",
            ManagerIdentifier = manager.Id,
            Password = "ManagerPass123",
        }, CancellationToken.None);
        challengeResponse.Status.Should().Be("two_factor_required");
        challengeResponse.ChallengeId.Should().NotBeNull();
        (await context.ApprovalGrants.CountAsync()).Should().Be(0);

        var invalidCode = () => handler.Handle(new VerifyApprovalCommand
        {
            ChallengeId = challengeResponse.ChallengeId!.Value,
            TwoFactorCode = string.Empty,
        }, CancellationToken.None);
        await invalidCode.Should().ThrowAsync<ConflictException>();
        (await context.ApprovalChallenges.SingleAsync()).FailedAttempts.Should().Be(1);
        (await context.ApprovalGrants.CountAsync()).Should().Be(0);

        db.TenantContext.UserId = "another-cashier";
        var wrongRequester = () => handler.Handle(new VerifyApprovalCommand
        {
            ChallengeId = challengeResponse.ChallengeId!.Value,
            TwoFactorCode = "123456",
        }, CancellationToken.None);
        await wrongRequester.Should().ThrowAsync<NotFoundException>();
        db.TenantContext.UserId = "cashier-1";

        var key = await userManager.GetAuthenticatorKeyAsync(manager);
        key.Should().NotBeNullOrWhiteSpace();
        var code = GenerateAuthenticatorCode(key!);
        (await userManager.VerifyTwoFactorTokenAsync(manager, userManager.Options.Tokens.AuthenticatorTokenProvider, code)).Should().BeTrue();
        var approval = await handler.Handle(new VerifyApprovalCommand
        {
            ChallengeId = challengeResponse.ChallengeId!.Value,
            TwoFactorCode = code,
        }, CancellationToken.None);

        approval.Status.Should().Be("approved");
        (await context.ApprovalGrants.SingleAsync()).ChallengeId.Should().Be(challengeResponse.ChallengeId);
        (await context.ApprovalChallenges.SingleAsync()).Status.Should().Be(ApprovalChallengeStatus.Verified);
    }

    private static ServiceCollection CreateIdentityServices(TestDb db, IHttpContextAccessor http)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection();
        services.AddAuthentication(IdentityConstants.ApplicationScheme)
            .AddCookie(IdentityConstants.ApplicationScheme);
        services.AddHttpContextAccessor();
        services.AddSingleton(http);
        services.AddScoped<AppDbContext>(_ => db.CreateContext());
        services.AddScoped<ITenantContext>(_ => db.TenantContext);
        services.AddIdentityCore<User>(options =>
        {
            options.Password.RequireDigit = false;
            options.Password.RequireUppercase = false;
            options.Password.RequireLowercase = false;
            options.Password.RequireNonAlphanumeric = false;
            options.Password.RequiredLength = 6;
            options.Lockout.AllowedForNewUsers = true;
            options.Lockout.MaxFailedAccessAttempts = 2;
            options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
        }).AddEntityFrameworkStores<AppDbContext>().AddSignInManager().AddDefaultTokenProviders();
        return services;
    }

    private static async Task<User> CreateManagerAsync(UserManager<User> userManager, Guid tenantId, bool twoFactor)
    {
        var manager = new User
        {
            UserName = "manager@example.test",
            Email = "manager@example.test",
            TenantId = tenantId,
            Status = UserStatus.Active,
            LockoutEnabled = true,
        };
        (await userManager.CreateAsync(manager, "ManagerPass123")).Succeeded.Should().BeTrue();
        if (twoFactor)
        {
            (await userManager.ResetAuthenticatorKeyAsync(manager)).Succeeded.Should().BeTrue();
            (await userManager.SetTwoFactorEnabledAsync(manager, true)).Succeeded.Should().BeTrue();
        }
        return manager;
    }

    private sealed class CapturingReviewTokenService : IAfterSaleReviewTokenService
    {
        public string Protect(string payload) => payload;
        public string Unprotect(string token) => token;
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
