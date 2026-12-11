using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using InventoryX.Presentation.Tests.Scenarios;

namespace InventoryX.Presentation.Tests;

[Collection("UX after-sale contract SQLite")]
public sealed class UxAfterSaleContractTests
{
    [Fact]
    public async Task Sale_detail_contract_includes_partial_return_eligibility_and_source_version()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        using var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        var sale = schemas.GetProperty("InventoryX.Application.DTOs.Selling.SaleDto").GetProperty("properties");
        var line = schemas.GetProperty("InventoryX.Application.DTOs.Selling.SaleLineDto").GetProperty("properties");

        sale.TryGetProperty("version", out _).Should().BeTrue();
        sale.TryGetProperty("allowedActions", out _).Should().BeTrue();
        sale.TryGetProperty("blockerCodes", out _).Should().BeTrue();
        line.TryGetProperty("qtyReturned", out _).Should().BeTrue();
        line.TryGetProperty("qtyReturnable", out _).Should().BeTrue();
        line.TryGetProperty("allowedActions", out _).Should().BeTrue();
        line.TryGetProperty("blockerCodes", out _).Should().BeTrue();
    }

    [Fact]
    public async Task V2_documents_review_and_guarded_commit_routes_with_precondition_failures()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        using var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v2/swagger.json"));
        document.RootElement.GetProperty("info").GetProperty("title").GetString().Should().Be("InventoryX API");
        document.RootElement.GetProperty("info").GetProperty("description").GetString().Should().Contain("after-sale");
        var paths = document.RootElement.GetProperty("paths");

        AssertPost(paths, "/api/v2/returns/reviews", "200");
        AssertPost(paths, "/api/v2/returns/exchange-reviews", "200");
        AssertPost(paths, "/api/v2/sales/{id}/void-reviews", "200");
        AssertPost(paths, "/api/v2/returns", "201");
        AssertPost(paths, "/api/v2/returns/exchange", "201");
        AssertPost(paths, "/api/v2/sales/{id}/void", "200");

        var openApi = document.RootElement.ToString();
        openApi.Should().Contain("412");
        openApi.Should().Contain("428");
        openApi.Should().Contain("Idempotency-Key");
        openApi.Should().Contain("If-Match");
    }

    [Fact]
    public async Task Review_and_commit_routes_require_an_authenticated_actor()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        var review = await client.PostAsJsonAsync("/api/v2/returns/reviews", new
        {
            originalSaleId = Guid.NewGuid(),
            lines = Array.Empty<object>(),
            refundTender = "Cash",
            reason = "Customer return",
            sourceVersion = "sale-v1",
        });
        var commit = await client.PostAsJsonAsync("/api/v2/returns", new { reviewId = Guid.NewGuid() });

        review.StatusCode.Should().Be(System.Net.HttpStatusCode.Unauthorized);
        commit.StatusCode.Should().Be(System.Net.HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Sale_detail_does_not_disclose_another_tenants_record_to_an_owner()
    {
        await using var factory = new TestAppFactory();
        await factory.InitializeDatabaseAsync();
        using var owner = factory.CreateClient();
        await RegisterOwnerAsync(owner, "owner-a@example.test", "Tenant A");
        var saleId = await CreateSaleAsync(owner);
        var ownSale = await owner.GetAsync($"/api/v1/sales/{saleId}");
        ownSale.StatusCode.Should().Be(HttpStatusCode.OK);
        ownSale.Headers.ETag.Should().NotBeNull();
        ownSale.Headers.ETag!.Tag.Should().NotStartWith("W/");

        using var otherOwner = factory.CreateClient();
        await RegisterOwnerAsync(otherOwner, "owner-b@example.test", "Tenant B");
        var response = await otherOwner.GetAsync($"/api/v1/sales/{saleId}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("Tenant A");
    }

    [Fact]
    public async Task Reviewed_return_uses_strong_etag_and_replays_the_original_result_without_duplicate_effects()
    {
        await using var factory = new TestAppFactory();
        await factory.InitializeDatabaseAsync();
        using var client = factory.CreateClient();
        await RegisterOwnerAsync(client, "review-owner@example.test", "Review tenant");
        var saleId = await CreateSaleAsync(client);
        var detailResponse = await client.GetAsync($"/api/v1/sales/{saleId}");
        detailResponse.EnsureSuccessStatusCode();
        var etag = detailResponse.Headers.ETag!;
        using var detail = JsonDocument.Parse(await detailResponse.Content.ReadAsStringAsync());
        var saleLineId = detail.RootElement.GetProperty("lines")[0].GetProperty("id").GetGuid();
        var reviewRequest = new
        {
            saleId,
            action = "return",
            refundTender = "Original",
            lines = new[] { new { saleLineId, quantity = 1m, disposition = "ToStock" } },
            replacementLines = Array.Empty<object>(),
            payments = Array.Empty<object>(),
        };
        using var reviewMessage = new HttpRequestMessage(HttpMethod.Post, "/api/v2/returns/reviews")
        {
            Content = JsonContent.Create(reviewRequest),
        };
        reviewMessage.Headers.IfMatch.Add(etag);
        using var reviewResponse = await client.SendAsync(reviewMessage);
        reviewResponse.StatusCode.Should().Be(HttpStatusCode.OK, await reviewResponse.Content.ReadAsStringAsync());
        using var review = JsonDocument.Parse(await reviewResponse.Content.ReadAsStringAsync());
        var reviewId = review.RootElement.GetProperty("reviewToken").GetString();
        var reviewBody = new { reviewId, review = reviewRequest, refundTender = "Original" };

        async Task<HttpResponseMessage> CommitAsync()
        {
            var message = new HttpRequestMessage(HttpMethod.Post, "/api/v2/returns")
            {
                Content = JsonContent.Create(reviewBody),
            };
            message.Headers.IfMatch.Add(etag);
            message.Headers.Add("Idempotency-Key", "return-route-replay-1");
            return await client.SendAsync(message);
        }

        using var first = await CommitAsync();
        first.StatusCode.Should().Be(HttpStatusCode.Created, await first.Content.ReadAsStringAsync());
        using var firstResult = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var returnId = firstResult.RootElement.GetProperty("id").GetGuid();
        firstResult.RootElement.GetProperty("operationId").GetGuid().Should().NotBeEmpty();
        first.Headers.Location.Should().NotBeNull();
        using var replay = await CommitAsync();
        replay.StatusCode.Should().Be(HttpStatusCode.Created, await replay.Content.ReadAsStringAsync());
        using var replayResult = JsonDocument.Parse(await replay.Content.ReadAsStringAsync());
        replayResult.RootElement.GetProperty("id").GetGuid().Should().Be(returnId);
    }

    private static void AssertPost(JsonElement paths, string path, string successStatus)
    {
        var post = paths.GetProperty(path).GetProperty("post");
        post.GetProperty("responses").TryGetProperty(successStatus, out _).Should().BeTrue();
        post.GetProperty("responses").TryGetProperty("409", out _).Should().BeTrue();
    }

    private static async Task RegisterOwnerAsync(HttpClient client, string email, string businessName)
    {
        var response = await client.PostAsJsonAsync("/api/v1/auth/register", new
        {
            email,
            password = "Password1!",
            businessName,
            country = "GH",
            currency = "GHS",
            businessType = "Retail",
        });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var token = payload.RootElement.GetProperty("accessToken").GetString();
        token.Should().NotBeNullOrWhiteSpace();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private static async Task<Guid> CreateSaleAsync(HttpClient client)
    {
        var locationResponse = await client.PostAsJsonAsync("/api/v1/locations", new { name = "Main Shop", kind = "Shop" });
        locationResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        using var locationPayload = JsonDocument.Parse(await locationResponse.Content.ReadAsStringAsync());
        var locationId = locationPayload.RootElement.GetProperty("id").GetGuid();

        var productResponse = await client.PostAsJsonAsync("/api/v1/products", new
        {
            name = "Sugar 1kg",
            sku = "SUG-001",
            sellingPrice = 10m,
            costPrice = 6m,
        });
        productResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        using var productPayload = JsonDocument.Parse(await productResponse.Content.ReadAsStringAsync());
        var productId = productPayload.RootElement.GetProperty("id").GetGuid();

        var stock = await client.PostAsJsonAsync("/api/v1/stock/adjustments", new
        {
            locationId,
            reasonCode = "Correction",
            lines = new[] { new { productId, qtyDelta = 5m, unitCost = 6m } },
        });
        stock.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.Created);

        var register = await client.PostAsJsonAsync("/api/v1/registers", new { locationId, name = "Register 1" });
        register.StatusCode.Should().Be(HttpStatusCode.Created);
        using var registerPayload = JsonDocument.Parse(await register.Content.ReadAsStringAsync());
        var registerId = registerPayload.RootElement.GetProperty("id").GetGuid();

        var shift = await client.PostAsJsonAsync($"/api/v1/registers/{registerId}/shifts", new { openingFloat = 100m });
        shift.StatusCode.Should().Be(HttpStatusCode.Created);
        using var shiftPayload = JsonDocument.Parse(await shift.Content.ReadAsStringAsync());
        var shiftId = shiftPayload.RootElement.GetProperty("id").GetGuid();

        var sale = await client.PostAsJsonAsync("/api/v1/sales", new
        {
            clientSaleId = Guid.NewGuid(),
            registerId,
            shiftId,
            lines = new[] { new { productId, qty = 1m } },
            payments = new[] { new { tender = "Cash", amount = 20m } },
        });
        sale.StatusCode.Should().Be(HttpStatusCode.Created, await sale.Content.ReadAsStringAsync());
        using var salePayload = JsonDocument.Parse(await sale.Content.ReadAsStringAsync());
        return salePayload.RootElement.GetProperty("id").GetGuid();
    }
}

[CollectionDefinition("UX after-sale contract SQLite", DisableParallelization = true)]
public sealed class UxAfterSaleContractCollection { }
