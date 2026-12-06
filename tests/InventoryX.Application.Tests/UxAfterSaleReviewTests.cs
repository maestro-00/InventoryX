using System.Text.Json;
using FluentValidation;
using InventoryX.Application.Commands.RequestHandlers.Selling;
using InventoryX.Application.Commands.Requests.Selling;
using InventoryX.Application.DTOs.Selling;
using InventoryX.Application.Exceptions;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Catalog;
using InventoryX.Domain.Models.Inventory;
using InventoryX.Domain.Models.Selling;
using InventoryX.Domain.Models.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Tests;

public sealed class UxAfterSaleReviewTests : IDisposable
{
    private readonly TestDb _db = new(Guid.NewGuid(), "cashier-1");

    [Fact]
    public void Sale_detail_projection_exposes_returned_and_returnable_quantity_and_action_blockers()
    {
        typeof(SaleDto).GetProperty("Version").Should().NotBeNull();
        typeof(SaleDto).GetProperty("AllowedActions").Should().NotBeNull();
        typeof(SaleDto).GetProperty("BlockerCodes").Should().NotBeNull();
        typeof(SaleLineDto).GetProperty("QtyReturned").Should().NotBeNull();
        typeof(SaleLineDto).GetProperty("QtyReturnable").Should().NotBeNull();
        typeof(SaleLineDto).GetProperty("AllowedActions").Should().NotBeNull();
        typeof(SaleLineDto).GetProperty("BlockerCodes").Should().NotBeNull();
    }

    [Fact]
    public void Sale_version_changes_when_a_return_changes_eligibility()
    {
        var line = new SaleLine { ProductName = "Sugar", Qty = 2m, UnitPrice = 4m, LineTotal = 8m };
        var sale = new Sale { LocationId = Guid.NewGuid(), CashierId = "cashier-1", Lines = [line] };
        var before = SaleMapping.CreateVersionToken(sale);
        line.QtyReturned = 1m;
        SaleMapping.CreateVersionToken(sale).Should().NotBe(before);
    }

    [Fact]
    public void Sale_version_changes_when_product_variant_tax_or_payment_snapshot_changes()
    {
        var line = new SaleLine { ProductName = "Sugar", Qty = 2m, UnitPrice = 4m, LineTotal = 8m, TaxComponents = "[]" };
        var payment = new SalePayment { Tender = TenderType.Cash, Amount = 8m, Reference = "cash-1" };
        var sale = new Sale { LocationId = Guid.NewGuid(), CashierId = "cashier-1", Lines = [line], Payments = [payment] };
        var baseline = SaleMapping.CreateVersionToken(sale);
        line.VariantId = Guid.NewGuid();
        SaleMapping.CreateVersionToken(sale).Should().NotBe(baseline);
        baseline = SaleMapping.CreateVersionToken(sale);
        line.TaxComponents = "[{\"name\":\"VAT\",\"amount\":0}]";
        SaleMapping.CreateVersionToken(sale).Should().NotBe(baseline);
        baseline = SaleMapping.CreateVersionToken(sale);
        payment.Amount = 7m;
        SaleMapping.CreateVersionToken(sale).Should().NotBe(baseline);
    }

    [Fact]
    public void Shared_nonmutating_review_service_is_available_to_return_exchange_and_void_handlers()
    {
        typeof(SaleMapping).Assembly.GetType("InventoryX.Application.Services.AfterSaleReviewService")
            .Should().NotBeNull();
        typeof(SaleMapping).Assembly.GetType("InventoryX.Application.DTOs.Selling.AfterSaleReviewDto")
            .Should().NotBeNull();
    }

