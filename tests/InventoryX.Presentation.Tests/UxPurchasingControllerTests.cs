using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using InventoryX.Infrastructure.Data;
using InventoryX.Presentation.Tests.Scenarios;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace InventoryX.Presentation.Tests;

public sealed class PostgresPurchasingFactAttribute : FactAttribute
{
    public PostgresPurchasingFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("UX_OPERATION_IDENTITY_TEST_CONNECTION")))
            Skip = "Set UX_OPERATION_IDENTITY_TEST_CONNECTION to a disposable PostgreSQL database.";
    }
}

[Collection("UX purchasing guarded writes SQLite")]
public sealed class UxPurchasingControllerTests
{
    [Fact]
    public async Task Same_key_receipt_retry_returns_saved_result_without_duplicate_movements()
    {
        await using var factory = new TestAppFactory();
        await factory.InitializeDatabaseAsync();
        using var client = factory.CreateClient();
        var (orderId, lineId, locationId) = await CreateSentOrderAsync(client, "receipt-replay");
        var version = await GetOrderVersionAsync(client, orderId);
        var payload = new
        {
            locationId,
            notes = "arrival",
            lines = new[] { new { purchaseOrderLineId = lineId, qtyReceived = 1m, qtyDamaged = 0m, unitCost = 5m, batchNumber = (string?)null, expiresAt = (DateTime?)null } },
        };

        using var firstRequest = BuildReceiptRequest(orderId, version, "receipt-same-key", payload);
        using var first = await client.SendAsync(firstRequest);
        first.StatusCode.Should().Be(HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
        using var firstJson = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var firstReceiptId = firstJson.RootElement.GetProperty("result").GetProperty("id").GetGuid();

        using var retryRequest = BuildReceiptRequest(orderId, version, "receipt-same-key", payload);
        using var retry = await client.SendAsync(retryRequest);
        retry.StatusCode.Should().Be(HttpStatusCode.OK);
        using var retryJson = JsonDocument.Parse(await retry.Content.ReadAsStringAsync());
        retryJson.RootElement.GetProperty("result").GetProperty("id").GetGuid().Should().Be(firstReceiptId);

        using var scope = factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await context.GoodsReceipts.IgnoreQueryFilters().CountAsync(item => item.Id == firstReceiptId)).Should().Be(1);
        (await context.StockMovements.IgnoreQueryFilters().CountAsync(item => item.CorrelationId == firstReceiptId)).Should().Be(1);
    }

    [Fact]
    public async Task Concurrent_same_key_receipt_requests_create_one_receipt_and_one_movement()
    {
        await ExerciseConcurrentReceiptRequestsAsync(providerConnectionString: null, sharedSqlite: true);
    }

    [PostgresPurchasingFact]
    public async Task Postgres_concurrent_same_key_receipt_requests_create_one_receipt_and_one_movement()
    {
        await ExerciseConcurrentReceiptRequestsAsync(
            Environment.GetEnvironmentVariable("UX_OPERATION_IDENTITY_TEST_CONNECTION"), sharedSqlite: false);
    }

    private static async Task ExerciseConcurrentReceiptRequestsAsync(string? providerConnectionString, bool sharedSqlite)
    {
        await using var factory = new TestAppFactory(providerConnectionString, useSharedSqliteConnections: sharedSqlite);
        await factory.InitializeDatabaseAsync();
        using var client = factory.CreateClient();
        var suffix = "receipt-concurrent-" + Guid.NewGuid().ToString("N");
        var (orderId, lineId, locationId) = await CreateSentOrderAsync(client, suffix);
        var version = await GetOrderVersionAsync(client, orderId);
        var payload = new
        {
            locationId,
            notes = "concurrent arrival",
            lines = new[] { new { purchaseOrderLineId = lineId, qtyReceived = 1m, qtyDamaged = 0m, unitCost = 5m } },
        };

        var firstTask = client.SendAsync(BuildReceiptRequest(orderId, version, "receipt-concurrent-key", payload));
        var secondTask = client.SendAsync(BuildReceiptRequest(orderId, version, "receipt-concurrent-key", payload));
        using var first = await firstTask;
        using var second = await secondTask;
        first.StatusCode.Should().Be(HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
        second.StatusCode.Should().Be(HttpStatusCode.OK, await second.Content.ReadAsStringAsync());
        using var firstJson = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        using var secondJson = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        var receiptId = firstJson.RootElement.GetProperty("result").GetProperty("id").GetGuid();
        secondJson.RootElement.GetProperty("result").GetProperty("id").GetGuid().Should().Be(receiptId);

        using var scope = factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await context.GoodsReceipts.IgnoreQueryFilters().CountAsync(item => item.Id == receiptId)).Should().Be(1);
        (await context.StockMovements.IgnoreQueryFilters().CountAsync(item => item.CorrelationId == receiptId)).Should().Be(1);
    }

