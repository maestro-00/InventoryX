using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit.Sdk;

namespace InventoryX.Presentation.Tests.Scenarios;

public sealed class UxReportingPostgresFactAttribute : FactAttribute
{
    public UxReportingPostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("UX_OPERATION_IDENTITY_TEST_CONNECTION")))
            Skip = "Set UX_OPERATION_IDENTITY_TEST_CONNECTION to a disposable PostgreSQL database.";
    }
}

public sealed class UxReportingPostgresScenarioTests
{
    [UxReportingPostgresFact]
    public async Task Http_reports_schedules_and_private_export_jobs_use_persisted_postgres_data()
    {
        var rootConnection = Environment.GetEnvironmentVariable("UX_OPERATION_IDENTITY_TEST_CONNECTION")!;
        var schema = $"ux12_{Guid.NewGuid():N}";
        await using (var connection = new NpgsqlConnection(rootConnection))
        {
            await connection.OpenAsync();
            await using var createSchema = connection.CreateCommand();
            createSchema.CommandText = $"CREATE SCHEMA \"{schema}\"";
            await createSchema.ExecuteNonQueryAsync();
        }

        var provider = new NpgsqlConnectionStringBuilder(rootConnection) { SearchPath = schema };
        var factory = new TestAppFactory(provider.ConnectionString);
        try
        {
            await factory.InitializeDatabaseAsync();
            using var owner = factory.CreateClient();
            var registration = await owner.PostAsJsonAsync("/api/v1/auth/register", new
            {
                email = $"report-owner-{schema}@shop.gh",
                password = "Password1!",
                businessName = "Report provider shop",
                country = "GH",
                currency = "GHS",
                businessType = "Retail",
            });
            registration.StatusCode.Should().Be(HttpStatusCode.Created, await registration.Content.ReadAsStringAsync());
            var ownerToken = (await ReadJson(registration)).GetProperty("accessToken").GetString();
            ownerToken.Should().NotBeNullOrEmpty();
            owner.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ownerToken);

            var locationResponse = await owner.PostAsJsonAsync("/api/v1/locations", new { name = "Report shop", kind = "Shop" });
            locationResponse.StatusCode.Should().Be(HttpStatusCode.Created, await locationResponse.Content.ReadAsStringAsync());
            var locationId = (await ReadJson(locationResponse)).GetProperty("id").GetGuid();
            var productResponse = await owner.PostAsJsonAsync("/api/v1/products", new
            {
                name = "Report sugar",
                sku = $"SUG-{schema}",
                sellingPrice = 10.00,
                costPrice = 6.00,
                taxTreatmentCode = "GH-STD",
            });
            productResponse.StatusCode.Should().Be(HttpStatusCode.Created, await productResponse.Content.ReadAsStringAsync());
            var productId = (await ReadJson(productResponse)).GetProperty("id").GetGuid();
            var stockResponse = await owner.PostAsJsonAsync("/api/v1/stock/adjustments", new
            {
                locationId,
                reasonCode = "Correction",
                note = "Reporting fixture",
                lines = new[] { new { productId, qtyDelta = 10.0, unitCost = 6.00 } },
            });
            stockResponse.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.Created);
            var registerResponse = await owner.PostAsJsonAsync("/api/v1/registers", new { locationId, name = "Report register" });
            registerResponse.StatusCode.Should().Be(HttpStatusCode.Created, await registerResponse.Content.ReadAsStringAsync());
            var registerId = (await ReadJson(registerResponse)).GetProperty("id").GetGuid();
            var shiftResponse = await owner.PostAsJsonAsync($"/api/v1/registers/{registerId}/shifts", new { openingFloat = 50.00 });
            shiftResponse.StatusCode.Should().Be(HttpStatusCode.Created, await shiftResponse.Content.ReadAsStringAsync());
            var shiftId = (await ReadJson(shiftResponse)).GetProperty("id").GetGuid();
            var saleResponse = await owner.PostAsJsonAsync("/api/v1/sales", new
            {
                clientSaleId = Guid.NewGuid(),
                registerId,
                shiftId,
                lines = new[] { new { productId, qty = 2.0 } },
                payments = new[] { new { tender = "Cash", amount = 25.00 } },
            });
            saleResponse.StatusCode.Should().Be(HttpStatusCode.Created, await saleResponse.Content.ReadAsStringAsync());

            var from = DateTime.UtcNow.AddDays(-1);
            var to = DateTime.UtcNow.AddDays(1);
            var salesResponse = await owner.GetAsync($"/api/v1/reports/sales?from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}");
            salesResponse.StatusCode.Should().Be(HttpStatusCode.OK, await salesResponse.Content.ReadAsStringAsync());
            var sales = await ReadJson(salesResponse);
            var saleRow = sales.GetProperty("rows").EnumerateArray().Should().ContainSingle().Subject;
            saleRow.GetProperty("locationName").GetString().Should().Be("Report shop");
            saleRow.GetProperty("staffName").GetString().Should().NotBeNullOrWhiteSpace();
            sales.GetProperty("transactions").GetInt32().Should().Be(1);

