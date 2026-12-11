using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using InventoryX.Domain.Models;
using InventoryX.Domain.Models.Selling;
using InventoryX.Infrastructure.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace InventoryX.Presentation.Tests.Scenarios;

public sealed class UxAfterSalePostgresFactAttribute : FactAttribute
{
    public UxAfterSalePostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("UX_OPERATION_IDENTITY_TEST_CONNECTION")))
            Skip = "Set UX_OPERATION_IDENTITY_TEST_CONNECTION to a disposable PostgreSQL database.";
    }
}

public sealed class UxAfterSalePostgresScenarioTests
{
    [UxAfterSalePostgresFact]
    public async Task Http_reviewed_return_replays_by_key_and_updates_only_the_selected_line_once()
    {
        var rootConnection = Environment.GetEnvironmentVariable("UX_OPERATION_IDENTITY_TEST_CONNECTION")!;
        var schema = $"ux5_{Guid.NewGuid():N}";
        await using (var connection = new NpgsqlConnection(rootConnection))
        {
            await connection.OpenAsync();
            await using var createSchema = connection.CreateCommand();
            createSchema.CommandText = $"CREATE SCHEMA \"{schema}\"";
            await createSchema.ExecuteNonQueryAsync();
        }

        var provider = new NpgsqlConnectionStringBuilder(rootConnection) { SearchPath = schema };
        var ownerEmail = $"aftersale-{schema}@shop.gh";
        try
        {
            await using var factory = new TestAppFactory(provider.ConnectionString);
            await factory.InitializeDatabaseAsync();
            using var client = factory.CreateClient();
            var register = await client.PostAsJsonAsync("/api/v1/auth/register", new
            {
                email = ownerEmail,
                password = "Password1!",
                businessName = "After-sale provider shop",
                country = "GH",
                currency = "GHS",
                businessType = "Retail",
            });
            register.StatusCode.Should().Be(HttpStatusCode.Created, await register.Content.ReadAsStringAsync());
            using var registerJson = JsonDocument.Parse(await register.Content.ReadAsStringAsync());
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer", registerJson.RootElement.GetProperty("accessToken").GetString());

            var locationResponse = await client.PostAsJsonAsync("/api/v1/locations", new { name = "Main Shop", kind = "Shop" });
            locationResponse.StatusCode.Should().Be(HttpStatusCode.Created, await locationResponse.Content.ReadAsStringAsync());
            using var locationJson = JsonDocument.Parse(await locationResponse.Content.ReadAsStringAsync());
            var locationId = locationJson.RootElement.GetProperty("id").GetGuid();
            var productResponse = await client.PostAsJsonAsync("/api/v1/products", new
            {
                name = "Sugar 1kg",
                sku = $"SUG-{schema}",
                sellingPrice = 10m,
                costPrice = 6m,
            });
            productResponse.StatusCode.Should().Be(HttpStatusCode.Created, await productResponse.Content.ReadAsStringAsync());
            using var productJson = JsonDocument.Parse(await productResponse.Content.ReadAsStringAsync());
            var productId = productJson.RootElement.GetProperty("id").GetGuid();
            var secondProductResponse = await client.PostAsJsonAsync("/api/v1/products", new
            {
                name = "Rice 5kg",
                sku = $"RIC-{schema}",
                sellingPrice = 15m,
                costPrice = 9m,
            });
            secondProductResponse.StatusCode.Should().Be(HttpStatusCode.Created, await secondProductResponse.Content.ReadAsStringAsync());
            using var secondProductJson = JsonDocument.Parse(await secondProductResponse.Content.ReadAsStringAsync());
            var secondProductId = secondProductJson.RootElement.GetProperty("id").GetGuid();
            var stock = await client.PostAsJsonAsync("/api/v1/stock/adjustments", new
            {
                locationId,
                reasonCode = "Correction",
                lines = new[]
                {
                    new { productId, qtyDelta = 5m, unitCost = 6m },
                    new { productId = secondProductId, qtyDelta = 5m, unitCost = 9m },
                },
            });
            stock.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.Created);

            var registerResponse = await client.PostAsJsonAsync("/api/v1/registers", new { locationId, name = "Register 1" });
            registerResponse.StatusCode.Should().Be(HttpStatusCode.Created, await registerResponse.Content.ReadAsStringAsync());
            using var registerDetail = JsonDocument.Parse(await registerResponse.Content.ReadAsStringAsync());
            var registerId = registerDetail.RootElement.GetProperty("id").GetGuid();
            var shiftResponse = await client.PostAsJsonAsync($"/api/v1/registers/{registerId}/shifts", new { openingFloat = 100m });
            shiftResponse.StatusCode.Should().Be(HttpStatusCode.Created, await shiftResponse.Content.ReadAsStringAsync());
            using var shiftDetail = JsonDocument.Parse(await shiftResponse.Content.ReadAsStringAsync());
            var shiftId = shiftDetail.RootElement.GetProperty("id").GetGuid();
            var saleResponse = await client.PostAsJsonAsync("/api/v1/sales", new
            {
                clientSaleId = Guid.NewGuid(),
                registerId,
                shiftId,
                lines = new[] { new { productId, qty = 1m }, new { productId = secondProductId, qty = 1m } },
                payments = new[] { new { tender = "Cash", amount = 25m } },
            });
            saleResponse.StatusCode.Should().Be(HttpStatusCode.Created, await saleResponse.Content.ReadAsStringAsync());
            using var saleJson = JsonDocument.Parse(await saleResponse.Content.ReadAsStringAsync());
            var saleId = saleJson.RootElement.GetProperty("id").GetGuid();
            await using (var tenantScope = factory.Services.CreateAsyncScope())
            {
                var tenantContext = tenantScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var tenantId = await tenantContext.Users.IgnoreQueryFilters()
                    .Where(user => user.Email == ownerEmail)
                    .Select(user => user.TenantId)
                    .SingleAsync();
                var tenant = await tenantContext.Tenants.IgnoreQueryFilters().SingleAsync(item => item.Id == tenantId);
                tenant.ReturnAuthorizationThreshold = 0m;
                await tenantContext.SaveChangesAsync();

                var userManager = tenantScope.ServiceProvider.GetRequiredService<UserManager<User>>();
                var owner = await userManager.FindByEmailAsync(ownerEmail);
                owner.Should().NotBeNull();
                (await userManager.ResetAuthenticatorKeyAsync(owner!)).Succeeded.Should().BeTrue();
                (await userManager.SetTwoFactorEnabledAsync(owner!, true)).Succeeded.Should().BeTrue();
            }

            using var saleDetailResponse = await client.GetAsync($"/api/v1/sales/{saleId:D}");
            saleDetailResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            var etag = saleDetailResponse.Headers.ETag;
            etag.Should().NotBeNull();
            etag!.IsWeak.Should().BeFalse();
            using var saleDetail = JsonDocument.Parse(await saleDetailResponse.Content.ReadAsStringAsync());
            var selectedLine = saleDetail.RootElement.GetProperty("lines")[1].GetProperty("id").GetGuid();
            var reviewRequest = new
            {
                saleId,
                action = "return",
                refundTender = "Original",
                reason = "Customer return",
                lines = new[] { new { saleLineId = selectedLine, quantity = 1m, disposition = "ToStock" } },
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
            using var reviewJson = JsonDocument.Parse(await reviewResponse.Content.ReadAsStringAsync());
            reviewJson.RootElement.GetProperty("approvalRequired").GetBoolean().Should().BeTrue();
            var reviewId = reviewJson.RootElement.GetProperty("reviewToken").GetString();
            var key = $"pg-return-{Guid.NewGuid():N}";
            using var approvalResponse = await client.PostAsJsonAsync("/api/v2/approvals", new
            {
                reviewId,
                review = reviewRequest,
                operationKind = "return",
                idempotencyKey = key,
                managerEmail = ownerEmail,
                password = "Password1!",
                twoFactorCode = (string?)null,
            });
            approvalResponse.StatusCode.Should().Be(HttpStatusCode.OK, await approvalResponse.Content.ReadAsStringAsync());
            using var approvalJson = JsonDocument.Parse(await approvalResponse.Content.ReadAsStringAsync());
            approvalJson.RootElement.GetProperty("status").GetString().Should().Be("two_factor_required");
            var challengeId = approvalJson.RootElement.GetProperty("challengeId").GetGuid();
            string twoFactorCode;
            await using (var authScope = factory.Services.CreateAsyncScope())
            {
                var userManager = authScope.ServiceProvider.GetRequiredService<UserManager<User>>();
                var owner = await userManager.FindByEmailAsync(ownerEmail);
                owner.Should().NotBeNull();
                var authenticatorKey = await userManager.GetAuthenticatorKeyAsync(owner!);
                authenticatorKey.Should().NotBeNullOrWhiteSpace();
                twoFactorCode = GenerateAuthenticatorCode(authenticatorKey!);
            }
            using var verifyApproval = await client.PostAsJsonAsync($"/api/v2/approvals/{challengeId:D}/verify",
                new { twoFactorCode });
            verifyApproval.StatusCode.Should().Be(HttpStatusCode.Created, await verifyApproval.Content.ReadAsStringAsync());
            using var verifiedApprovalJson = JsonDocument.Parse(await verifyApproval.Content.ReadAsStringAsync());
            verifiedApprovalJson.RootElement.GetProperty("status").GetString().Should().Be("approved");
            var approvalId = verifiedApprovalJson.RootElement.GetProperty("approvalId").GetGuid();
            var commitBody = new { reviewId, review = reviewRequest, approvalId, refundTender = "Original" };

            async Task<HttpResponseMessage> CommitAsync()
            {
                var request = new HttpRequestMessage(HttpMethod.Post, "/api/v2/returns")
                {
                    Content = JsonContent.Create(commitBody),
                };
                request.Headers.IfMatch.Add(etag);
                request.Headers.Add("Idempotency-Key", key);
                return await client.SendAsync(request);
            }

            using var firstCommit = await CommitAsync();
            firstCommit.StatusCode.Should().Be(HttpStatusCode.Created, await firstCommit.Content.ReadAsStringAsync());
            firstCommit.Headers.Location.Should().NotBeNull();
            using var firstCommitJson = JsonDocument.Parse(await firstCommit.Content.ReadAsStringAsync());
            var returnId = firstCommitJson.RootElement.GetProperty("id").GetGuid();
            var operationId = firstCommitJson.RootElement.GetProperty("operationId").GetGuid();
            using var replay = await CommitAsync();
            replay.StatusCode.Should().Be(HttpStatusCode.Created, await replay.Content.ReadAsStringAsync());
            using var replayJson = JsonDocument.Parse(await replay.Content.ReadAsStringAsync());
            replayJson.RootElement.GetProperty("id").GetGuid().Should().Be(returnId);
            replayJson.RootElement.GetProperty("operationId").GetGuid().Should().Be(operationId);

            using var currentSaleResponse = await client.GetAsync($"/api/v1/sales/{saleId:D}");
            using var currentSale = JsonDocument.Parse(await currentSaleResponse.Content.ReadAsStringAsync());
            currentSale.RootElement.GetProperty("lines")[0].GetProperty("qtyReturned").GetDecimal().Should().Be(0m);
            currentSale.RootElement.GetProperty("lines")[1].GetProperty("qtyReturned").GetDecimal().Should().Be(1m);
            using var scope = factory.Services.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await context.ReturnTransactions.IgnoreQueryFilters().CountAsync(item => item.OriginalSaleId == saleId)).Should().Be(1);
            (await context.ReturnLines.IgnoreQueryFilters().CountAsync(item => item.ReturnTransactionId == returnId && item.SaleLineId == selectedLine)).Should().Be(1);
        }
        finally
        {
            await using var connection = new NpgsqlConnection(rootConnection);
            await connection.OpenAsync();
            await using var dropSchema = connection.CreateCommand();
            dropSchema.CommandText = $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE";
            await dropSchema.ExecuteNonQueryAsync();
        }
    }

    private static string GenerateAuthenticatorCode(string base32Key)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>();
        var buffer = 0;
        var bits = 0;
        foreach (var character in base32Key.TrimEnd('='))
        {
            buffer = (buffer << 5) | alphabet.IndexOf(character);
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                bytes.Add((byte)(buffer >> bits));
                buffer &= (1 << bits) - 1;
            }
        }
        var counter = BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30));
        var hash = HMACSHA1.HashData(bytes.ToArray(), counter);
        var offset = hash[^1] & 0x0f;
        var binary = ((hash[offset] & 0x7f) << 24) | ((hash[offset + 1] & 0xff) << 16)
            | ((hash[offset + 2] & 0xff) << 8) | (hash[offset + 3] & 0xff);
        return (binary % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }
}
