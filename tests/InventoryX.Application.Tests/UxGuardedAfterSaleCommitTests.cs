using System.Text.Json;
using InventoryX.Application.Commands.RequestHandlers.Selling;
using InventoryX.Application.Commands.Requests.Selling;
using InventoryX.Application.DTOs.Selling;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Services;
using InventoryX.Application.Services.IServices;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Catalog;
using InventoryX.Domain.Models.Inventory;
using InventoryX.Domain.Models.Selling;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.Services;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace InventoryX.Application.Tests;

public sealed class UxGuardedAfterSaleCommitTests
{
    [Fact]
    public async Task Reviewed_exchange_uses_reviewed_replacement_snapshot_and_links_the_return_to_new_sale()
    {
        using var db = new TestDb(Guid.NewGuid(), "cashier-1");
        db.TenantContext.Role = "Cashier";
        db.TenantContext.LocationScope = "*";
        await using var context = db.CreateContext();
        var location = new Location { Name = "Main" };
        var original = new Product { Name = "Original", SellingPrice = 10m };
        var replacement = new Product { Name = "Replacement", SellingPrice = 14m };
        var register = new Register { Name = "Till", LocationId = location.Id };
        var shift = new Shift { RegisterId = register.Id, OpenedBy = "cashier-1", OpenedAt = DateTime.UtcNow };
        var sale = new Sale
        {
            LocationId = location.Id,
            RegisterId = register.Id,
            ShiftId = shift.Id,
            CashierId = "cashier-1",
            ClientSaleId = Guid.NewGuid(),
            OccurredAt = DateTime.UtcNow,
            Lines = [new SaleLine { ProductId = original.Id, ProductName = "Original snapshot", Qty = 1m, UnitPrice = 10m, LineTotal = 10m }],
        };
        context.Locations.Add(location);
        context.Products.AddRange(original, replacement);
        context.Registers.Add(register);
        context.Shifts.Add(shift);
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var reviewRequest = new AfterSaleReviewRequest
        {
            SaleId = sale.Id,
            Action = "exchange",
            RegisterId = register.Id,
            ShiftId = shift.Id,
            Lines = [new AfterSaleReviewLineRequest(sale.Lines.Single().Id, 1m, "Quarantine")],
            ReplacementLines = [new AfterSaleReplacementLineRequest(replacement.Id, null, 1m)],
            Payments = [new AfterSaleReviewPaymentRequest("Cash", 14m, null)],
        };
        var tokens = new TestReviewTokenService();
        await using var reviewContext = db.CreateContext();
        var reviews = new AfterSaleReviewService(reviewContext, db.TenantContext, tokens, new TaxCalculator());
        var review = await reviews.ReviewAsync(reviewRequest, CancellationToken.None);
        var replacementSaleId = Guid.NewGuid();
        CreateSaleCommand? sentCommand = null;
        var sender = new Mock<ISender>();
        sender.Setup(item => item.Send(It.IsAny<CreateSaleCommand>(), It.IsAny<CancellationToken>()))
            .Callback<IRequest<SaleDto>, CancellationToken>((command, _) => sentCommand = command as CreateSaleCommand)
            .ReturnsAsync(new SaleDto { Id = replacementSaleId });
        var handler = new ReviewedReturnCommandHandler(context, new StockLedger(context), reviews,
            new TestPosAccess(), db.TenantContext, sender.Object);

        var result = await handler.Handle(new CommitReviewedReturnCommand
        {
            ReviewToken = review.ReviewToken,
            Review = reviewRequest,
            IfMatch = review.SourceVersion,
            IdempotencyKey = "reviewed-exchange-1",
        }, CancellationToken.None);

        result.ExchangeSaleId.Should().Be(replacementSaleId);
        result.Lines.Should().ContainSingle().Which.SaleLineId.Should().Be(sale.Lines.Single().Id);
        sentCommand.Should().NotBeNull();
        sentCommand!.Lines.Should().ContainSingle().Which.ProductId.Should().Be(replacement.Id);
        sentCommand.Lines.Single().UnitPrice.Should().Be(14m);
        sentCommand.Payments.Should().ContainSingle().Which.Amount.Should().Be(14m);
        (await context.ReturnTransactions.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Reviewed_exchange_rejects_replacement_price_change_before_effects()
    {
        using var db = new TestDb(Guid.NewGuid(), "cashier-1");
        db.TenantContext.Role = "Cashier";
        db.TenantContext.LocationScope = "*";
        await using var context = db.CreateContext();
        var location = new Location { Name = "Main" };
        var original = new Product { Name = "Original", SellingPrice = 10m };
        var replacement = new Product { Name = "Replacement", SellingPrice = 14m };
        var register = new Register { Name = "Till", LocationId = location.Id };
        var shift = new Shift { RegisterId = register.Id, OpenedBy = "cashier-1", OpenedAt = DateTime.UtcNow };
        var sale = new Sale
        {
            LocationId = location.Id,
            RegisterId = register.Id,
            ShiftId = shift.Id,
            CashierId = "cashier-1",
            ClientSaleId = Guid.NewGuid(),
            OccurredAt = DateTime.UtcNow,
            Lines = [new SaleLine { ProductId = original.Id, ProductName = "Original snapshot", Qty = 1m, UnitPrice = 10m, LineTotal = 10m }],
        };
        context.Locations.Add(location);
        context.Products.AddRange(original, replacement);
        context.Registers.Add(register);
        context.Shifts.Add(shift);
        context.Sales.Add(sale);
        await context.SaveChangesAsync();
        var reviewRequest = new AfterSaleReviewRequest
        {
            SaleId = sale.Id,
            Action = "exchange",
            RegisterId = register.Id,
            ShiftId = shift.Id,
            Lines = [new AfterSaleReviewLineRequest(sale.Lines.Single().Id, 1m, "Quarantine")],
            ReplacementLines = [new AfterSaleReplacementLineRequest(replacement.Id, null, 1m)],
            Payments = [new AfterSaleReviewPaymentRequest("Cash", 14m)],
        };
        var tokens = new TestReviewTokenService();
        await using var reviewContext = db.CreateContext();
        var reviews = new AfterSaleReviewService(reviewContext, db.TenantContext, tokens, new TaxCalculator());
        var review = await reviews.ReviewAsync(reviewRequest, CancellationToken.None);
        var payload = JsonSerializer.Deserialize<AfterSaleReviewTokenPayload>(review.ReviewToken)!;
        payload.ReviewDigest.Should().Be(review.ReviewDigest);
        replacement.SellingPrice = 16m;
        await context.SaveChangesAsync();
        reviewContext.DiscardChanges();
        var sender = new Mock<ISender>(MockBehavior.Strict);
        var handler = new ReviewedReturnCommandHandler(context, new StockLedger(context), reviews,
            new TestPosAccess(), db.TenantContext, sender.Object);

        var act = () => handler.Handle(new CommitReviewedReturnCommand
        {
            ReviewToken = review.ReviewToken,
            Review = reviewRequest,
            IfMatch = review.SourceVersion,
            IdempotencyKey = "exchange-stale-price",
        }, CancellationToken.None);

        await act.Should().ThrowAsync<ConflictException>().WithMessage("*terms have changed*");
        (await context.ReturnTransactions.CountAsync()).Should().Be(0);
        (await context.OperationIdentities.CountAsync()).Should().Be(0);
        sender.Verify(item => item.Send(It.IsAny<CreateSaleCommand>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Reviewed_return_commits_selected_line_once_and_replays_before_stale_review_checks()
    {
        using var db = new TestDb(Guid.NewGuid(), "cashier-1");
        db.TenantContext.Role = "Cashier";
        db.TenantContext.LocationScope = "*";
        await using var context = db.CreateContext();
        var location = new Location { Name = "Main" };
        var product = new Product { Name = "Rice", SellingPrice = 12m };
        var register = new Register { Name = "Till", LocationId = location.Id };
        var shift = new Shift { RegisterId = register.Id, OpenedBy = "cashier-1", OpenedAt = DateTime.UtcNow };
        var role = new Role { Name = "Cashier", Permissions = Permission.Refund };
        var sale = new Sale
        {
            LocationId = location.Id,
            RegisterId = register.Id,
            ShiftId = shift.Id,
            CashierId = "cashier-1",
            ClientSaleId = Guid.NewGuid(),
            OccurredAt = DateTime.UtcNow,
            Lines = [new SaleLine { ProductId = product.Id, ProductName = "Rice snapshot", Qty = 2m, UnitPrice = 12m, LineTotal = 24m }],
        };
        context.Locations.Add(location);
        context.Products.Add(product);
        context.Registers.Add(register);
        context.Shifts.Add(shift);
        context.AppRoles.Add(role);
        context.Sales.Add(sale);
        await context.SaveChangesAsync();
        var originalRowVersion = sale.RowVersion?.ToArray();

        var reviewRequest = new AfterSaleReviewRequest
        {
            SaleId = sale.Id,
            Lines = [new AfterSaleReviewLineRequest(sale.Lines.Single().Id, 1m, "ToStock")],
        };
        var tokenService = new TestReviewTokenService();
        await using var reviewContext = db.CreateContext();
        var reviews = new AfterSaleReviewService(reviewContext, db.TenantContext, tokenService, new TaxCalculator());
        var review = await reviews.ReviewAsync(reviewRequest, CancellationToken.None);
        var handler = new ReviewedReturnCommandHandler(context, new StockLedger(context), reviews,
            new TestPosAccess(), db.TenantContext);
        var command = new CommitReviewedReturnCommand
        {
            ReviewToken = review.ReviewToken,
            Review = reviewRequest,
            IfMatch = review.SourceVersion,
            IdempotencyKey = "return-selected-line-1",
            RefundTender = "Original",
        };

        var first = await handler.Handle(command, CancellationToken.None);
        var replay = await handler.Handle(command, CancellationToken.None);

        replay.Id.Should().Be(first.Id);
        sale.RowVersion.Should().NotBeNull();
        sale.RowVersion.Should().NotEqual(originalRowVersion);
        (await context.ReturnTransactions.CountAsync()).Should().Be(1);
        (await context.Sales.Include(item => item.Lines).SingleAsync()).Lines.Single().QtyReturned.Should().Be(1m);
        (await context.StockMovements.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Reviewed_return_rejects_stale_if_match_without_effects()
    {
        using var db = new TestDb(Guid.NewGuid(), "cashier-1");
        db.TenantContext.Role = "Cashier";
        db.TenantContext.LocationScope = "*";
        await using var context = db.CreateContext();
        var location = new Location { Name = "Main" };
        var product = new Product { Name = "Rice", SellingPrice = 12m };
        var register = new Register { Name = "Till", LocationId = location.Id };
        var shift = new Shift { RegisterId = register.Id, OpenedBy = "cashier-1", OpenedAt = DateTime.UtcNow };
        context.Locations.Add(location);
        context.Products.Add(product);
        context.Registers.Add(register);
        context.Shifts.Add(shift);
        var sale = new Sale
        {
            LocationId = location.Id,
            RegisterId = register.Id,
            ShiftId = shift.Id,
            CashierId = "cashier-1",
            ClientSaleId = Guid.NewGuid(),
            OccurredAt = DateTime.UtcNow,
            Lines = [new SaleLine { ProductId = product.Id, ProductName = "Rice snapshot", Qty = 2m, UnitPrice = 12m, LineTotal = 24m }],
        };
        context.Sales.Add(sale);
        await context.SaveChangesAsync();
        var request = new AfterSaleReviewRequest
        {
            SaleId = sale.Id,
            Lines = [new AfterSaleReviewLineRequest(sale.Lines.Single().Id, 1m, "ToStock")],
        };
        var tokens = new TestReviewTokenService();
        await using var reviewContext = db.CreateContext();
        var reviews = new AfterSaleReviewService(reviewContext, db.TenantContext, tokens, new TaxCalculator());
        var review = await reviews.ReviewAsync(request, CancellationToken.None);
        var handler = new ReviewedReturnCommandHandler(context, new StockLedger(context), reviews,
            new TestPosAccess(), db.TenantContext);

        var act = () => handler.Handle(new CommitReviewedReturnCommand
        {
            ReviewToken = review.ReviewToken,
            Review = request,
            IfMatch = "stale-version",
            IdempotencyKey = "stale-return",
        }, CancellationToken.None);

        await act.Should().ThrowAsync<ConflictException>();
        (await context.ReturnTransactions.CountAsync()).Should().Be(0);
        (await context.Sales.Include(item => item.Lines).SingleAsync()).Lines.Single().QtyReturned.Should().Be(0m);
        (await context.OperationIdentities.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Reviewed_return_consumes_bound_approval_with_effects_and_replays_completed_result()
    {
        using var db = new TestDb(Guid.NewGuid(), "cashier-1");
        db.TenantContext.Role = "Cashier";
        db.TenantContext.LocationScope = "*";
        await using var context = db.CreateContext();
        var tenant = new Tenant { Id = db.TenantContext.TenantId!.Value, Name = "Tenant", ReturnAuthorizationThreshold = 1m };
        var location = new Location { Name = "Main" };
        var product = new Product { Name = "Rice", SellingPrice = 12m };
        var register = new Register { Name = "Till", LocationId = location.Id };
        var shift = new Shift { RegisterId = register.Id, OpenedBy = "cashier-1", OpenedAt = DateTime.UtcNow };
        var managerRole = new Role { Name = "Manager", Permissions = Permission.Refund, MaxUnauthorizedRefundAmount = null };
        var manager = new InventoryX.Domain.Models.User
        {
            UserName = "manager@example.test",
            Email = "manager@example.test",
            TenantId = tenant.Id,
            Status = UserStatus.Active,
            RoleId = managerRole.Id,
            LocationScope = "*",
        };
        var sale = new Sale
        {
            LocationId = location.Id,
            RegisterId = register.Id,
            ShiftId = shift.Id,
            CashierId = "cashier-1",
            ClientSaleId = Guid.NewGuid(),
            OccurredAt = DateTime.UtcNow,
            Lines = [new SaleLine { ProductId = product.Id, ProductName = "Rice snapshot", Qty = 2m, UnitPrice = 12m, LineTotal = 24m }],
        };
        context.Tenants.Add(tenant);
        context.Locations.Add(location);
        context.Products.Add(product);
        context.Registers.Add(register);
        context.Shifts.Add(shift);
        context.AppRoles.Add(managerRole);
        context.Users.Add(manager);
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var reviewRequest = new AfterSaleReviewRequest
        {
            SaleId = sale.Id,
            Lines = [new AfterSaleReviewLineRequest(sale.Lines.Single().Id, 1m, "ToStock")],
        };
        var tokens = new TestReviewTokenService();
        await using var reviewContext = db.CreateContext();
        var reviews = new AfterSaleReviewService(reviewContext, db.TenantContext, tokens, new TaxCalculator());
        var review = await reviews.ReviewAsync(reviewRequest, CancellationToken.None);
        review.ApprovalRequired.Should().BeTrue();
        var payload = JsonSerializer.Deserialize<AfterSaleReviewTokenPayload>(review.ReviewToken)!;
        var operationKey = "approved-return-once";
        var grant = new ApprovalGrant
        {
            RequesterUserId = "cashier-1",
            ApproverUserId = manager.Id,
            Action = "return",
            ReviewDigest = payload.PayloadDigest,
            SourceVersion = payload.SourceVersion,
            OperationKey = operationKey,
            Amount = review.AffectedTotal,
            ReviewExpiresAtUtc = review.ExpiresAtUtc,
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(1),
        };
        context.ApprovalGrants.Add(grant);
        await context.SaveChangesAsync();
        var handler = new ReviewedReturnCommandHandler(context, new StockLedger(context), reviews,
            new TestPosAccess(), db.TenantContext);
        var command = new CommitReviewedReturnCommand
        {
            ReviewToken = review.ReviewToken,
            Review = reviewRequest,
            IfMatch = review.SourceVersion,
            IdempotencyKey = operationKey,
            ApprovalId = grant.Id,
        };

        var forgedApproval = () => handler.Handle(new CommitReviewedReturnCommand
        {
            ReviewToken = review.ReviewToken,
            Review = reviewRequest,
            IfMatch = review.SourceVersion,
            IdempotencyKey = operationKey,
            ApprovalId = Guid.NewGuid(),
        }, CancellationToken.None);
        await forgedApproval.Should().ThrowAsync<ConflictException>();
        (await context.ReturnTransactions.CountAsync()).Should().Be(0);
        (await context.ApprovalGrants.SingleAsync()).ConsumedAtUtc.Should().BeNull();
        var refreshedSale = await context.Sales.Include(item => item.Lines).Include(item => item.Payments).SingleAsync();
        SaleMapping.CreateVersionToken(refreshedSale).Should().Be(review.SourceVersion);

        var first = await handler.Handle(command, CancellationToken.None);
        var replay = await handler.Handle(command, CancellationToken.None);

        replay.Id.Should().Be(first.Id);
        (await context.ApprovalGrants.SingleAsync()).ConsumedAtUtc.Should().NotBeNull();
        (await context.ReturnTransactions.CountAsync()).Should().Be(1);
        (await context.StockMovements.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Reviewed_void_consumes_void_authority_once_and_returns_original_replay()
    {
        using var db = new TestDb(Guid.NewGuid(), "cashier-1");
        db.TenantContext.Role = "Supervisor";
        db.TenantContext.LocationScope = "*";
        await using var context = db.CreateContext();
        var tenant = new Tenant { Id = db.TenantContext.TenantId!.Value, Name = "Tenant", ReturnAuthorizationThreshold = 1m };
        var location = new Location { Name = "Main" };
        var product = new Product { Name = "Rice", SellingPrice = 12m };
        var register = new Register { Name = "Till", LocationId = location.Id };
        var shift = new Shift { RegisterId = register.Id, OpenedBy = "cashier-1", OpenedAt = DateTime.UtcNow };
        var managerRole = new Role { Name = "Manager", Permissions = Permission.VoidSale };
        var manager = new InventoryX.Domain.Models.User
        {
            UserName = "manager@example.test",
            Email = "manager@example.test",
            TenantId = tenant.Id,
            Status = UserStatus.Active,
            RoleId = managerRole.Id,
            LocationScope = "*",
        };
        var sale = new Sale
        {
            LocationId = location.Id,
            RegisterId = register.Id,
            ShiftId = shift.Id,
            CashierId = "cashier-1",
            ClientSaleId = Guid.NewGuid(),
            OccurredAt = DateTime.UtcNow,
            Lines = [new SaleLine { ProductId = product.Id, ProductName = "Rice snapshot", Qty = 2m, QtyReturned = 1m, UnitPrice = 12m, LineTotal = 24m }],
        };
        context.Tenants.Add(tenant);
        context.Locations.Add(location);
        context.Products.Add(product);
        context.Registers.Add(register);
        context.Shifts.Add(shift);
        context.AppRoles.Add(managerRole);
        context.Users.Add(manager);
        context.Sales.Add(sale);
        await context.SaveChangesAsync();
        var originalRowVersion = sale.RowVersion?.ToArray();
        var reviewRequest = new AfterSaleReviewRequest { SaleId = sale.Id, Action = "void", Reason = "Duplicate sale" };
        var tokens = new TestReviewTokenService();
        await using var reviewContext = db.CreateContext();
        var reviews = new AfterSaleReviewService(reviewContext, db.TenantContext, tokens, new TaxCalculator());
        var review = await reviews.ReviewAsync(reviewRequest, CancellationToken.None);
        var payload = JsonSerializer.Deserialize<AfterSaleReviewTokenPayload>(review.ReviewToken)!;
        var operationKey = "void-reviewed-sale";
        var grant = new ApprovalGrant
        {
            RequesterUserId = "cashier-1",
            ApproverUserId = manager.Id,
            Action = "void",
            ReviewDigest = payload.PayloadDigest,
            SourceVersion = payload.SourceVersion,
            OperationKey = operationKey,
            Amount = review.AffectedTotal,
            ReviewExpiresAtUtc = review.ExpiresAtUtc,
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(1),
        };
        context.ApprovalGrants.Add(grant);
        await context.SaveChangesAsync();
        var handler = new ReviewedVoidCommandHandler(context, new StockLedger(context), reviews,
            new TestPosAccess(), db.TenantContext);
        var command = new CommitReviewedVoidCommand
        {
            ReviewToken = review.ReviewToken,
            Review = reviewRequest,
            IfMatch = review.SourceVersion,
            IdempotencyKey = operationKey,
            ApprovalId = grant.Id,
        };

        var result = await handler.Handle(command, CancellationToken.None);
        var replay = await handler.Handle(command, CancellationToken.None);

        result.Status.Should().Be(nameof(SaleStatus.Voided));
        replay.Status.Should().Be(result.Status);
        (await context.ApprovalGrants.SingleAsync()).ConsumedAtUtc.Should().NotBeNull();
        var voidedSale = await context.Sales.Include(item => item.Lines).SingleAsync();
        voidedSale.Lines.Single().QtyReturned.Should().Be(1m);
        voidedSale.RowVersion.Should().NotBeNull().And.NotEqual(originalRowVersion);
        (await context.StockMovements.SingleAsync()).QtyDelta.Should().Be(1m);
    }

    private sealed class TestReviewTokenService : IAfterSaleReviewTokenService
    {
        public string Protect(string payload) => payload;
        public string Unprotect(string token) => token;
    }

    private sealed class TestPosAccess : IPosAccess
    {
        public string? UserId => "cashier-1";
        public Task<bool> HasAsync(Permission permission, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task RequireAsync(Permission permission, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> CanViewOthersAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task EnsureCanViewSalesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task EnsureCanOperateShiftAsync(Shift shift, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task EnsureCanViewShiftAsync(Shift shift, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