            var profitResponse = await owner.GetAsync($"/api/v1/reports/profit?from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}");
            profitResponse.StatusCode.Should().Be(HttpStatusCode.OK, await profitResponse.Content.ReadAsStringAsync());
            var profit = await ReadJson(profitResponse);
            profit.GetProperty("rows").GetArrayLength().Should().Be(1);
            profit.GetProperty("grossProfit").GetDecimal().Should().BeGreaterThan(0m);

            var scheduleResponse = await owner.PostAsJsonAsync("/api/v1/reports/schedules", new
            {
                reportType = "sales",
                cadence = 1,
                format = "csv",
                recipients = new[] { "reports@shop.gh" },
                locationId,
                timeZoneId = "Africa/Accra",
            });
            scheduleResponse.StatusCode.Should().Be(HttpStatusCode.OK, await scheduleResponse.Content.ReadAsStringAsync());
            var schedule = await ReadJson(scheduleResponse);
            schedule.GetProperty("isEnabled").GetBoolean().Should().BeTrue();
            schedule.GetProperty("timeZoneId").GetString().Should().Be("Africa/Accra");
            var schedulesResponse = await owner.GetAsync("/api/v1/reports/schedules?page=1&pageSize=20");
            schedulesResponse.StatusCode.Should().Be(HttpStatusCode.OK, await schedulesResponse.Content.ReadAsStringAsync());
            (await ReadJson(schedulesResponse)).GetProperty("items").EnumerateArray()
                .Should().ContainSingle(item => item.GetProperty("id").GetGuid() == schedule.GetProperty("id").GetGuid());

            var exportFrom = DateTime.UtcNow.AddDays(-60);
            var exportResponse = await owner.GetAsync($"/api/v1/reports/sales/export?format=csv&from={Uri.EscapeDataString(exportFrom.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}");
            exportResponse.StatusCode.Should().Be(HttpStatusCode.Accepted, await exportResponse.Content.ReadAsStringAsync());
            var export = await ReadJson(exportResponse);
            export.GetProperty("status").GetString().Should().Be("Completed");
            export.GetProperty("expiresAt").GetDateTime().Should().BeAfter(DateTime.UtcNow);
            var jobId = export.GetProperty("jobId").GetGuid();
            using var anonymous = factory.CreateClient();
            var anonymousPoll = await anonymous.GetAsync($"/api/v1/reports/export-jobs/{jobId}");
            anonymousPoll.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            var pollResponse = await owner.GetAsync($"/api/v1/reports/export-jobs/{jobId}");
            pollResponse.StatusCode.Should().Be(HttpStatusCode.OK, await pollResponse.Content.ReadAsStringAsync());
            pollResponse.Content.Headers.ContentType?.MediaType.Should().Be("text/csv");
            (await pollResponse.Content.ReadAsStringAsync()).Should().Contain("Report shop").And.Contain("Completed");

            var roleOptions = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(provider.ConnectionString).Options;
            await using (var roleContext = new AppDbContext(roleOptions))
            {
                roleContext.AppRoles.Add(new Role { Name = "Accountant", Permissions = Permission.ViewReports, IsSystem = true });
                await roleContext.SaveChangesAsync();
            }
            var rolesResponse = await owner.GetAsync("/api/v1/roles");
            var accountantRole = (await ReadJson(rolesResponse)).EnumerateArray()
                .Single(role => role.GetProperty("name").GetString() == "Accountant").GetProperty("id").GetGuid();
            var accountantEmail = $"report-accountant-{schema}@shop.gh";
            var invitation = await owner.PostAsJsonAsync("/api/v1/users/invitations", new
            {
                email = accountantEmail,
                roleId = accountantRole,
                locationScope = locationId.ToString("D"),
            });
            invitation.StatusCode.Should().Be(HttpStatusCode.Created, await invitation.Content.ReadAsStringAsync());
            var invite = await ReadJson(invitation);
            var accepted = await owner.PostAsJsonAsync($"/api/v1/users/invitations/{invite.GetProperty("userId").GetString()}/accept", new
            {
                token = invite.GetProperty("inviteToken").GetString(),
                password = "Accountant1!Password",
            });
            accepted.StatusCode.Should().Be(HttpStatusCode.NoContent, await accepted.Content.ReadAsStringAsync());
            using var accountant = factory.CreateClient();
            var login = await accountant.PostAsJsonAsync("/api/v1/auth/login", new
            {
                email = accountantEmail,
                password = "Accountant1!Password",
                twoFactorCode = (string?)null,
            });
            login.StatusCode.Should().Be(HttpStatusCode.OK, await login.Content.ReadAsStringAsync());
            accountant.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await ReadJson(login)).GetProperty("accessToken").GetString());
            var accountantSales = await accountant.GetAsync($"/api/v1/reports/sales?from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}");
            accountantSales.StatusCode.Should().Be(HttpStatusCode.OK, await accountantSales.Content.ReadAsStringAsync());
            var deniedProfit = await accountant.GetAsync($"/api/v1/reports/profit?from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}");
            deniedProfit.StatusCode.Should().Be(HttpStatusCode.Forbidden, await deniedProfit.Content.ReadAsStringAsync());
        }
        finally
        {
            factory.Dispose();
            await using var cleanupConnection = new NpgsqlConnection(rootConnection);
            await cleanupConnection.OpenAsync();
            await using var dropSchema = cleanupConnection.CreateCommand();
            dropSchema.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
            await dropSchema.ExecuteNonQueryAsync();
        }
    }

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }
}
