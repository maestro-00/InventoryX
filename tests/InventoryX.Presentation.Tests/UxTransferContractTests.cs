using System.Text.Json;
using InventoryX.Presentation.Tests.Scenarios;

namespace InventoryX.Presentation.Tests;

[Collection("UX transfer contract SQLite")]
public sealed class UxTransferContractTests
{
    [Fact]
    public async Task V2_transfer_contract_exposes_saved_detail_dispatch_and_incremental_receipts()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        using var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v2/swagger.json"));
        var paths = document.RootElement.GetProperty("paths");

        paths.TryGetProperty("/api/v2/transfers", out var list).Should().BeTrue();
        list.TryGetProperty("get", out _).Should().BeTrue();
        list.TryGetProperty("post", out _).Should().BeTrue();
        paths.TryGetProperty("/api/v2/transfers/{id}", out var detail).Should().BeTrue();
        detail.TryGetProperty("get", out _).Should().BeTrue();
        paths.TryGetProperty("/api/v2/transfers/{id}/dispatch", out _).Should().BeTrue();
        paths.TryGetProperty("/api/v2/transfers/{id}/cancel", out var cancel).Should().BeTrue();
        cancel.TryGetProperty("post", out _).Should().BeTrue();
        paths.TryGetProperty("/api/v2/transfers/{id}/receipts", out var receipts).Should().BeTrue();
        receipts.TryGetProperty("get", out _).Should().BeTrue();
        receipts.TryGetProperty("post", out var receipt).Should().BeTrue();
        receipt.GetProperty("parameters").EnumerateArray()
            .Select(parameter => parameter.GetProperty("name").GetString())
            .Should().Contain("If-Match").And.Contain("Idempotency-Key");
        receipt.GetProperty("responses").TryGetProperty("412", out _).Should().BeTrue();
        document.RootElement.ToString().Should().Contain("quantityReceived").And
            .Contain("outstandingQuantity").And.Contain("finalShortage").And.Contain("protocolVersion");
    }

    [Fact]
    public async Task Transfer_receipt_contract_documents_remainder_final_shortage_and_retry_identity()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        using var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v2/swagger.json"));
        var contract = document.RootElement.ToString();

        contract.Should().Contain("quantityReceived");
        contract.Should().Contain("protocolVersion");
        contract.Should().Contain("outstandingQuantity");
        contract.Should().Contain("finalShortage");
        contract.Should().Contain("Idempotency-Key");
        contract.Should().Contain("If-Match");
        contract.Should().Contain("412");
    }

    [Fact]
    public async Task Legacy_v1_receive_route_remains_available_for_legacy_transfers()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        using var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
        var paths = document.RootElement.GetProperty("paths");

        paths.TryGetProperty("/api/v1/transfers/{id}/receive", out _).Should().BeTrue();
    }
}
