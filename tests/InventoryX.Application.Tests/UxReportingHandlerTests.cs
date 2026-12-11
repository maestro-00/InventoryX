using System.Data.Common;
using FluentAssertions;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Queries.RequestHandlers.Reports;
using InventoryX.Application.Queries.Requests.Reports;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models;
using InventoryX.Domain.Models.Catalog;
using InventoryX.Domain.Models.Inventory;
using InventoryX.Domain.Models.Selling;
using InventoryX.Domain.Models.Tenancy;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace InventoryX.Application.Tests;

public sealed class UxReportingHandlerTests : IDisposable
{
    private readonly TestDb _db = new(Guid.NewGuid());

    [Fact]
    public async Task Sales_report_resolves_staff_and_location_names_in_a_bounded_number_of_queries()
    {
        _db.TenantContext.LocationScope = "*";
        var interceptor = new ReaderCountInterceptor();
        await using var context = _db.CreateContext(additionalInterceptor: interceptor);
        var tenantId = _db.TenantContext.TenantId!.Value;
        var location = new Location { TenantId = tenantId, Name = "Accra Shop" };
        context.Locations.Add(location);
        context.Users.Add(new User { Id = "staff-1", TenantId = tenantId, Name = "Ama Owusu", Email = "ama@example.gh" });
        var now = DateTime.UtcNow;
        context.Sales.AddRange(Enumerable.Range(0, 10).Select(index => new Sale
        {
            LocationId = location.Id,
            RegisterId = Guid.NewGuid(),
            ShiftId = Guid.NewGuid(),
            CashierId = "staff-1",
            ClientSaleId = Guid.NewGuid(),
            OccurredAt = now.AddMinutes(index),
            GrandTotal = 10m,
            Status = SaleStatus.Completed,
        }));
        await context.SaveChangesAsync();
        interceptor.Reset();

        var result = await new GetSalesReportQueryHandler(context, _db.TenantContext).Handle(
            new GetSalesReportQuery(new ReportFilter(now.AddDays(-1), now.AddDays(1))), CancellationToken.None);

        result.Rows.Should().HaveCount(10).And.OnlyContain(row => row.LocationName == "Accra Shop" && row.StaffName == "Ama Owusu");
        interceptor.ReaderCommands.Should().BeLessThanOrEqualTo(4);
    }

    [Fact]
    public async Task Sales_report_excludes_rows_outside_the_persisted_location_scope()
    {
        var permittedLocation = Guid.NewGuid();
        var otherLocation = Guid.NewGuid();
        _db.TenantContext.LocationScope = permittedLocation.ToString();
        await using var context = _db.CreateContext();
        var now = DateTime.UtcNow;
        context.Sales.AddRange(
            Sale(now, permittedLocation, 12m),
            Sale(now, otherLocation, 99m));
        await context.SaveChangesAsync();

        var report = await new GetSalesReportQueryHandler(context, _db.TenantContext).Handle(
            new GetSalesReportQuery(new ReportFilter(now.AddHours(-1), now.AddHours(1))), CancellationToken.None);

        report.Rows.Should().ContainSingle().Which.Total.Should().Be(12m);
        report.TotalSales.Should().Be(12m);
    }

    [Fact]
    public async Task Profit_report_returns_only_authorized_locations_and_uses_current_permission()
    {
        var permittedLocation = Guid.NewGuid();
        _db.TenantContext.LocationScope = permittedLocation.ToString();
        await using var context = _db.CreateContext();
        var permittedProduct = new Product { Name = "Scoped sugar", CostPrice = 5m };
        var otherProduct = new Product { Name = "Other rice", CostPrice = 40m };
        context.Products.AddRange(permittedProduct, otherProduct);
        var now = DateTime.UtcNow;
        var permittedSale = Sale(now, permittedLocation, 22m);
        permittedSale.Lines.Add(new SaleLine
        {
            ProductId = permittedProduct.Id,
            ProductName = permittedProduct.Name,
            Qty = 2m,
            UnitPrice = 11m,
            TaxAmount = 2m,
            LineTotal = 22m,
        });
        var otherSale = Sale(now, Guid.NewGuid(), 100m);
        otherSale.Lines.Add(new SaleLine
        {
            ProductId = otherProduct.Id,
            ProductName = otherProduct.Name,
            Qty = 1m,
            UnitPrice = 100m,
            LineTotal = 100m,
        });
        context.Sales.AddRange(permittedSale, otherSale);
        await context.SaveChangesAsync();
        var access = TestPosAccess.For(context, _db.TenantContext, "ProfitViewer", Permission.ViewProfit);

        var report = await new GetProfitReportQueryHandler(context, _db.TenantContext, access).Handle(
            new GetProfitReportQuery(new ReportFilter(now.AddHours(-1), now.AddHours(1))), CancellationToken.None);

        report.Rows.Should().ContainSingle().Which.Should().BeEquivalentTo(new ProfitReportRowDto(permittedProduct.Id,
            "Scoped sugar", 20m, 10m, 10m));
        report.GrossProfit.Should().Be(10m);
    }

    [Fact]
    public async Task Profit_report_requires_persisted_view_profit_permission_before_reading_sales()
    {
        _db.TenantContext.LocationScope = "*";
        await using var context = _db.CreateContext();
        var now = DateTime.UtcNow;
        context.Sales.Add(Sale(now, Guid.NewGuid(), 120m));
        await context.SaveChangesAsync();
        var access = TestPosAccess.For(context, _db.TenantContext, "ReportsOnly", Permission.ViewReports);

        var act = () => new GetProfitReportQueryHandler(context, _db.TenantContext, access).Handle(
            new GetProfitReportQuery(new ReportFilter(now.AddHours(-1), now.AddHours(1))), CancellationToken.None);

        var exception = await act.Should().ThrowAsync<CustomException>();
        exception.Which.StatusCode.Should().Be(403);
    }

    private static Sale Sale(DateTime when, Guid location, decimal total) => new()
    {
        LocationId = location,
        RegisterId = Guid.NewGuid(),
        ShiftId = Guid.NewGuid(),
        CashierId = "cashier",
        ClientSaleId = Guid.NewGuid(),
        OccurredAt = when,
        GrandTotal = total,
        Status = SaleStatus.Completed,
    };

    public void Dispose() => _db.Dispose();

    private sealed class ReaderCountInterceptor : DbCommandInterceptor
    {
        public int ReaderCommands { get; private set; }
        public void Reset() => ReaderCommands = 0;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            ReaderCommands++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
