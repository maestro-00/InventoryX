using System.Text.Json;
using InventoryX.Presentation.Tests.Scenarios;

namespace InventoryX.Presentation.Tests;

[Collection("UX purchasing read contract SQLite")]
public sealed class UxPurchasingReadContractTests
{
    [Fact]
    public async Task Purchasing_contract_exposes_reopenable_saved_order_receipt_invoice_and_cost_reads()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        using var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
        var paths = document.RootElement.GetProperty("paths");

        AssertGet(paths, "/api/v1/purchase-orders/{id}");
        AssertGet(paths, "/api/v1/purchase-orders/{id}/receipts");
        AssertGet(paths, "/api/v1/goods-receipts/{id}");
        AssertGet(paths, "/api/v1/supplier-invoices");
        AssertGet(paths, "/api/v1/supplier-invoices/{id}");
        AssertGet(paths, "/api/v1/goods-receipts/{id}/landed-costs");

        var contract = document.RootElement.ToString();
        contract.Should().Contain("purchaseOrderId")
            .And.Contain("supplierId")
            .And.Contain("pageSize");
    }

    [Fact]
    public async Task Saved_order_reads_document_denial_for_a_same_tenant_location_outside_the_users_scope()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        using var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
        var detail = document.RootElement.GetProperty("paths")
            .GetProperty("/api/v1/purchase-orders/{id}").GetProperty("get");

        detail.GetProperty("responses").TryGetProperty("403", out _).Should().BeTrue(
            "a tenant member without access to the order's delivery location must be denied");
    }

    [Fact]
    public async Task Guarded_v2_purchasing_effects_require_parent_etag_and_idempotency_key()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        using var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v2/swagger.json"));
        var paths = document.RootElement.GetProperty("paths");

        AssertGuardedPost(paths, "/api/v2/purchase-orders/{id}/receipts");
        AssertGuardedPost(paths, "/api/v2/purchase-orders/{id}/close-short");
        AssertGuardedPost(paths, "/api/v2/supplier-invoices");
        AssertGuardedPost(paths, "/api/v2/goods-receipts/{id}/landed-costs");
    }

    private static void AssertGet(JsonElement paths, string path)
    {
        paths.TryGetProperty(path, out var item).Should().BeTrue($"missing saved purchasing read {path}");
        item.TryGetProperty("get", out _).Should().BeTrue($"missing GET operation for {path}");
    }

    private static void AssertGuardedPost(JsonElement paths, string path)
    {
        paths.TryGetProperty(path, out var item).Should().BeTrue($"missing guarded purchasing write {path}");
        var post = item.GetProperty("post");
        post.GetProperty("parameters").EnumerateArray()
            .Select(parameter => parameter.GetProperty("name").GetString())
            .Should().Contain("If-Match").And.Contain("Idempotency-Key");
        post.GetProperty("responses").TryGetProperty("412", out _).Should().BeTrue();
        post.GetProperty("responses").TryGetProperty("428", out _).Should().BeTrue();
    }
}
