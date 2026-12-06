using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Npgsql;
using Xunit.Sdk;

namespace InventoryX.Presentation.Tests.Scenarios;

public sealed class OfflinePostgresFactAttribute : FactAttribute
{
    public OfflinePostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("UX_OPERATION_IDENTITY_TEST_CONNECTION")))
            Skip = "Set UX_OPERATION_IDENTITY_TEST_CONNECTION to a disposable PostgreSQL database.";
    }
}

public sealed class OfflineSyncPostgresScenarioTests
{
    [OfflinePostgresFact]
    public async Task Http_snapshot_ingest_replay_rejection_and_conflict_use_disposable_postgres()
    {
        var rootConnection = Environment.GetEnvironmentVariable("UX_OPERATION_IDENTITY_TEST_CONNECTION")!;
        var schema = $"ux13_{Guid.NewGuid():N}";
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
            using var client = factory.CreateClient();
            var registration = await client.PostAsJsonAsync("/api/v1/auth/register", new
            {
                email = $"offline-{schema}@shop.gh",
                password = "Password1!",
                businessName = "Offline provider shop",
                country = "GH",
                currency = "GHS",
                businessType = "Retail",
            });
            registration.StatusCode.Should().Be(HttpStatusCode.Created, await registration.Content.ReadAsStringAsync());
            using var registrationJson = JsonDocument.Parse(await registration.Content.ReadAsStringAsync());
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", registrationJson.RootElement.GetProperty("accessToken").GetString());

            var plansResponse = await client.GetAsync("/api/v2/billing/plans");
            plansResponse.StatusCode.Should().Be(HttpStatusCode.OK, await plansResponse.Content.ReadAsStringAsync());
            using var plansJson = JsonDocument.Parse(await plansResponse.Content.ReadAsStringAsync());
            var targetPlan = plansJson.RootElement.EnumerateArray().First(item =>
                item.GetProperty("tier").GetString() != "Free" && !item.GetProperty("contactSales").GetBoolean());
            using var previewRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v2/billing/plan-change-previews")
            {
                Content = JsonContent.Create(new { targetPlanId = targetPlan.GetProperty("id").GetGuid(), billingCycle = 0 }),
            };
            previewRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            var planPreview = await client.SendAsync(previewRequest);
            planPreview.StatusCode.Should().Be(HttpStatusCode.OK, await planPreview.Content.ReadAsStringAsync());
            using var previewJson = JsonDocument.Parse(await planPreview.Content.ReadAsStringAsync());
            previewJson.RootElement.GetProperty("selectionStatus").GetString().Should().BeOneOf("reviewable", "no_change");
            previewJson.RootElement.TryGetProperty("expiresAt", out _).Should().BeTrue();

            var location = await client.PostAsJsonAsync("/api/v1/locations", new { name = "Offline shop", kind = "Shop" });
            location.StatusCode.Should().Be(HttpStatusCode.Created, await location.Content.ReadAsStringAsync());
            using var locationJson = JsonDocument.Parse(await location.Content.ReadAsStringAsync());
            var locationId = locationJson.RootElement.GetProperty("id").GetGuid();
            var product = await client.PostAsJsonAsync("/api/v1/products", new { name = "Offline sugar", sku = schema, sellingPrice = 10.00, costPrice = 6.00 });
            product.StatusCode.Should().Be(HttpStatusCode.Created, await product.Content.ReadAsStringAsync());
            using var productJson = JsonDocument.Parse(await product.Content.ReadAsStringAsync());
            var productId = productJson.RootElement.GetProperty("id").GetGuid();
            var stock = await client.PostAsJsonAsync("/api/v1/stock/adjustments", new
            {
                locationId,
                reasonCode = "Correction",
                note = "Offline provider fixture",
                lines = new[] { new { productId, qtyDelta = 10.0, unitCost = 6.00 } },
            });
            stock.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.Created);
            var register = await client.PostAsJsonAsync("/api/v1/registers", new { locationId, name = "Offline till" });
            register.StatusCode.Should().Be(HttpStatusCode.Created, await register.Content.ReadAsStringAsync());
            using var registerJson = JsonDocument.Parse(await register.Content.ReadAsStringAsync());
            var registerId = registerJson.RootElement.GetProperty("id").GetGuid();
            var shift = await client.PostAsJsonAsync($"/api/v1/registers/{registerId}/shifts", new { openingFloat = 50.00 });
            shift.StatusCode.Should().Be(HttpStatusCode.Created, await shift.Content.ReadAsStringAsync());
            using var shiftJson = JsonDocument.Parse(await shift.Content.ReadAsStringAsync());
            var shiftId = shiftJson.RootElement.GetProperty("id").GetGuid();

