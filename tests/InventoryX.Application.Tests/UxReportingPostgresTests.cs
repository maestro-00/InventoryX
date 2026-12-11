using FluentAssertions;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Queries.RequestHandlers.Reports;
using InventoryX.Application.Queries.Requests.Reports;
using InventoryX.Application.Services.IServices;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Catalog;
using InventoryX.Domain.Models.Inventory;
using InventoryX.Domain.Models.Selling;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit.Sdk;

namespace InventoryX.Application.Tests;

public sealed class ReportingPostgresFactAttribute : FactAttribute
{
    public ReportingPostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("UX_OPERATION_IDENTITY_TEST_CONNECTION")))
            Skip = "Set UX_OPERATION_IDENTITY_TEST_CONNECTION to a disposable PostgreSQL database.";
    }
}

public sealed class UxReportingPostgresTests
{
    [ReportingPostgresFact]
    public async Task Reports_enforce_persisted_tenant_and_location_scope_and_profit_permission()
    {
        await using var postgres = await PostgresTestSchema.CreateAsync();
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var locationA1 = Guid.NewGuid();
        var locationA2 = Guid.NewGuid();
        var locationB = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var roleName = $"ProfitViewer-{Guid.NewGuid():N}";

        var tenantAContextScope = new TestTenantContext { TenantId = tenantA, LocationScope = "*" };
        await using (var tenantAContext = CreateContext(postgres.ConnectionString, tenantAContextScope))
        {
            await tenantAContext.Database.MigrateAsync();
            tenantAContext.Tenants.Add(new Tenant { Id = tenantA, Name = $"Report tenant {tenantA:N}" });
            tenantAContext.Locations.AddRange(
                new Location { Id = locationA1, TenantId = tenantA, Name = "Permitted shop" },
                new Location { Id = locationA2, TenantId = tenantA, Name = "Restricted shop" });
            tenantAContext.Products.Add(new Product { Id = productId, TenantId = tenantA, Name = "Scoped product", CostPrice = 5m });
            var permittedSale = Sale(tenantA, locationA1, now, 14m);
            permittedSale.Lines.Add(new SaleLine
            {
                TenantId = tenantA,
                ProductId = productId,
                ProductName = "Scoped product",
                Qty = 1m,
                UnitPrice = 14m,
                TaxAmount = 2m,
                LineTotal = 14m,
            });
            var restrictedSale = Sale(tenantA, locationA2, now, 99m);
            restrictedSale.Lines.Add(new SaleLine
            {
                TenantId = tenantA,
                ProductId = productId,
                ProductName = "Scoped product",
                Qty = 1m,
                UnitPrice = 99m,
                LineTotal = 99m,
            });
            tenantAContext.Sales.AddRange(permittedSale, restrictedSale);
            await tenantAContext.SaveChangesAsync();
        }

        var tenantBContextScope = new TestTenantContext { TenantId = tenantB, LocationScope = "*" };
        await using (var tenantBContext = CreateContext(postgres.ConnectionString, tenantBContextScope))
        {
            tenantBContext.Tenants.Add(new Tenant { Id = tenantB, Name = $"Report tenant {tenantB:N}" });
            tenantBContext.Locations.Add(new Location { Id = locationB, TenantId = tenantB, Name = "Other tenant shop" });
            tenantBContext.Sales.Add(Sale(tenantB, locationB, now, 301m));
            await tenantBContext.SaveChangesAsync();
        }

        try
        {
            var locationScopedTenant = new TestTenantContext { TenantId = tenantA, LocationScope = locationA1.ToString("D"), Role = roleName };
            await using (var scopedContext = CreateContext(postgres.ConnectionString, locationScopedTenant))
            {
                var period = new ReportFilter(now.AddHours(-1), now.AddHours(1));
                var sales = await new GetSalesReportQueryHandler(scopedContext, locationScopedTenant).Handle(
                    new GetSalesReportQuery(period), CancellationToken.None);
                sales.Rows.Should().ContainSingle().Which.LocationId.Should().Be(locationA1);
                sales.TotalSales.Should().Be(14m);

                var access = TestPosAccess.For(scopedContext, locationScopedTenant, roleName, Permission.ViewProfit);
                var profit = await new GetProfitReportQueryHandler(scopedContext, locationScopedTenant, access).Handle(
                    new GetProfitReportQuery(period), CancellationToken.None);
                profit.Rows.Should().ContainSingle().Which.GrossProfit.Should().Be(7m);
                profit.GrossProfit.Should().Be(7m);

                var denied = () => new GetSalesReportQueryHandler(scopedContext, locationScopedTenant).Handle(
                    new GetSalesReportQuery(new ReportFilter(now.AddHours(-1), now.AddHours(1), locationA2)), CancellationToken.None);
                var exception = await denied.Should().ThrowAsync<CustomException>();
                exception.Which.StatusCode.Should().Be(403);
            }

            var tenantBReadScope = new TestTenantContext { TenantId = tenantB, LocationScope = "*" };
            await using var tenantBReadContext = CreateContext(postgres.ConnectionString, tenantBReadScope);
            var tenantBReport = await new GetSalesReportQueryHandler(tenantBReadContext, tenantBReadScope).Handle(
                new GetSalesReportQuery(new ReportFilter(now.AddHours(-1), now.AddHours(1))), CancellationToken.None);
            tenantBReport.Rows.Should().ContainSingle().Which.Total.Should().Be(301m);
        }
        finally
        {
            await using var cleanup = CreateContext(postgres.ConnectionString, new TestTenantContext { TenantId = null, LocationScope = "*" });
            cleanup.Sales.RemoveRange(await cleanup.Sales.IgnoreQueryFilters().Where(entity => entity.TenantId == tenantA || entity.TenantId == tenantB).ToListAsync());
            cleanup.Products.RemoveRange(await cleanup.Products.IgnoreQueryFilters().Where(entity => entity.TenantId == tenantA || entity.TenantId == tenantB).ToListAsync());
            cleanup.Locations.RemoveRange(await cleanup.Locations.IgnoreQueryFilters().Where(entity => entity.TenantId == tenantA || entity.TenantId == tenantB).ToListAsync());
            cleanup.AppRoles.RemoveRange(await cleanup.AppRoles.Where(entity => entity.Name == roleName).ToListAsync());
            var tenants = await cleanup.Tenants.Where(tenant => tenant.Id == tenantA || tenant.Id == tenantB).ToListAsync();
            cleanup.Tenants.RemoveRange(tenants);
            await cleanup.SaveChangesAsync();
        }
    }

