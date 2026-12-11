using FluentAssertions;
using InventoryX.Common.Tests;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Infrastructure.Tests.Fixtures;

public sealed class UxJourneyFixtureTests
{
    [Fact]
    public async Task Seeds_disjoint_tenants_roles_and_real_multiline_records()
    {
        using var db = new TestDb();
        await using (var seed = db.CreateContext())
            await UxJourneyFixture.SeedAsync(seed);

        for (var tenant = 1; tenant <= 2; tenant++)
        {
            db.TenantContext.TenantId = UxJourneyFixture.Id(tenant, 1);
            await using var reader = db.CreateContext();
            (await reader.Products.CountAsync()).Should().Be(251);
            (await reader.Products.Select(product => product.TenantId).Distinct().ToListAsync())
                .Should().Equal(UxJourneyFixture.Id(tenant, 1));
            var users = await reader.Users.Where(user => user.TenantId == db.TenantContext.TenantId).ToListAsync();
            users.Should().HaveCount(6);
            users.Should().ContainSingle(user => user.IsOwner);
            users.Should().OnlyContain(user => !user.LocationScope!.Contains(UxJourneyFixture.Id(tenant, 2, 3).ToString()));
            var sale = await reader.Sales.Include(item => item.Lines).SingleAsync();
            sale.Lines.Should().HaveCount(3);
            sale.Lines.Should().ContainSingle(line => line.VariantId != null);
            sale.Lines.Should().ContainSingle(line => line.BatchId != null && line.QtyReturned == 1m);
            var lines = await reader.StockCountLines.OrderBy(line => line.Id).ToListAsync();
            lines.Select(line => line.CountedQty).Should().Equal(0m, null, null);
            (await reader.PaymentIntents.CountAsync()).Should().Be(3);
            var order = await reader.PurchaseOrders.Include(item => item.Lines).SingleAsync();
            order.Lines.Should().HaveCount(3);
            order.Lines.Should().ContainSingle(line => line.ReceivedQty == 4m && line.DamagedQty == 1m);
        }
    }

    [Fact]
    public void Performance_and_offline_generators_have_unique_stable_request_identities()
    {
        var products = UxJourneyFixture.Products().ToList();
        products.Should().HaveCount(100_000);
        products.Select(product => product.Id).Distinct().Should().HaveCount(100_000);
        products[^1].Id.Should().Be(UxJourneyFixture.Id(1, 3, 100_000));
        var sales = UxJourneyFixture.OfflineSales().ToList();
        sales.Should().HaveCount(100);
        sales.Select(sale => sale.ClientSaleId).Distinct().Should().HaveCount(100);
        sales.Should().OnlyContain(sale => sale.OfflineOrigin && sale.AcceptHistoricalFiscalSnapshot &&
            sale.Payments.Single().Tender == "Cash" && sale.Lines.Single().Qty == 1m);
    }
}