    [Fact]
    public async Task Stale_receipt_etag_rolls_back_identity_receipt_and_stock_movement()
    {
        await using var factory = new TestAppFactory();
        await factory.InitializeDatabaseAsync();
        using var client = factory.CreateClient();
        var (orderId, lineId, locationId) = await CreateSentOrderAsync(client, "receipt-stale");
        var version = await GetOrderVersionAsync(client, orderId);
        var payload = new
        {
            locationId,
            notes = "stale attempt",
            lines = new[] { new { purchaseOrderLineId = lineId, qtyReceived = 1m, qtyDamaged = 0m, unitCost = 5m, batchNumber = (string?)null, expiresAt = (DateTime?)null } },
        };

        using var request = BuildReceiptRequest(orderId, $"stale-{version}", "receipt-stale-key", payload);
        using var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed, await response.Content.ReadAsStringAsync());

        using var scope = factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await context.GoodsReceipts.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        (await context.StockMovements.IgnoreQueryFilters().CountAsync(item => item.Type == Domain.Models.Inventory.MovementType.Receipt)).Should().Be(0);
        (await context.OperationIdentities.IgnoreQueryFilters().CountAsync(item => item.OperationKind == "purchasing.receipt.v2")).Should().Be(0);
    }

    [Fact]
    public async Task Same_keys_replay_invoice_landed_cost_and_close_short_without_duplicate_records()
    {
        await ExerciseRelatedPurchasingReplaysAsync(providerConnectionString: null, sharedSqlite: true);
    }

    [PostgresPurchasingFact]
    public async Task Postgres_same_keys_replay_invoice_landed_cost_and_close_short_without_duplicate_records()
    {
        await ExerciseRelatedPurchasingReplaysAsync(
            Environment.GetEnvironmentVariable("UX_OPERATION_IDENTITY_TEST_CONNECTION"), sharedSqlite: false);
    }

    private static async Task ExerciseRelatedPurchasingReplaysAsync(string? providerConnectionString, bool sharedSqlite)
    {
        await using var factory = new TestAppFactory(providerConnectionString, useSharedSqliteConnections: sharedSqlite);
        await factory.InitializeDatabaseAsync();
        using var client = factory.CreateClient();
        var suffix = "related-replay-" + Guid.NewGuid().ToString("N");
        var (orderId, lineId, locationId) = await CreateSentOrderAsync(client, suffix);
        var (supplierId, productId) = await GetOrderLineContextAsync(factory, orderId);
        var version = await GetOrderVersionAsync(client, orderId);
        using var receiptRequest = BuildReceiptRequest(orderId, version, "related-receipt-key", new
        {
            locationId,
            notes = "partial delivery",
            lines = new[] { new { purchaseOrderLineId = lineId, qtyReceived = 1m, qtyDamaged = 0m, unitCost = 5m } },
        });
        using var receiptResponse = await client.SendAsync(receiptRequest);
        receiptResponse.StatusCode.Should().Be(HttpStatusCode.OK, await receiptResponse.Content.ReadAsStringAsync());
        using var receiptJson = JsonDocument.Parse(await receiptResponse.Content.ReadAsStringAsync());
        var receiptId = receiptJson.RootElement.GetProperty("result").GetProperty("id").GetGuid();

        var invoiceVersion = await GetOrderVersionAsync(client, orderId);
        var invoiceBody = new
        {
            supplierId,
            purchaseOrderId = orderId,
            invoiceNumber = "INV-REPLAY",
            invoiceDate = DateTime.UtcNow,
            lines = new[] { new { productId, variantId = (Guid?)null, qty = 1m, unitPrice = 5m } },
        };
        var invoiceFirstTask = client.SendAsync(BuildGuardedRequest(HttpMethod.Post,
            "/api/v2/supplier-invoices", invoiceVersion, $"invoice-same-key-{suffix}", invoiceBody));
        var invoiceRetryTask = client.SendAsync(BuildGuardedRequest(HttpMethod.Post,
            "/api/v2/supplier-invoices", invoiceVersion, $"invoice-same-key-{suffix}", invoiceBody));
        using var invoiceFirst = await invoiceFirstTask;
        using var invoiceRetry = await invoiceRetryTask;
        invoiceFirst.StatusCode.Should().Be(HttpStatusCode.OK, await invoiceFirst.Content.ReadAsStringAsync());
        invoiceRetry.StatusCode.Should().Be(HttpStatusCode.OK, await invoiceRetry.Content.ReadAsStringAsync());
        using var invoiceFirstJson = JsonDocument.Parse(await invoiceFirst.Content.ReadAsStringAsync());
        using var invoiceRetryJson = JsonDocument.Parse(await invoiceRetry.Content.ReadAsStringAsync());
        var invoiceId = invoiceFirstJson.RootElement.GetProperty("result").GetProperty("id").GetGuid();
        invoiceRetryJson.RootElement.GetProperty("result").GetProperty("id").GetGuid().Should().Be(invoiceId);

        var receiptDetail = await client.GetAsync($"/api/v1/goods-receipts/{receiptId}");
        receiptDetail.StatusCode.Should().Be(HttpStatusCode.OK, await receiptDetail.Content.ReadAsStringAsync());
        using var receiptDetailJson = JsonDocument.Parse(await receiptDetail.Content.ReadAsStringAsync());
        var receiptVersion = receiptDetailJson.RootElement.GetProperty("version").GetString()!;
        var costBody = new { costType = "Freight", totalAmount = 3m, notes = "delivery" };
        var costPath = $"/api/v2/goods-receipts/{receiptId}/landed-costs";
        var costFirstTask = client.SendAsync(BuildGuardedRequest(HttpMethod.Post, costPath, receiptVersion, $"cost-same-key-{suffix}", costBody));
        var costRetryTask = client.SendAsync(BuildGuardedRequest(HttpMethod.Post, costPath, receiptVersion, $"cost-same-key-{suffix}", costBody));
        using var costFirst = await costFirstTask;
        using var costRetry = await costRetryTask;
        costFirst.StatusCode.Should().Be(HttpStatusCode.OK, await costFirst.Content.ReadAsStringAsync());
        costRetry.StatusCode.Should().Be(HttpStatusCode.OK, await costRetry.Content.ReadAsStringAsync());
        using var costFirstJson = JsonDocument.Parse(await costFirst.Content.ReadAsStringAsync());
        using var costRetryJson = JsonDocument.Parse(await costRetry.Content.ReadAsStringAsync());
        var costResult = costFirstJson.RootElement.GetProperty("result").GetProperty("lines").GetRawText();
        costRetryJson.RootElement.GetProperty("result").GetProperty("lines").GetRawText().Should().Be(costResult);

        var closeVersion = await GetOrderVersionAsync(client, orderId);
        var closeBody = new { reason = "Supplier cannot fulfil balance" };
        var closePath = $"/api/v2/purchase-orders/{orderId}/close-short";
        using var closeFirst = await client.SendAsync(BuildGuardedRequest(HttpMethod.Post, closePath, closeVersion, $"close-same-key-{suffix}", closeBody));
        closeFirst.StatusCode.Should().Be(HttpStatusCode.OK, await closeFirst.Content.ReadAsStringAsync());
        using var closeFirstJson = JsonDocument.Parse(await closeFirst.Content.ReadAsStringAsync());
        closeFirstJson.RootElement.GetProperty("result").GetProperty("status").GetInt32().Should().Be(5);
        using var closeRetry = await client.SendAsync(BuildGuardedRequest(HttpMethod.Post, closePath, closeVersion, $"close-same-key-{suffix}", closeBody));
        closeRetry.StatusCode.Should().Be(HttpStatusCode.OK);
        using var closeRetryJson = JsonDocument.Parse(await closeRetry.Content.ReadAsStringAsync());
        closeRetryJson.RootElement.GetProperty("result").GetProperty("status").GetInt32().Should().Be(5);

        using var scope = factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await context.SupplierInvoices.IgnoreQueryFilters().CountAsync(item => item.Id == invoiceId)).Should().Be(1);
        (await context.LandedCostAllocations.IgnoreQueryFilters().CountAsync(item => item.GoodsReceiptId == receiptId)).Should().Be(1);
        (await context.OperationIdentities.IgnoreQueryFilters().CountAsync(item =>
            item.OperationKind.StartsWith("purchasing.") && item.Key.EndsWith($"same-key-{suffix}"))).Should().Be(3);
    }

    private static HttpRequestMessage BuildReceiptRequest(Guid orderId, string version, string key, object payload)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v2/purchase-orders/{orderId}/receipts")
        {
            Content = JsonContent.Create(payload),
        };
        request.Headers.TryAddWithoutValidation("If-Match", $"\"{version}\"");
        request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        return request;
    }

    private static HttpRequestMessage BuildGuardedRequest(HttpMethod method, string path, string version, string key, object payload)
    {
        var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(payload) };
        request.Headers.TryAddWithoutValidation("If-Match", $"\"{version}\"");
        request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        return request;
    }

    private static async Task<(Guid SupplierId, Guid ProductId)> GetOrderLineContextAsync(TestAppFactory factory, Guid orderId)
    {
        using var scope = factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var order = await context.PurchaseOrders.IgnoreQueryFilters().Include(item => item.Lines)
            .SingleAsync(item => item.Id == orderId);
        return (order.SupplierId, order.Lines.Single().ProductId);
    }

    private static async Task<(Guid OrderId, Guid LineId, Guid LocationId)> CreateSentOrderAsync(HttpClient client, string suffix)
    {
        var registration = await client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            email = $"{suffix}@example.test",
            password = "Password1!",
            businessName = $"{suffix} store",
            country = "GH",
            currency = "GHS",
            businessType = "Retail",
        });
        registration.StatusCode.Should().Be(HttpStatusCode.Created, await registration.Content.ReadAsStringAsync());
        using var registrationJson = JsonDocument.Parse(await registration.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            registrationJson.RootElement.GetProperty("accessToken").GetString());

        var supplierResponse = await client.PostAsJsonAsync("/api/v1/suppliers", new { name = $"Supplier {suffix}" });
        supplierResponse.StatusCode.Should().Be(HttpStatusCode.OK, await supplierResponse.Content.ReadAsStringAsync());
        using var supplierJson = JsonDocument.Parse(await supplierResponse.Content.ReadAsStringAsync());
        var supplierId = supplierJson.RootElement.GetProperty("id").GetGuid();

        var locationResponse = await client.PostAsJsonAsync("/api/v1/locations", new { name = $"Warehouse {suffix}", kind = "Warehouse" });
        locationResponse.StatusCode.Should().Be(HttpStatusCode.Created, await locationResponse.Content.ReadAsStringAsync());
        using var locationJson = JsonDocument.Parse(await locationResponse.Content.ReadAsStringAsync());
        var locationId = locationJson.RootElement.GetProperty("id").GetGuid();

        var productResponse = await client.PostAsJsonAsync("/api/v1/products", new
        {
            name = $"Rice {suffix}",
            sku = $"RICE-{suffix}",
            sellingPrice = 8m,
            costPrice = 5m,
        });
        productResponse.StatusCode.Should().Be(HttpStatusCode.Created, await productResponse.Content.ReadAsStringAsync());
        using var productJson = JsonDocument.Parse(await productResponse.Content.ReadAsStringAsync());
        var productId = productJson.RootElement.GetProperty("id").GetGuid();

        var orderResponse = await client.PostAsJsonAsync("/api/v1/purchase-orders", new
        {
            supplierId,
            deliverToLocationId = locationId,
            origin = 0,
            originReferenceId = (Guid?)null,
            requiredBy = (DateTime?)null,
            notes = "test",
            lines = new[] { new { productId, description = "Rice", orderedQty = 2m, unitCost = 5m } },
        });
        orderResponse.StatusCode.Should().Be(HttpStatusCode.Created, await orderResponse.Content.ReadAsStringAsync());
        using var orderJson = JsonDocument.Parse(await orderResponse.Content.ReadAsStringAsync());
        var orderId = orderJson.RootElement.GetProperty("id").GetGuid();
        var lineId = orderJson.RootElement.GetProperty("lines")[0].GetProperty("id").GetGuid();
        var submitted = await client.PostAsync($"/api/v1/purchase-orders/{orderId}/submit", null);
        submitted.StatusCode.Should().Be(HttpStatusCode.OK, await submitted.Content.ReadAsStringAsync());
        return (orderId, lineId, locationId);
    }

    private static async Task<string> GetOrderVersionAsync(HttpClient client, Guid orderId)
    {
        var response = await client.GetAsync($"/api/v1/purchase-orders/{orderId}");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return payload.RootElement.GetProperty("version").GetString()!;
    }
}
