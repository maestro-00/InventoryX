using System.Data.Common;
using FluentAssertions;
using InventoryX.Application.Commands.RequestHandlers.Purchasing;
using InventoryX.Application.Commands.Requests.Purchasing;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Queries.RequestHandlers.Purchasing;
using InventoryX.Application.Queries.Requests.Purchasing;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Catalog;
using InventoryX.Domain.Models.Inventory;
using InventoryX.Domain.Models.Purchasing;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace InventoryX.Application.Tests;

public sealed class UxPurchasingHandlerTests : IDisposable
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly TestDb _db;

    public UxPurchasingHandlerTests()
    {
        _db = new TestDb(_tenantId, "purchasing-manager");
        _db.TenantContext.Role = "Manager";
        _db.TenantContext.LocationScope = "*";
    }

    [Fact]
    public async Task Receipt_cannot_receive_more_than_the_order_line_outstanding_quantity()
    {
        await using var context = _db.CreateContext();
        var (order, line, location) = await SeedOrderAsync(context);
        var handler = new RecordGoodsReceiptCommandHandler(context, new StockLedger(context), _db.TenantContext, PurchasingAccess(context));

        var act = () => handler.Handle(new RecordGoodsReceiptCommand
        {
            PurchaseOrderId = order.Id,
            LocationId = location.Id,
            Lines = [new GoodsReceiptLineInput(line.Id, 3m, 0m, 5m, null, null)],
        }, CancellationToken.None);

        await act.Should().ThrowAsync<FluentValidation.ValidationException>();
        (await context.GoodsReceipts.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Receipt_maps_each_submitted_purchase_order_line_to_its_own_stock_movement()
    {
        await using var context = _db.CreateContext();
        var (order, firstLine, location) = await SeedOrderAsync(context);
        var secondProduct = new Product { Name = "Beans", SellingPrice = 9m };
        var secondLine = new PurchaseOrderLine
        {
            PurchaseOrderId = order.Id,
            ProductId = secondProduct.Id,
            Description = secondProduct.Name,
            OrderedQty = 3m,
            UnitCost = 7m,
        };
        context.AddRange(secondProduct, secondLine);
        await context.SaveChangesAsync();

        var result = await new RecordGoodsReceiptCommandHandler(context, new StockLedger(context), _db.TenantContext, PurchasingAccess(context))
            .Handle(new RecordGoodsReceiptCommand
            {
                PurchaseOrderId = order.Id,
                LocationId = location.Id,
                Lines = [
                    new GoodsReceiptLineInput(firstLine.Id, 1m, 0m, 5m, null, null),
                    new GoodsReceiptLineInput(secondLine.Id, 2m, 0m, 7m, null, null),
                ],
            }, CancellationToken.None);

        result.Lines.Select(line => line.PurchaseOrderLineId).Should().BeEquivalentTo(new[] { firstLine.Id, secondLine.Id });
        (await context.StockMovements.CountAsync()).Should().Be(2);
        (await context.StockMovements.OrderBy(item => item.ProductId).Select(item => item.QtyDelta).ToListAsync())
            .Should().BeEquivalentTo(new[] { 1m, 2m });
    }

    [Fact]
    public async Task Saved_order_detail_returns_named_lines_version_actions_and_related_receipt_history()
    {
        await using var context = _db.CreateContext();
        var (order, line, location) = await SeedOrderAsync(context);
        var receipt = await new RecordGoodsReceiptCommandHandler(context, new StockLedger(context), _db.TenantContext, PurchasingAccess(context))
            .Handle(new RecordGoodsReceiptCommand
            {
                PurchaseOrderId = order.Id,
                LocationId = location.Id,
                Lines = [new GoodsReceiptLineInput(line.Id, 1m, 0m, 5m, null, null)],
            }, CancellationToken.None);

        var detail = await new GetPurchaseOrderDetailQueryHandler(context, _db.TenantContext)
            .Handle(new GetPurchaseOrderDetailQuery(order.Id), CancellationToken.None);

        detail.Lines.Should().ContainSingle(item => item.Id == line.Id && item.Description == "Rice" && item.OutstandingQty == 1m);
        detail.AllowedActions.Should().Contain("receive");
        detail.Receipts.Should().ContainSingle(item => item.Id == receipt.Id);
        detail.Version.Should().NotBeNull();
        var relatedReceipts = await new GetPurchaseOrderReceiptsQueryHandler(context, _db.TenantContext).Handle(
            new GetPurchaseOrderReceiptsQuery { PurchaseOrderId = order.Id }, CancellationToken.None);
        relatedReceipts.Items.Should().ContainSingle(item => item.Id == receipt.Id);
        var receiptDetail = await new GetGoodsReceiptDetailQueryHandler(context, _db.TenantContext).Handle(
            new GetGoodsReceiptDetailQuery(receipt.Id), CancellationToken.None);
        receiptDetail.Lines.Should().ContainSingle(item => item.ProductName == "Rice" && item.AcceptedQty == 1m);
    }

    [Fact]
    public async Task Supplier_invoice_list_and_detail_return_complete_named_lines_and_variance()
    {
        await using var context = _db.CreateContext();
        var (order, line, _) = await SeedOrderAsync(context);
        var invoice = await new RecordSupplierInvoiceCommandHandler(context, _db.TenantContext, PurchasingAccess(context)).Handle(new RecordSupplierInvoiceCommand
        {
            SupplierId = order.SupplierId,
            PurchaseOrderId = order.Id,
            InvoiceNumber = "INV-ORDER-1",
            InvoiceDate = DateTime.UtcNow,
            Lines = [new SupplierInvoiceLineInput(line.ProductId, null, 2m, 6m)],
        }, CancellationToken.None);

        var list = await new GetSupplierInvoicesQueryHandler(context, _db.TenantContext).Handle(
            new GetSupplierInvoicesQuery { PurchaseOrderId = order.Id }, CancellationToken.None);
        var detail = await new GetSupplierInvoiceDetailQueryHandler(context, _db.TenantContext).Handle(
            new GetSupplierInvoiceDetailQuery(invoice.Id), CancellationToken.None);

        list.TotalCount.Should().Be(1);
        list.Items.Single().InvoiceNumber.Should().Be("INV-ORDER-1");
        detail.TotalAmount.Should().Be(12m);
        detail.Lines.Should().ContainSingle(item => item.ProductName == "Rice" && item.VarianceAmount == 1m && item.HasVariance);
    }

    [Fact]
    public async Task Landed_cost_allocation_is_saved_as_reopenable_history_with_all_line_costs()
    {
        await using var context = _db.CreateContext();
        var (order, line, location) = await SeedOrderAsync(context);
        var receipt = await new RecordGoodsReceiptCommandHandler(context, new StockLedger(context), _db.TenantContext, PurchasingAccess(context))
            .Handle(new RecordGoodsReceiptCommand
            {
                PurchaseOrderId = order.Id,
                LocationId = location.Id,
                Lines = [new GoodsReceiptLineInput(line.Id, 2m, 0m, 5m, null, null)],
            }, CancellationToken.None);
        await new AllocateLandedCostsCommandHandler(context, _db.TenantContext, PurchasingAccess(context)).Handle(
            new AllocateLandedCostsCommand { GoodsReceiptId = receipt.Id, CostType = "Freight", TotalAmount = 10m },
            CancellationToken.None);

        var history = await new GetLandedCostHistoryQueryHandler(context, _db.TenantContext).Handle(
            new GetLandedCostHistoryQuery { GoodsReceiptId = receipt.Id }, CancellationToken.None);

        history.TotalCount.Should().Be(1);
        history.Items.Single().TotalAmount.Should().Be(10m);
        history.Items.Single().Lines.Should().ContainSingle(item =>
            item.GoodsReceiptLineId == receipt.Lines.Single().Id && item.AllocatedAmount == 10m && item.UnitCostBefore == 5m && item.UnitCostAfter == 10m);
    }

    [Fact]
    public async Task Receipt_rejects_a_same_tenant_delivery_location_outside_the_actor_scope()
    {
        await using var context = _db.CreateContext();
        var (order, line, location) = await SeedOrderAsync(context);
        _db.TenantContext.LocationScope = Guid.NewGuid().ToString("D");
        var handler = new RecordGoodsReceiptCommandHandler(context, new StockLedger(context), _db.TenantContext, PurchasingAccess(context));

        var act = () => handler.Handle(new RecordGoodsReceiptCommand
        {
            PurchaseOrderId = order.Id,
            LocationId = location.Id,
            Lines = [new GoodsReceiptLineInput(line.Id, 1m, 0m, 5m, null, null)],
        }, CancellationToken.None);

        var error = await act.Should().ThrowAsync<CustomException>();
        error.Which.StatusCode.Should().Be(403);
        (await context.GoodsReceipts.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Purchasing_handlers_reject_non_manager_roles_before_writing()
    {
        await using var context = _db.CreateContext();
        var (order, _, location) = await SeedOrderAsync(context);
        _db.TenantContext.Role = "Cashier";

        var create = () => new PurchaseOrderCommandHandler(context, _db.TenantContext, PurchasingAccess(context)).Handle(
            new CreatePurchaseOrderCommand
            {
                SupplierId = order.SupplierId,
                DeliverToLocationId = location.Id,
                Lines = [new PurchaseOrderLineInput(Guid.NewGuid(), null, "Other", 1m, 2m)],
            }, CancellationToken.None);
        var receipt = () => new RecordGoodsReceiptCommandHandler(context, new StockLedger(context), _db.TenantContext, PurchasingAccess(context)).Handle(
            new RecordGoodsReceiptCommand
            {
                PurchaseOrderId = order.Id,
                LocationId = location.Id,
                Lines = [new GoodsReceiptLineInput(order.Lines.Single().Id, 1m, 0m, 5m, null, null)],
            }, CancellationToken.None);

        (await create.Should().ThrowAsync<CustomException>()).Which.StatusCode.Should().Be(403);
        (await receipt.Should().ThrowAsync<CustomException>()).Which.StatusCode.Should().Be(403);
        (await context.PurchaseOrders.CountAsync()).Should().Be(1);
        (await context.GoodsReceipts.CountAsync()).Should().Be(0);
        (await context.StockMovements.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Manager_role_without_manage_purchasing_capability_cannot_record_a_receipt()
    {
        await using var context = _db.CreateContext();
        var (order, line, location) = await SeedOrderAsync(context);
        var access = TestPosAccess.For(context, _db.TenantContext, "Manager", Permission.Sell);
        var handler = new RecordGoodsReceiptCommandHandler(context, new StockLedger(context), _db.TenantContext, access);

        var act = () => handler.Handle(new RecordGoodsReceiptCommand
        {
            PurchaseOrderId = order.Id,
            LocationId = location.Id,
            Lines = [new GoodsReceiptLineInput(line.Id, 1m, 0m, 5m, null, null)],
        }, CancellationToken.None);

        (await act.Should().ThrowAsync<CustomException>()).Which.StatusCode.Should().Be(403);
        (await context.GoodsReceipts.CountAsync()).Should().Be(0);
        (await context.StockMovements.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Saved_purchasing_reads_reject_same_tenant_records_outside_location_scope()
    {
        await using var context = _db.CreateContext();
        var (order, line, location) = await SeedOrderAsync(context);
        var invoice = await new RecordSupplierInvoiceCommandHandler(context, _db.TenantContext, PurchasingAccess(context)).Handle(new RecordSupplierInvoiceCommand
        {
            SupplierId = order.SupplierId,
            PurchaseOrderId = order.Id,
            InvoiceNumber = "INV-SCOPE",
            InvoiceDate = DateTime.UtcNow,
            Lines = [new SupplierInvoiceLineInput(line.ProductId, null, 1m, 5m)],
        }, CancellationToken.None);
        _db.TenantContext.LocationScope = Guid.NewGuid().ToString("D");

        var orderRead = () => new GetPurchaseOrderDetailQueryHandler(context, _db.TenantContext)
            .Handle(new GetPurchaseOrderDetailQuery(order.Id), CancellationToken.None);
        var invoiceRead = () => new GetSupplierInvoiceDetailQueryHandler(context, _db.TenantContext)
            .Handle(new GetSupplierInvoiceDetailQuery(invoice.Id), CancellationToken.None);
        var invoiceList = () => new GetSupplierInvoicesQueryHandler(context, _db.TenantContext)
            .Handle(new GetSupplierInvoicesQuery { SupplierId = order.SupplierId }, CancellationToken.None);

        (await orderRead.Should().ThrowAsync<CustomException>()).Which.StatusCode.Should().Be(403);
        (await invoiceRead.Should().ThrowAsync<CustomException>()).Which.StatusCode.Should().Be(403);
        (await invoiceList()).TotalCount.Should().Be(0);
    }

    [Fact]
    public async Task Purchase_order_update_checks_location_before_validating_submitted_catalog_lines()
    {
        await using var context = _db.CreateContext();
        var (order, _, _) = await SeedOrderAsync(context);
        _db.TenantContext.LocationScope = Guid.NewGuid().ToString("D");

        var act = () => new PurchaseOrderCommandHandler(context, _db.TenantContext, PurchasingAccess(context)).Handle(new UpdatePurchaseOrderCommand
        {
            Id = order.Id,
            ExpectedRowVersion = order.RowVersion,
            Lines = [new PurchaseOrderLineInput(Guid.NewGuid(), null, "Unseen product", 1m, 1m)],
        }, CancellationToken.None);

        (await act.Should().ThrowAsync<CustomException>()).Which.StatusCode.Should().Be(403);
        (await context.PurchaseOrders.SingleAsync()).Lines.Should().ContainSingle(line => line.Id == order.Lines.Single().Id);
    }

    [Fact]
    public async Task Invoice_supplier_must_match_the_saved_purchase_order_supplier()
    {
        await using var context = _db.CreateContext();
        var (order, line, _) = await SeedOrderAsync(context);
        var unrelatedSupplier = new Supplier { Name = "Different supplier" };
        context.Suppliers.Add(unrelatedSupplier);
        await context.SaveChangesAsync();

        var act = () => new RecordSupplierInvoiceCommandHandler(context, _db.TenantContext, PurchasingAccess(context)).Handle(new RecordSupplierInvoiceCommand
        {
            SupplierId = unrelatedSupplier.Id,
            PurchaseOrderId = order.Id,
            InvoiceNumber = "INV-1",
            InvoiceDate = DateTime.UtcNow,
            Lines = [new SupplierInvoiceLineInput(line.ProductId, null, 1m, 5m)],
        }, CancellationToken.None);

        await act.Should().ThrowAsync<FluentValidation.ValidationException>();
        (await context.SupplierInvoices.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Purchase_order_create_and_update_reject_missing_products_and_mismatched_variants()
    {
        await using var context = _db.CreateContext();
        var (order, _, location) = await SeedOrderAsync(context);
        var handler = new PurchaseOrderCommandHandler(context, _db.TenantContext, PurchasingAccess(context));
        var missingProduct = Guid.NewGuid();

        var create = () => handler.Handle(new CreatePurchaseOrderCommand
        {
            SupplierId = order.SupplierId,
            DeliverToLocationId = location.Id,
            Lines = [new PurchaseOrderLineInput(missingProduct, null, "Missing", 1m, 2m)],
        }, CancellationToken.None);
        await create.Should().ThrowAsync<NotFoundException>();

        var unrelatedProduct = new Product { Name = "Unrelated", SellingPrice = 1m };
        var variant = new InventoryX.Domain.Models.Catalog.ProductVariant
        {
            ProductId = unrelatedProduct.Id,
            AttributeValues = "{}",
        };
        var draftOrder = new PurchaseOrder
        {
            SupplierId = order.SupplierId,
            DeliverToLocationId = location.Id,
            Lines = [new PurchaseOrderLine
            {
                ProductId = order.Lines.Single().ProductId,
                Description = "Rice",
                OrderedQty = 2m,
                UnitCost = 5m,
            }],
        };
        context.AddRange(unrelatedProduct, variant, draftOrder);
        await context.SaveChangesAsync();
        var update = () => handler.Handle(new UpdatePurchaseOrderCommand
        {
            Id = draftOrder.Id,
            ExpectedRowVersion = draftOrder.RowVersion,
            Lines = [new PurchaseOrderLineInput(draftOrder.Lines.Single().ProductId, variant.Id, "Rice variant", 2m, 5m)],
        }, CancellationToken.None);

        await update.Should().ThrowAsync<FluentValidation.ValidationException>();
        (await context.PurchaseOrders.SingleAsync(item => item.Id == draftOrder.Id)).Lines
            .Should().ContainSingle(line => line.ProductId == draftOrder.Lines.Single().ProductId);
    }

    [Fact]
    public async Task Invoice_landed_cost_and_cancel_handlers_reject_out_of_scope_orders_without_effects()
    {
        await using var context = _db.CreateContext();
        var (order, line, location) = await SeedOrderAsync(context);
        var receipt = await new RecordGoodsReceiptCommandHandler(context, new StockLedger(context), _db.TenantContext, PurchasingAccess(context))
            .Handle(new RecordGoodsReceiptCommand
            {
                PurchaseOrderId = order.Id,
                LocationId = location.Id,
                Lines = [new GoodsReceiptLineInput(line.Id, 1m, 0m, 5m, null, null)],
            }, CancellationToken.None);
        _db.TenantContext.LocationScope = Guid.NewGuid().ToString("D");

        var invoice = () => new RecordSupplierInvoiceCommandHandler(context, _db.TenantContext, PurchasingAccess(context)).Handle(new RecordSupplierInvoiceCommand
        {
            SupplierId = order.SupplierId,
            PurchaseOrderId = order.Id,
            InvoiceNumber = "INV-OUT-OF-SCOPE",
            InvoiceDate = DateTime.UtcNow,
            Lines = [new SupplierInvoiceLineInput(line.ProductId, null, 1m, 5m)],
        }, CancellationToken.None);
        var cost = () => new AllocateLandedCostsCommandHandler(context, _db.TenantContext, PurchasingAccess(context)).Handle(
            new AllocateLandedCostsCommand { GoodsReceiptId = receipt.Id, CostType = "Freight", TotalAmount = 1m }, CancellationToken.None);
        var cancel = () => new CancelPurchaseOrderCommandHandler(context, _db.TenantContext, PurchasingAccess(context)).Handle(
            new CancelPurchaseOrderCommand(order.Id, "Supplier unavailable"), CancellationToken.None);

        (await invoice.Should().ThrowAsync<CustomException>()).Which.StatusCode.Should().Be(403);
        (await cost.Should().ThrowAsync<CustomException>()).Which.StatusCode.Should().Be(403);
        (await cancel.Should().ThrowAsync<CustomException>()).Which.StatusCode.Should().Be(403);
        (await context.SupplierInvoices.CountAsync()).Should().Be(0);
        (await context.LandedCostAllocations.CountAsync()).Should().Be(0);
        (await context.PurchaseOrders.SingleAsync()).Status.Should().Be(PurchaseOrderStatus.PartiallyReceived);
    }

    [Fact]
    public async Task Supplier_invoice_list_batches_product_projection_for_the_page()
    {
        var counter = new QueryCountingInterceptor();
        await using var context = _db.CreateContext(additionalInterceptor: counter);
        var (order, line, _) = await SeedOrderAsync(context);
        for (var index = 0; index < 6; index++)
        {
            context.SupplierInvoices.Add(new SupplierInvoice
            {
                SupplierId = order.SupplierId,
                PurchaseOrderId = order.Id,
                InvoiceNumber = $"INV-{index}",
                InvoiceDate = DateTime.UtcNow.AddMinutes(index),
                Lines = [new SupplierInvoiceLine { ProductId = line.ProductId, Qty = 1m, UnitPrice = 5m }],
            });
        }
        await context.SaveChangesAsync();
        counter.Reset();

        var result = await new GetSupplierInvoicesQueryHandler(context, _db.TenantContext).Handle(
            new GetSupplierInvoicesQuery { SupplierId = order.SupplierId, Page = 1, PageSize = 6 }, CancellationToken.None);

        result.Items.Should().HaveCount(6);
        result.Items.Should().OnlyContain(invoice => invoice.Lines.Single().ProductName == "Rice");
        counter.ReaderCommands.Should().BeLessThanOrEqualTo(3);
    }

    private InventoryX.Application.Services.IServices.IPosAccess PurchasingAccess(InventoryX.Infrastructure.Data.AppDbContext context)
    {
        var role = _db.TenantContext.Role ?? "Manager";
        var permissions = role == "Manager" ? Permission.ManagePurchasing | Permission.ViewProfit : Permission.None;
        return TestPosAccess.For(context, _db.TenantContext, role, permissions);
    }

    private async Task<(PurchaseOrder Order, PurchaseOrderLine Line, Location Location)> SeedOrderAsync(
        InventoryX.Infrastructure.Data.AppDbContext context)
    {
        context.Tenants.Add(new Tenant { Id = _tenantId, Name = "Purchasing test" });
        var supplier = new Supplier { Name = "Primary supplier" };
        var location = new Location { Name = "Receiving location" };
        var product = new Product { Name = "Rice", SellingPrice = 8m };
        var order = new PurchaseOrder
        {
            Supplier = supplier,
            SupplierId = supplier.Id,
            DeliverToLocationId = location.Id,
            Lines = [new PurchaseOrderLine { ProductId = product.Id, Description = product.Name, OrderedQty = 2m, UnitCost = 5m }],
        };
        order.Submit(false, DateTime.UtcNow);
        context.AddRange(location, product, order);
        await context.SaveChangesAsync();
        return (order, order.Lines.Single(), location);
    }

    public void Dispose() => _db.Dispose();

    private sealed class QueryCountingInterceptor : DbCommandInterceptor
    {
        public int ReaderCommands { get; private set; }
        public void Reset() => ReaderCommands = 0;
        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            ReaderCommands++;
            return result;
        }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            ReaderCommands++;
            return ValueTask.FromResult(result);
        }
    }
}