            var snapshot = await client.GetAsync($"/api/v1/sync/snapshot?registerId={registerId}");
            snapshot.StatusCode.Should().Be(HttpStatusCode.OK, await snapshot.Content.ReadAsStringAsync());
            using var snapshotJson = JsonDocument.Parse(await snapshot.Content.ReadAsStringAsync());
            snapshotJson.RootElement.GetProperty("products").EnumerateArray().Should().Contain(item => item.GetProperty("id").GetGuid() == productId);
            snapshotJson.RootElement.GetProperty("stock").EnumerateArray().Should().Contain(item => item.GetProperty("productId").GetGuid() == productId);
            var accessContext = await client.GetAsync("/api/v1/tenant/access-context");
            accessContext.StatusCode.Should().Be(HttpStatusCode.OK, await accessContext.Content.ReadAsStringAsync());
            using var accessJson = JsonDocument.Parse(await accessContext.Content.ReadAsStringAsync());
            accessJson.RootElement.GetProperty("role").GetString().Should().Be("Owner");
            accessJson.RootElement.GetProperty("allowedLocationIds").EnumerateArray().Should().Contain(item => item.GetGuid() == locationId);

            var clientSaleId = Guid.NewGuid();
            var applied = await IngestAsync(client, OfflineSale(clientSaleId, registerId, shiftId, productId, 2, 20));
            applied.GetProperty("status").GetString().Should().Be("applied");
            var replay = await IngestAsync(client, OfflineSale(clientSaleId, registerId, shiftId, productId, 2, 20));
            replay.GetProperty("status").GetString().Should().Be("applied");
            replay.GetProperty("saleId").GetGuid().Should().Be(applied.GetProperty("saleId").GetGuid());

            var rejectedId = Guid.NewGuid();
            var rejected = await IngestAsync(client, OfflineSale(rejectedId, registerId, shiftId, Guid.NewGuid(), 1, 10));
            rejected.GetProperty("status").GetString().Should().Be("rejected");
            var rejectedList = await client.GetAsync("/api/v1/sync/rejected");
            rejectedList.StatusCode.Should().Be(HttpStatusCode.OK, await rejectedList.Content.ReadAsStringAsync());
            using var rejectedJson = JsonDocument.Parse(await rejectedList.Content.ReadAsStringAsync());
            rejectedJson.RootElement.EnumerateArray().Should().Contain(item => item.GetProperty("clientSaleId").GetGuid() == rejectedId);

            var conflictId = Guid.NewGuid();
            var conflict = await IngestAsync(client, OfflineSale(conflictId, registerId, shiftId, productId, 20, 200));
            conflict.GetProperty("status").GetString().Should().Be("applied_with_conflict");
            var conflicts = await client.GetAsync("/api/v1/sync/conflicts");
            conflicts.StatusCode.Should().Be(HttpStatusCode.OK, await conflicts.Content.ReadAsStringAsync());
            using var conflictsJson = JsonDocument.Parse(await conflicts.Content.ReadAsStringAsync());
            conflictsJson.RootElement.EnumerateArray().Should().Contain(item => item.GetProperty("clientSaleId").GetGuid() == conflictId);
        }
        finally
        {
            factory.Dispose();
            await using var connection = new NpgsqlConnection(rootConnection);
            await connection.OpenAsync();
            await using var dropSchema = connection.CreateCommand();
            dropSchema.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
            await dropSchema.ExecuteNonQueryAsync();
        }
    }

    private static object OfflineSale(Guid clientSaleId, Guid registerId, Guid shiftId, Guid productId, decimal quantity, decimal total) => new
    {
        clientSaleId,
        registerId,
        shiftId,
        occurredAt = DateTime.UtcNow.AddMinutes(-2),
        lines = new[] { new { productId, qty = quantity, unitPrice = 10.00, taxComponentsJson = "[]", taxAmount = 0, lineTotal = total, name = "Offline sugar" } },
        payments = new[] { new { tender = "Cash", amount = total } },
        subtotal = total,
        discountTotal = 0,
        taxTotal = 0,
        grandTotal = total,
    };

    private static async Task<JsonElement> IngestAsync(HttpClient client, object sale)
    {
        var response = await client.PostAsJsonAsync("/api/v1/sync/sales", new { sales = new[] { sale } });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement[0].Clone();
    }
}
