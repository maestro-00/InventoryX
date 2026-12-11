using FluentAssertions;
using InventoryX.Application.Queries.RequestHandlers.Catalog;
using InventoryX.Application.Queries.Requests.Catalog;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Catalog;

namespace InventoryX.Application.Tests.Catalog;

public sealed class UxCatalogueHandlerTests
{
    [Fact]
    public async Task Search_pages_globally_and_omits_cost_when_not_authorized()
    {
        var tenantId = Guid.NewGuid();
        using var db = new TestDb(tenantId, "owner");
        await using var context = db.CreateContext();
        context.Products.AddRange(
            new Product { Name = "Sugar 1kg", Sku = "SUG-1", SellingPrice = 10m, CostPrice = 6m },
            new Product { Name = "Sugar 2kg", Sku = "SUG-2", SellingPrice = 20m, CostPrice = 12m },
            new Product { Name = "Rice 5kg", Sku = "RIC-5", SellingPrice = 80m, CostPrice = 60m });
        await context.SaveChangesAsync();

        var result = await new GetProductsQueryHandler(context).Handle(new GetProductsQuery
        {
            Search = "Sugar",
            Page = 2,
            PageSize = 1,
            IncludeCost = false,
        }, CancellationToken.None);

        result.TotalCount.Should().Be(2);
        result.Items.Should().ContainSingle().Which.Name.Should().Be("Sugar 2kg");
        result.Items.Single().CostPrice.Should().BeNull();
    }

    [Fact]
    public async Task Price_sort_uses_a_stable_id_tie_breaker()
    {
        var tenantId = Guid.NewGuid();
        using var db = new TestDb(tenantId, "owner");
        await using var context = db.CreateContext();
        var laterId = Guid.Parse("ffffffff-ffff-4fff-8fff-ffffffffffff");
        var earlierId = Guid.Parse("00000000-0000-4000-8000-000000000001");
        context.Products.AddRange(
            new Product { Id = laterId, Name = "Later id", Sku = "LATER", SellingPrice = 5m },
            new Product { Id = earlierId, Name = "Earlier id", Sku = "EARLIER", SellingPrice = 5m });
        await context.SaveChangesAsync();

        var result = await new GetProductsQueryHandler(context).Handle(new GetProductsQuery
        {
            Sort = ProductSort.Price,
        }, CancellationToken.None);

        result.Items.Select(product => product.Id).Should().ContainInOrder(earlierId, laterId);
    }

    [Fact]
    public async Task Undefined_sort_is_rejected_instead_of_falling_back_to_name()
    {
        using var db = new TestDb(Guid.NewGuid(), "owner");
        await using var context = db.CreateContext();

        var act = () => new GetProductsQueryHandler(context).Handle(new GetProductsQuery
        {
            Sort = (ProductSort)99,
        }, CancellationToken.None);

        await act.Should().ThrowAsync<FluentValidation.ValidationException>()
            .WithMessage("*Unknown product sort field*");
    }

    [Fact]
    public async Task Paging_is_normalized_and_results_remain_tenant_scoped()
    {
        var tenantId = Guid.NewGuid();
        using var db = new TestDb(tenantId, "owner");
        await using (var ownContext = db.CreateContext())
        {
            ownContext.Products.Add(new Product { Name = "Own shop", Sku = "OWN", SellingPrice = 1m });
            await ownContext.SaveChangesAsync();
        }
        var otherTenant = new TestTenantContext { TenantId = Guid.NewGuid(), UserId = "other" };
        await using (var otherContext = db.CreateContext(otherTenant))
        {
            otherContext.Products.Add(new Product { Name = "Other shop", Sku = "OTHER", SellingPrice = 1m });
            await otherContext.SaveChangesAsync();
        }
        await using var queryContext = db.CreateContext();

        var result = await new GetProductsQueryHandler(queryContext).Handle(new GetProductsQuery
        {
            Page = 0,
            PageSize = 500,
        }, CancellationToken.None);

        result.Page.Should().Be(1);
        result.PageSize.Should().Be(200);
        result.TotalCount.Should().Be(1);
        result.Items.Should().ContainSingle().Which.Name.Should().Be("Own shop");
    }
}