    private static Sale Sale(Guid tenantId, Guid locationId, DateTime occurredAt, decimal total) => new()
    {
        TenantId = tenantId,
        LocationId = locationId,
        RegisterId = Guid.NewGuid(),
        ShiftId = Guid.NewGuid(),
        CashierId = "report-test-cashier",
        ClientSaleId = Guid.NewGuid(),
        OccurredAt = occurredAt,
        GrandTotal = total,
        Status = SaleStatus.Completed,
    };

    private static AppDbContext CreateContext(string connectionString, TestTenantContext tenant)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connectionString)
            .AddInterceptors(new TenantSaveChangesInterceptor(tenant))
            .Options;
        return new AppDbContext(options, tenant);
    }

    private sealed class PostgresTestSchema : IAsyncDisposable
    {
        private readonly string _rootConnectionString;
        private readonly string _schema;

        private PostgresTestSchema(string rootConnectionString, string schema, string connectionString)
        {
            _rootConnectionString = rootConnectionString;
            _schema = schema;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        public static async Task<PostgresTestSchema> CreateAsync()
        {
            var rootConnectionString = Environment.GetEnvironmentVariable("UX_OPERATION_IDENTITY_TEST_CONNECTION")
                ?? throw new InvalidOperationException("A disposable PostgreSQL test connection is required.");
            var schema = $"uxreport_{Guid.NewGuid():N}";
            await using var connection = new NpgsqlConnection(rootConnectionString);
            await connection.OpenAsync();
            await using var createSchema = connection.CreateCommand();
            createSchema.CommandText = $"CREATE SCHEMA \"{schema}\"";
            await createSchema.ExecuteNonQueryAsync();

            var connectionString = new NpgsqlConnectionStringBuilder(rootConnectionString)
            {
                SearchPath = schema,
            }.ConnectionString;
            return new PostgresTestSchema(rootConnectionString, schema, connectionString);
        }

        public async ValueTask DisposeAsync()
        {
            await using var connection = new NpgsqlConnection(_rootConnectionString);
            await connection.OpenAsync();
            await using var dropSchema = connection.CreateCommand();
            dropSchema.CommandText = $"DROP SCHEMA IF EXISTS \"{_schema}\" CASCADE";
            await dropSchema.ExecuteNonQueryAsync();
        }
    }

    private sealed class TestTenantContext : ITenantContext
    {
        public Guid? TenantId { get; set; }
        public string? UserId { get; set; } = "report-test-user";
        public string? Role { get; set; }
        public string? LocationScope { get; set; }
    }
}
