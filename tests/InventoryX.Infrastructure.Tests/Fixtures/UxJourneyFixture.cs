using System.Globalization;
using InventoryX.Application.Commands.Requests.Selling;
using InventoryX.Domain.Models;
using InventoryX.Domain.Models.Catalog;
using InventoryX.Domain.Models.Inventory;
using InventoryX.Domain.Models.Purchasing;
using InventoryX.Domain.Models.Selling;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.Data;
using InventoryX.Infrastructure.Data.Seed;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Infrastructure.Tests.Fixtures;

/// <summary>
/// Deterministic records for disposable provider databases. IDs match ux-journeys.ts.
/// Does not provision credentials or call any payment provider. Seed with an unscoped
/// test context; exercise handlers through separately scoped contexts afterwards.
/// </summary>
public static class UxJourneyFixture
{
    public static readonly DateTime Now = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
    public static readonly string[] Roles = ["Owner", "Administrator", "Manager", "Cashier", "StockClerk", "ReadOnly"];

    public static Guid Id(int tenant, int kind, int index = 1)
    {
        if (tenant is < 1 or > 2 || kind is < 0 or > 65535 || index < 1)
            throw new ArgumentOutOfRangeException(nameof(index));
        return Guid.Parse(string.Create(CultureInfo.InvariantCulture, $"{tenant:x8}-{kind:x4}-4000-8000-{index:x12}"));
    }

    public static IEnumerable<Product> Products(int count = 100_000, int tenant = 1)
    {
        if (count is < 1 or > 100_000) throw new ArgumentOutOfRangeException(nameof(count));
        for (var index = 1; index <= count; index++)
            yield return new Product
            {
                Id = Id(tenant, 3, index),
                TenantId = Id(tenant, 1),
                Name = $"UX {tenant} product {index:D6}",
                Sku = $"UX-{tenant}-{index:D6}",
                Barcode = $"{tenant}{index:D12}",
                SellingPrice = 10m,
                CostPrice = 6m,
                TrackingMode = index == 2 ? TrackingMode.Variant : index == 3 ? TrackingMode.Batch : TrackingMode.Simple,
                VariantAttributes = index == 2 ? "[\"Size\"]" : null,
                CreatedAt = Now,
            };
    }

    public static IEnumerable<CreateSaleCommand> OfflineSales(int tenant = 1)
    {
        for (var index = 1; index <= 100; index++)
            yield return new CreateSaleCommand
            {
                ClientSaleId = Id(tenant, 21, index),
                RegisterId = Id(tenant, 6),
                ShiftId = Id(tenant, 7),
                OccurredAt = Now.AddSeconds(index - 1),
                OfflineOrigin = true,
                AcceptHistoricalFiscalSnapshot = true,
                Lines = [new() { ProductId = Id(tenant, 3), Qty = 1m, UnitPrice = 10m, TaxComponentsJson = "[]" }],
                Payments = [new() { Tender = "Cash", Amount = 10m }],
            };
    }