    [Fact]
    public async Task Selected_second_line_uses_snapshot_terms_and_review_build_does_not_apply_effects()
    {
        await using var context = _db.CreateContext();
        var location = new Location { Name = "Main" };
        var product = new Product { Name = "Sugar", SellingPrice = 20m };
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
            Lines =
            [
                new SaleLine { ProductId = product.Id, ProductName = "First item", Qty = 2m, UnitPrice = 5m, LineTotal = 10m },
                new SaleLine { ProductId = product.Id, ProductName = "Second item", Qty = 3m, QtyReturned = 1m, UnitPrice = 10m, LineDiscount = 3m, TaxAmount = 5m, LineTotal = 32m },
            ],
        };
        context.Locations.Add(location);
        context.Products.Add(product);
        context.Registers.Add(register);
        context.Shifts.Add(shift);
        context.Sales.Add(sale);
        await context.SaveChangesAsync();
        var selectedLine = sale.Lines.ElementAt(1);

        var review = await ReturnProcessor.BuildReturnAsync(
            context,
            sale.Id,
            [new CreateReturnLineDto { SaleLineId = selectedLine.Id, Qty = 1m, Disposition = "Quarantine" }],
            "Original",
            null,
            "Customer return",
            CancellationToken.None);

        review.Lines.Should().ContainSingle().Which.SaleLineId.Should().Be(selectedLine.Id);
        review.Lines.Single().OriginalUnitPrice.Should().Be(10m);
        review.Lines.Single().OriginalTaxAmount.Should().Be(1.6667m);
        review.Lines.Single().LineRefund.Should().Be(10.67m);
        selectedLine.QtyReturned.Should().Be(1m);
        (await context.ReturnTransactions.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Review_service_uses_selected_line_snapshot_and_returns_a_short_lived_token_without_effects()
    {
        await using var context = _db.CreateContext();
        var location = new Location { Name = "Main" };
        var product = new Product { Name = "Sugar", SellingPrice = 99m };
        var register = new Register { Name = "Till", LocationId = location.Id };
        var shift = new Shift { RegisterId = register.Id, OpenedBy = "cashier-1", OpenedAt = DateTime.UtcNow };
        var line = new SaleLine { ProductId = product.Id, ProductName = "Sugar snapshot", Qty = 2m, QtyReturned = 1m, UnitPrice = 10m, TaxAmount = 2m, LineTotal = 22m };
        var sale = new Sale { LocationId = location.Id, RegisterId = register.Id, ShiftId = shift.Id, CashierId = "cashier-1", ClientSaleId = Guid.NewGuid(), OccurredAt = DateTime.UtcNow, Lines = [line] };
        context.Locations.Add(location);
        context.Products.Add(product);
        context.Registers.Add(register);
        context.Shifts.Add(shift);
        context.Sales.Add(sale);
        await context.SaveChangesAsync();
        var token = new CapturingReviewTokenService();
        var service = new InventoryX.Application.Services.AfterSaleReviewService(context, _db.TenantContext, token, new InventoryX.Application.Services.TaxCalculator());
        var review = await service.ReviewAsync(new AfterSaleReviewRequest
        {
            SaleId = sale.Id,
            Lines = [new AfterSaleReviewLineRequest(line.Id, 1m, "Quarantine")],
        }, CancellationToken.None);
        review.Lines.Should().ContainSingle().Which.LineRefund.Should().Be(11m);
        review.Lines.Single().ProductName.Should().Be("Sugar snapshot");
        review.ExpiresAtUtc.Should().BeAfter(DateTime.UtcNow).And.BeBefore(DateTime.UtcNow.AddMinutes(5).AddSeconds(2));
        review.ReviewToken.Should().Be(token.LastProtectedPayload);
        using var tokenPayload = JsonDocument.Parse(token.LastProtectedPayload);
        tokenPayload.RootElement.GetProperty("TenantId").GetGuid().Should().Be(sale.TenantId);
        tokenPayload.RootElement.GetProperty("ActorId").GetString().Should().Be("cashier-1");
        tokenPayload.RootElement.GetProperty("SaleId").GetGuid().Should().Be(sale.Id);
        tokenPayload.RootElement.GetProperty("SourceVersion").GetString().Should().Be(review.SourceVersion);
        tokenPayload.RootElement.GetProperty("Action").GetString().Should().Be("return");
        tokenPayload.RootElement.GetProperty("PayloadDigest").GetString().Should().NotBeNullOrWhiteSpace();
        tokenPayload.RootElement.GetProperty("ExpiresAtUtc").GetDateTime().Should().Be(review.ExpiresAtUtc);
        line.QtyReturned.Should().Be(1m);
        (await context.ReturnTransactions.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Void_review_requires_a_reason_and_includes_only_unreturned_quantities_without_effects()
    {
        await using var context = _db.CreateContext();
        var location = new Location { Name = "Main" };
        var product = new Product { Name = "Sugar", SellingPrice = 99m };
        var register = new Register { Name = "Till", LocationId = location.Id };
        var shift = new Shift { RegisterId = register.Id, OpenedBy = "cashier-1", OpenedAt = DateTime.UtcNow };
        var line = new SaleLine { ProductId = product.Id, ProductName = "Sugar snapshot", Qty = 3m, QtyReturned = 1m, UnitPrice = 10m, TaxAmount = 3m, LineTotal = 33m };
        var sale = new Sale { LocationId = location.Id, RegisterId = register.Id, ShiftId = shift.Id, CashierId = "cashier-1", ClientSaleId = Guid.NewGuid(), OccurredAt = DateTime.UtcNow, Lines = [line] };
        context.Locations.Add(location);
        context.Products.Add(product);
        context.Registers.Add(register);
        context.Shifts.Add(shift);
        context.Sales.Add(sale);
        await context.SaveChangesAsync();
        var service = new InventoryX.Application.Services.AfterSaleReviewService(context, _db.TenantContext, new CapturingReviewTokenService(), new InventoryX.Application.Services.TaxCalculator());

        var missingReason = () => service.ReviewAsync(new AfterSaleReviewRequest { SaleId = sale.Id, Action = "void" }, CancellationToken.None);
        await missingReason.Should().ThrowAsync<ValidationException>();
        var review = await service.ReviewAsync(new AfterSaleReviewRequest { SaleId = sale.Id, Action = "void", Reason = "Duplicate sale" }, CancellationToken.None);
        review.ApprovalRequired.Should().BeTrue();
        review.Lines.Should().ContainSingle().Which.Quantity.Should().Be(2m);
        review.RefundTotal.Should().Be(0m);
        review.AffectedTotal.Should().Be(22m);
        line.QtyReturned.Should().Be(1m);
        (await context.ReturnTransactions.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Exchange_review_uses_current_replacement_price_and_returns_exact_balance_due()
    {
        await using var context = _db.CreateContext();
        var location = new Location { Name = "Main" };
        var originalProduct = new Product { Name = "Old item", SellingPrice = 10m };
        var replacementProduct = new Product { Name = "Replacement", SellingPrice = 14m };
        var register = new Register { Name = "Till", LocationId = location.Id };
        var shift = new Shift { RegisterId = register.Id, OpenedBy = "cashier-1", OpenedAt = DateTime.UtcNow };
        var line = new SaleLine { ProductId = originalProduct.Id, ProductName = "Old item snapshot", Qty = 1m, UnitPrice = 10m, LineTotal = 10m };
        var sale = new Sale { LocationId = location.Id, RegisterId = register.Id, ShiftId = shift.Id, CashierId = "cashier-1", ClientSaleId = Guid.NewGuid(), OccurredAt = DateTime.UtcNow, Lines = [line] };
        context.Tenants.Add(new Tenant
        {
            Id = _db.TenantContext.TenantId!.Value,
            Name = "Tenant",
            ReturnAuthorizationThreshold = 5m,
        });
        context.Locations.Add(location);
        context.Products.AddRange(originalProduct, replacementProduct);
        context.Registers.Add(register);
        context.Shifts.Add(shift);
        context.Sales.Add(sale);
        await context.SaveChangesAsync();
        var token = new CapturingReviewTokenService();
        var service = new InventoryX.Application.Services.AfterSaleReviewService(context, _db.TenantContext, token, new InventoryX.Application.Services.TaxCalculator());
        var review = await service.ReviewAsync(new AfterSaleReviewRequest
        {
            SaleId = sale.Id,
            Action = "exchange",
            Lines = [new AfterSaleReviewLineRequest(line.Id, 1m, "Quarantine")],
            ReplacementLines = [new AfterSaleReplacementLineRequest(replacementProduct.Id, null, 1m)],
        }, CancellationToken.None);
        review.ReplacementTotal.Should().Be(14m);
        review.BalanceDue.Should().Be(4m);
        review.RefundTotal.Should().Be(0m);
        review.ApprovalRequired.Should().BeTrue("the returned value exceeds the authorization threshold even when the exchange has a balance due");
        using var firstToken = JsonDocument.Parse(token.LastProtectedPayload);
        var firstDigest = firstToken.RootElement.GetProperty("PayloadDigest").GetString();
        await service.ReviewAsync(new AfterSaleReviewRequest
        {
            SaleId = sale.Id,
            Action = "exchange",
            Lines = [new AfterSaleReviewLineRequest(line.Id, 1m, "Quarantine")],
            ReplacementLines = [new AfterSaleReplacementLineRequest(replacementProduct.Id, null, 2m)],
        }, CancellationToken.None);
        using var secondToken = JsonDocument.Parse(token.LastProtectedPayload);
        secondToken.RootElement.GetProperty("PayloadDigest").GetString().Should().NotBe(firstDigest);
        line.QtyReturned.Should().Be(0m);
        (await context.ReturnTransactions.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Review_token_rejects_changed_payload_expiry_source_version_and_actor_scope()
    {
        await using var context = _db.CreateContext();
        var location = new Location { Name = "Main" };
        var product = new Product { Name = "Sugar", SellingPrice = 20m };
        var register = new Register { Name = "Till", LocationId = location.Id };
        var shift = new Shift { RegisterId = register.Id, OpenedBy = "cashier-1", OpenedAt = DateTime.UtcNow };
        var line = new SaleLine { ProductId = product.Id, ProductName = "Sugar snapshot", Qty = 2m, UnitPrice = 10m, LineTotal = 20m };
        var sale = new Sale { LocationId = location.Id, RegisterId = register.Id, ShiftId = shift.Id, CashierId = "cashier-1", ClientSaleId = Guid.NewGuid(), OccurredAt = DateTime.UtcNow, Lines = [line] };
        context.Locations.Add(location);
        context.Products.Add(product);
        context.Registers.Add(register);
        context.Shifts.Add(shift);
        context.Sales.Add(sale);
        await context.SaveChangesAsync();
        var token = new CapturingReviewTokenService();
        var service = new InventoryX.Application.Services.AfterSaleReviewService(context, _db.TenantContext, token, new InventoryX.Application.Services.TaxCalculator());
        var request = new AfterSaleReviewRequest { SaleId = sale.Id, Lines = [new AfterSaleReviewLineRequest(line.Id, 1m, "Quarantine")] };
        var review = await service.ReviewAsync(request, CancellationToken.None);

        await service.ValidateReviewAsync(review.ReviewToken, request, CancellationToken.None);
        var alteredRequest = new AfterSaleReviewRequest { SaleId = sale.Id, Lines = [new AfterSaleReviewLineRequest(line.Id, 2m, "Quarantine")] };
        var alteredPayload = () => service.ValidateReviewAsync(review.ReviewToken, alteredRequest, CancellationToken.None);
        await alteredPayload.Should().ThrowAsync<ConflictException>();

        var payload = JsonSerializer.Deserialize<AfterSaleReviewTokenPayload>(token.LastProtectedPayload)!;
        token.UnprotectOverride = JsonSerializer.Serialize(payload with { ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1) });
        var expired = () => service.ValidateReviewAsync(review.ReviewToken, request, CancellationToken.None);
        await expired.Should().ThrowAsync<ConflictException>();

        token.UnprotectOverride = token.LastProtectedPayload;
        line.VariantId = Guid.NewGuid();
        var stale = () => service.ValidateReviewAsync(review.ReviewToken, request, CancellationToken.None);
        await stale.Should().ThrowAsync<ConflictException>();

        token.UnprotectOverride = JsonSerializer.Serialize(payload with { ActorId = "another-cashier" });
        var foreignActor = () => service.ValidateReviewAsync(review.ReviewToken, request, CancellationToken.None);
        await foreignActor.Should().ThrowAsync<ConflictException>();
        (await context.ReturnTransactions.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Already_returned_quantity_cannot_be_returned_again()
    {
        await using var context = _db.CreateContext();
        var location = new Location { Name = "Main" };
        var product = new Product { Name = "Sugar", SellingPrice = 10m };
        var register = new Register { Name = "Till", LocationId = location.Id };
        var shift = new Shift { RegisterId = register.Id, OpenedBy = "cashier-1", OpenedAt = DateTime.UtcNow };
        var line = new SaleLine
        {
            ProductId = product.Id,
            ProductName = "Sugar 1kg",
            Qty = 2m,
            QtyReturned = 2m,
            UnitPrice = 10m,
            LineTotal = 20m,
        };
        var sale = new Sale
        {
            LocationId = location.Id,
            RegisterId = register.Id,
            ShiftId = shift.Id,
            CashierId = "cashier-1",
            ClientSaleId = Guid.NewGuid(),
            OccurredAt = DateTime.UtcNow,
            Status = SaleStatus.Returned,
            Lines = [line],
        };
        context.Locations.Add(location);
        context.Products.Add(product);
        context.Registers.Add(register);
        context.Shifts.Add(shift);
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var act = () => ReturnProcessor.BuildReturnAsync(
            context,
            sale.Id,
            [new CreateReturnLineDto { SaleLineId = line.Id, Qty = 1m }],
            "Original",
            null,
            "Duplicate attempt",
            CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>();
        line.QtyReturned.Should().Be(2m);
        (await context.ReturnTransactions.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Arbitrary_authorized_by_text_does_not_satisfy_a_required_verified_approval()
    {
        await using var context = _db.CreateContext();
        context.Tenants.Add(new Tenant
        {
            Id = _db.TenantContext.TenantId!.Value,
            Name = "Test tenant",
            ReturnAuthorizationThreshold = 5m,
        });
        var location = new Location { Name = "Main" };
        var product = new Product { Name = "Sugar", SellingPrice = 10m };
        var register = new Register { Name = "Till", LocationId = location.Id };
        var shift = new Shift { RegisterId = register.Id, OpenedBy = "cashier-1", OpenedAt = DateTime.UtcNow };
        var line = new SaleLine { ProductId = product.Id, ProductName = "Sugar 1kg", Qty = 1m, UnitPrice = 10m, LineTotal = 10m };
        var sale = new Sale
        {
            LocationId = location.Id,
            RegisterId = register.Id,
            ShiftId = shift.Id,
            CashierId = "cashier-1",
            ClientSaleId = Guid.NewGuid(),
            OccurredAt = DateTime.UtcNow,
            Lines = [line],
        };
        context.Locations.Add(location);
        context.Products.Add(product);
        context.Registers.Add(register);
        context.Shifts.Add(shift);
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var act = () => ReturnProcessor.BuildReturnAsync(
            context,
            sale.Id,
            [new CreateReturnLineDto { SaleLineId = line.Id, Qty = 1m }],
            "Original",
            "manager@example.test",
            "Customer return",
            CancellationToken.None);

        await act.Should().ThrowAsync<ApprovalRequiredException>();
        line.QtyReturned.Should().Be(0m);
        (await context.ReturnTransactions.CountAsync()).Should().Be(0);
    }

    public void Dispose() => _db.Dispose();

    private sealed class CapturingReviewTokenService : InventoryX.Application.Services.IServices.IAfterSaleReviewTokenService
    {
        public string LastProtectedPayload { get; private set; } = string.Empty;
        public string? UnprotectOverride { get; set; }
        public string Protect(string payload) => LastProtectedPayload = payload;
        public string Unprotect(string token) => UnprotectOverride ?? token;
    }
}
