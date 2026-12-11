using FluentAssertions;
using InventoryX.Application.Commands.RequestHandlers.Tenancy;
using InventoryX.Application.Commands.Requests.Tenancy;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Catalog;
using InventoryX.Domain.Models.Inventory;
using InventoryX.Domain.Models.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Tests.Tenancy;

public sealed class UxSampleDataSafetyTests
{
    [Fact]
    public async Task Removal_preserves_ordinary_records_even_when_category_name_looks_like_sample()
    {
        var tenantId = Guid.NewGuid();
        using var db = new TestDb(tenantId, "owner");
        await using var context = db.CreateContext();
        context.Tenants.Add(new Tenant { Id = tenantId, Name = "Shop" });
        var ordinaryCategory = new Category { Name = "Sample - Customer favourites" };
        var ordinaryProduct = new Product
        {
            Name = "Customer product",
            Sku = "CUSTOM-001",
            Category = ordinaryCategory,
            SellingPrice = 12m,
            CostPrice = 7m,
        };
        var locationId = Guid.NewGuid();
        context.Products.Add(ordinaryProduct);
        context.StockLevels.Add(new StockLevel { ProductId = ordinaryProduct.Id, LocationId = locationId, QtyOnHand = 4m });
        context.StockMovements.Add(new StockMovement
        {
            ProductId = ordinaryProduct.Id,
            LocationId = locationId,
            Type = MovementType.Adjustment,
            QtyDelta = 4m,
            OccurredAt = DateTime.UtcNow,
        });
        await context.SaveChangesAsync();

        await new LoadSampleDataCommandHandler(context, db.TenantContext)
            .Handle(new LoadSampleDataCommand(), CancellationToken.None);
        await new RemoveSampleDataCommandHandler(context, db.TenantContext)
            .Handle(new RemoveSampleDataCommand(), CancellationToken.None);

        (await context.Products.AnyAsync(p => p.Sku == "CUSTOM-001" && !p.IsSampleData)).Should().BeTrue();
        (await context.Categories.AnyAsync(c => c.Id == ordinaryCategory.Id)).Should().BeTrue();
        (await context.Products.AnyAsync(p => p.IsSampleData)).Should().BeFalse();
        (await context.StockLevels.AnyAsync(s => s.ProductId == ordinaryProduct.Id && s.QtyOnHand == 4m)).Should().BeTrue();
        (await context.StockMovements.AnyAsync(m => m.ProductId == ordinaryProduct.Id && m.QtyDelta == 4m)).Should().BeTrue();
    }

    [Fact]
    public async Task Removal_is_safe_to_retry_and_keeps_sample_flag_false()
    {
        var tenantId = Guid.NewGuid();
        using var db = new TestDb(tenantId, "owner");
        await using var context = db.CreateContext();
        context.Tenants.Add(new Tenant { Id = tenantId, Name = "Shop", SampleDataLoaded = true });
        await context.SaveChangesAsync();
        var handler = new RemoveSampleDataCommandHandler(context, db.TenantContext);

        await handler.Handle(new RemoveSampleDataCommand(), CancellationToken.None);
        await handler.Handle(new RemoveSampleDataCommand(), CancellationToken.None);

        (await context.Tenants.SingleAsync()).SampleDataLoaded.Should().BeFalse();
    }

    [Fact]
    public async Task Wrong_tenant_cannot_remove_another_tenants_sample_records()
    {
        var tenantId = Guid.NewGuid();
        using var db = new TestDb(tenantId, "owner");
        await using var context = db.CreateContext();
        context.Tenants.Add(new Tenant { Id = tenantId, Name = "Shop", SampleDataLoaded = true });
        context.Products.Add(new Product { Name = "Sample item", Sku = "SAMPLE-X", IsSampleData = true });
        await context.SaveChangesAsync();
        var otherTenant = new TestTenantContext { TenantId = Guid.NewGuid(), UserId = "other" };
        await using var otherContext = db.CreateContext(otherTenant);

        var act = () => new RemoveSampleDataCommandHandler(otherContext, otherTenant)
            .Handle(new RemoveSampleDataCommand(), CancellationToken.None);

        await act.Should().ThrowAsync<Exception>();
        (await context.Products.AnyAsync(p => p.Sku == "SAMPLE-X")).Should().BeTrue();
    }
}