    public static async Task SeedAsync(AppDbContext context, int productCount = 251, CancellationToken cancellationToken = default)
    {
        if (context.CurrentTenantId is not null)
            throw new InvalidOperationException("Seed the two-tenant fixture only with an unscoped disposable test context.");
        if (productCount is < 251 or > 100_000) throw new ArgumentOutOfRangeException(nameof(productCount));
        await RoleSeeder.SeedAsync(context, cancellationToken);
        await PlanSeeder.SeedAsync(context, cancellationToken);
        var roles = await context.AppRoles.ToDictionaryAsync(role => role.Name, cancellationToken);
        var plans = await context.PlanDefinitions.ToDictionaryAsync(plan => plan.Tier, cancellationToken);

        for (var tenant = 1; tenant <= 2; tenant++)
        {
            var tenantId = Id(tenant, 1);
            context.Tenants.Add(new Tenant { Id = tenantId, Name = $"UX tenant {tenant}", CreatedAt = Now });
            for (var location = 1; location <= 3; location++)
                context.Locations.Add(new Location
                {
                    Id = Id(tenant, 2, location),
                    TenantId = tenantId,
                    Name = location == 3 ? "Restricted warehouse" : $"UX location {location}",
                    CreatedAt = Now,
                });
            for (var roleIndex = 0; roleIndex < Roles.Length; roleIndex++)
            {
                var role = Roles[roleIndex];
                context.Users.Add(new User
                {
                    Id = Id(tenant, 10, roleIndex + 1).ToString(),
                    TenantId = tenantId,
                    Name = $"UX {tenant} {role}",
                    UserName = $"ux-{tenant}-{role.ToLowerInvariant()}@example.test",
                    NormalizedUserName = $"UX-{tenant}-{role.ToUpperInvariant()}@EXAMPLE.TEST",
                    Email = $"ux-{tenant}-{role.ToLowerInvariant()}@example.test",
                    NormalizedEmail = $"UX-{tenant}-{role.ToUpperInvariant()}@EXAMPLE.TEST",
                    EmailConfirmed = true,
                    RoleId = roles[role].Id,
                    IsOwner = role == "Owner",
                    LocationScope = $"{Id(tenant, 2, 1)},{Id(tenant, 2, 2)}",
                    Status = UserStatus.Active,
                });
            }
            // Save catalogue in bounded chunks, including the 100,000-product profile.
            foreach (var chunk in Products(productCount, tenant).Chunk(1000))
            {
                context.Products.AddRange(chunk);
                await context.SaveChangesAsync(cancellationToken);
                foreach (var product in chunk) context.Entry(product).State = EntityState.Detached;
            }
            context.ProductVariants.Add(new ProductVariant
            {
                Id = Id(tenant, 4),
                TenantId = tenantId,
                ProductId = Id(tenant, 3, 2),
                AttributeValues = "{\"Size\":\"M\"}",
                Sku = $"UX-{tenant}-VAR-M",
                Barcode = $"{tenant}999999999999",
                CreatedAt = Now,
            });
            context.Batches.Add(new Batch
            {
                Id = Id(tenant, 5),
                TenantId = tenantId,
                ProductId = Id(tenant, 3, 3),
                BatchNumber = $"UX-{tenant}-BATCH",
                ReceivedAt = Now.AddDays(-1),
                ExpiresAt = Now.AddDays(30),
                UnitCost = 6m,
            });
            context.Registers.Add(new Register { Id = Id(tenant, 6), TenantId = tenantId, LocationId = Id(tenant, 2), Name = "UX till" });
            context.Shifts.Add(new Shift
            {
                Id = Id(tenant, 7),
                TenantId = tenantId,
                RegisterId = Id(tenant, 6),
                OpenedBy = Id(tenant, 10, 4).ToString(),
                OpenedAt = Now.AddHours(-1),
                OpeningFloat = 100m,
            });
            var sale = new Sale
            {
                Id = Id(tenant, 8),
                TenantId = tenantId,
                ClientSaleId = Id(tenant, 20),
                LocationId = Id(tenant, 2),
                RegisterId = Id(tenant, 6),
                ShiftId = Id(tenant, 7),
                CashierId = Id(tenant, 10, 4).ToString(),
                Status = SaleStatus.PartiallyReturned,
                OccurredAt = Now,
                Subtotal = 90m,
                GrandTotal = 90m,
            };
            var count = new StockCount
            {
                Id = Id(tenant, 11),
                TenantId = tenantId,
                LocationId = Id(tenant, 2),
                Scope = StockCountScope.Full,
                Status = StockCountStatus.Counting,
                OpenedAt = Now
            };
            var transfer = new StockTransfer
            {
                Id = Id(tenant, 13),
                TenantId = tenantId,
                FromLocationId = Id(tenant, 2),
                ToLocationId = Id(tenant, 2, 2),
                Status = StockTransferStatus.Dispatched
            };
            for (var line = 1; line <= 3; line++)
            {
                Guid? variantId = line == 2 ? Id(tenant, 4) : null;
                Guid? batchId = line == 3 ? Id(tenant, 5) : null;
                sale.Lines.Add(new SaleLine
                {
                    Id = Id(tenant, 9, line),
                    TenantId = tenantId,
                    SaleId = sale.Id,
                    ProductId = Id(tenant, 3, line),
                    VariantId = variantId,
                    BatchId = batchId,
                    ProductName = $"UX {tenant} product {line:D6}",
                    Qty = 3m,
                    QtyReturned = line == 3 ? 1m : 0m,
                    UnitPrice = 10m,
                    LineTotal = 30m
                });
                count.Lines.Add(new StockCountLine
                {
                    Id = Id(tenant, 12, line),
                    TenantId = tenantId,
                    StockCountId = count.Id,
                    ProductId = Id(tenant, 3, line),
                    VariantId = variantId,
                    BatchId = batchId,
                    ExpectedQty = 1000m,
                    CountedQty = line == 1 ? 0m : null,
                    UnitCost = 6m,
                    VarianceQty = line == 1 ? -1000m : 0m,
                    VarianceValue = line == 1 ? -6000m : 0m
                });
                transfer.Lines.Add(new StockTransferLine
                {
                    Id = Id(tenant, 14, line),
                    TenantId = tenantId,
                    StockTransferId = transfer.Id,
                    ProductId = Id(tenant, 3, line),
                    VariantId = variantId,
                    BatchId = batchId,
                    QtyDispatched = 10m
                });
                context.StockLevels.Add(new StockLevel
                {
                    Id = Id(tenant, 15, line),
                    TenantId = tenantId,
                    ProductId = Id(tenant, 3, line),
                    VariantId = variantId,
                    BatchId = batchId,
                    LocationId = Id(tenant, 2),
                    QtyOnHand = 1000m,
                    AvgUnitCost = 6m
                });
            }
            sale.Payments.Add(new SalePayment { Id = Id(tenant, 16), TenantId = tenantId, SaleId = sale.Id, Tender = TenderType.Cash, Amount = 90m });
            context.Sales.Add(sale);
            context.StockCounts.Add(count);
            context.StockTransfers.Add(transfer);
            var subscription = new Subscription
            {
                Id = Id(tenant, 17),
                TenantId = tenantId,
                PlanDefinitionId = plans[tenant == 1 ? PlanTier.Professional : PlanTier.Free].Id,
                Status = SubscriptionStatus.Active,
                CurrentPeriodStart = Now.AddDays(-1),
                CurrentPeriodEnd = Now.AddDays(29),
                BillingAnchor = Now.AddDays(-1)
            };
            context.Subscriptions.Add(subscription);
            for (var state = 1; state <= 3; state++)
            {
                var intent = new PaymentIntent
                {
                    Id = Id(tenant, 18, state),
                    TenantId = tenantId,
                    SubscriptionId = subscription.Id,
                    Purpose = PaymentIntentPurpose.MethodVerification,
                    IdempotencyKey = $"ux-{tenant}-payment-{state}",
                    RequestHash = $"ux-fixture-{state}",
                    BaseAmount = 1m,
                    TotalAmount = 1m,
                    QuoteExpiresAt = Now.AddMinutes(30),
                    CreatedAt = Now
                };
                var attempt = new PaymentAttempt
                {
                    Id = Id(tenant, 19, state),
                    TenantId = tenantId,
                    PaymentIntentId = intent.Id,
                    Reference = $"ux-{tenant}-attempt-{state}",
                    Amount = 1m,
                    Status = PaymentAttemptStatus.AwaitingApproval,
                    InitiatedAt = Now
                };
                if (state == 2) { intent.MarkFailed(); attempt.MarkFailed(Now, "declined"); }
                if (state == 3) { intent.MarkSucceeded(Now); attempt.MarkSucceeded(Now); }
                context.PaymentIntents.Add(intent);
                context.PaymentAttempts.Add(attempt);
            }
            var supplier = new Supplier { Id = Id(tenant, 22), TenantId = tenantId, Name = $"UX supplier {tenant}", Currency = "GHS" };
            context.Suppliers.Add(supplier);
            var order = new PurchaseOrder { Id = Id(tenant, 23), TenantId = tenantId, SupplierId = supplier.Id, DeliverToLocationId = Id(tenant, 2) };
            for (var line = 1; line <= 3; line++)
                order.Lines.Add(new PurchaseOrderLine
                {
                    Id = Id(tenant, 24, line),
                    TenantId = tenantId,
                    PurchaseOrderId = order.Id,
                    ProductId = Id(tenant, 3, line),
                    VariantId = line == 2 ? Id(tenant, 4) : null,
                    Description = $"UX order line {line}",
                    OrderedQty = 10m,
                    ReceivedQty = line == 2 ? 4m : 0m,
                    DamagedQty = line == 2 ? 1m : 0m,
                    UnitCost = 6m
                });
            order.Submit(false, Now);
            order.MarkPartiallyReceived();
            context.PurchaseOrders.Add(order);
            await context.SaveChangesAsync(cancellationToken);
        }
    }
}
