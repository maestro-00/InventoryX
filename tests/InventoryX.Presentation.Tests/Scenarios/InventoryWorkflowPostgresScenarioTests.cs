using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using InventoryX.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace InventoryX.Presentation.Tests.Scenarios;

public sealed class InventoryWorkflowPostgresFactAttribute : FactAttribute
{
    public InventoryWorkflowPostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("UX_OPERATION_IDENTITY_TEST_CONNECTION")))
            Skip = "Set UX_OPERATION_IDENTITY_TEST_CONNECTION to a disposable PostgreSQL database.";
    }
}

public sealed class InventoryWorkflowPostgresScenarioTests
{
    [InventoryWorkflowPostgresFact]
    public async Task Http_count_and_incremental_transfer_preserve_all_lines_and_receipt_effects()
    {
        var rootConnection = Environment.GetEnvironmentVariable("UX_OPERATION_IDENTITY_TEST_CONNECTION")!;
        var schema = $"ux8_{Guid.NewGuid():N}";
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
                email = $"inventory-{schema}@shop.gh",
                password = "Password1!",
                businessName = "Inventory provider shop",
                country = "GH",
                currency = "GHS",
                businessType = "Retail",
            });
            registration.StatusCode.Should().Be(HttpStatusCode.Created, await registration.Content.ReadAsStringAsync());
            using var registrationJson = JsonDocument.Parse(await registration.Content.ReadAsStringAsync());
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", registrationJson.RootElement.GetProperty("accessToken").GetString());

            var source = await CreateLocation(client, "Source");
            var destination = await CreateLocation(client, "Destination");
            var sugar = await CreateProduct(client, $"SUG-{schema}", "Sugar 1kg");
            var rice = await CreateProduct(client, $"RIC-{schema}", "Rice 5kg");
            await SeedStock(client, source, sugar, 10);
            await SeedStock(client, source, rice, 8);

            var rolesResponse = await client.GetAsync("/api/v1/roles");
            rolesResponse.StatusCode.Should().Be(HttpStatusCode.OK, await rolesResponse.Content.ReadAsStringAsync());
            var cashierRoleId = (await ReadJson(rolesResponse)).EnumerateArray()
                .Single(role => role.GetProperty("name").GetString() == "Cashier").GetProperty("id").GetGuid();
            var cashierEmail = $"cashier-{schema}@shop.gh";
            var invitation = await client.PostAsJsonAsync("/api/v1/users/invitations", new
            {
                email = cashierEmail,
                roleId = cashierRoleId,
                locationScope = source.ToString("D"),
            });
            invitation.StatusCode.Should().Be(HttpStatusCode.Created, await invitation.Content.ReadAsStringAsync());
            var invite = await ReadJson(invitation);
            var cashierPassword = "Cashier1!Password";
            var accepted = await client.PostAsJsonAsync($"/api/v1/users/invitations/{invite.GetProperty("userId").GetString()}/accept", new
            {
                token = invite.GetProperty("inviteToken").GetString(),
                password = cashierPassword,
            });
            accepted.StatusCode.Should().Be(HttpStatusCode.NoContent, await accepted.Content.ReadAsStringAsync());
            using var cashierClient = factory.CreateClient();
            var cashierLogin = await cashierClient.PostAsJsonAsync("/api/v1/auth/login", new
            {
                email = cashierEmail,
                password = cashierPassword,
                twoFactorCode = (string?)null,
            });
            cashierLogin.StatusCode.Should().Be(HttpStatusCode.OK, await cashierLogin.Content.ReadAsStringAsync());
            cashierClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await ReadJson(cashierLogin)).GetProperty("accessToken").GetString());
            var deniedCountRead = await cashierClient.GetAsync("/api/v2/counts");
            deniedCountRead.StatusCode.Should().Be(HttpStatusCode.Forbidden, await deniedCountRead.Content.ReadAsStringAsync());

            var countOpenKey = Guid.NewGuid().ToString("D");
            using var openCount = new HttpRequestMessage(HttpMethod.Post, "/api/v2/counts")
            {
                Content = JsonContent.Create(new { locationId = source, scope = "Full", productIds = Array.Empty<Guid>(), categoryId = (Guid?)null }),
            };
            openCount.Headers.Add("Idempotency-Key", countOpenKey);
            var countResponse = await client.SendAsync(openCount);
            countResponse.StatusCode.Should().Be(HttpStatusCode.Created, await countResponse.Content.ReadAsStringAsync());
            var count = await ReadJson(countResponse);
            count.GetProperty("totalLines").GetInt32().Should().Be(2);
            var countId = count.GetProperty("id").GetGuid();
            var countVersion = count.GetProperty("version").GetString()!;

            Guid countOperationId;
            using (var scope = factory.Services.CreateScope())
            {
                var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                countOperationId = await context.OperationIdentities.IgnoreQueryFilters()
                    .Where(operation => operation.Key == countOpenKey)
                    .Select(operation => operation.Id)
                    .SingleAsync();
            }
            using var operationById = await client.GetAsync($"/api/v2/operations/{countOperationId:D}");
            operationById.StatusCode.Should().Be(HttpStatusCode.OK, await operationById.Content.ReadAsStringAsync());
            var operationByIdJson = await ReadJson(operationById);
            operationByIdJson.GetProperty("state").GetString().Should().Be("Completed");
            operationByIdJson.GetProperty("resultReferenceId").GetString().Should().Be(countId.ToString("D"));
            using var operationByKeyRequest = new HttpRequestMessage(HttpMethod.Get,
                "/api/v2/operations/by-key?operationKind=inventory.count.open");
            operationByKeyRequest.Headers.Add("Idempotency-Key", countOpenKey);
            using var operationByKey = await client.SendAsync(operationByKeyRequest);
            operationByKey.StatusCode.Should().Be(HttpStatusCode.OK, await operationByKey.Content.ReadAsStringAsync());
            (await ReadJson(operationByKey)).GetProperty("operationId").GetGuid().Should().Be(countOperationId);
            using var foreignActorStatus = await cashierClient.GetAsync($"/api/v2/operations/{countOperationId:D}");
            foreignActorStatus.StatusCode.Should().Be(HttpStatusCode.NotFound);
            using var foreignActorByKeyRequest = new HttpRequestMessage(HttpMethod.Get,
                "/api/v2/operations/by-key?operationKind=inventory.count.open");
            foreignActorByKeyRequest.Headers.Add("Idempotency-Key", countOpenKey);
            using var foreignActorByKey = await cashierClient.SendAsync(foreignActorByKeyRequest);
            foreignActorByKey.StatusCode.Should().Be(HttpStatusCode.NotFound);

            var countLinesResponse = await client.GetAsync($"/api/v2/counts/{countId}/lines?page=1&pageSize=200");
            countLinesResponse.StatusCode.Should().Be(HttpStatusCode.OK, await countLinesResponse.Content.ReadAsStringAsync());
            var countLines = await ReadJson(countLinesResponse);
            var lines = countLines.GetProperty("items").EnumerateArray().ToArray();
            lines.Should().HaveCount(2);
            lines.Select(line => line.GetProperty("productId").GetGuid()).Should().BeEquivalentTo([sugar, rice]);

            using var updateCountRequest = new HttpRequestMessage(HttpMethod.Put, $"/api/v2/counts/{countId}/lines")
            {
                Content = JsonContent.Create(new
                {
                    lines = lines.Select(line => new { lineId = line.GetProperty("id").GetGuid(), countedQty = line.GetProperty("productId").GetGuid() == sugar ? 10m : 8m }),
                }),
            };
            updateCountRequest.Headers.TryAddWithoutValidation("If-Match", ETag(countVersion));
            var updateCount = await client.SendAsync(updateCountRequest);
            updateCount.StatusCode.Should().Be(HttpStatusCode.OK, await updateCount.Content.ReadAsStringAsync());
            var updatedCount = await ReadJson(updateCount);
            var submitted = await PostWithVersion(client, $"/api/v2/counts/{countId}/submit", updatedCount.GetProperty("version").GetString()!);
            submitted.StatusCode.Should().Be(HttpStatusCode.OK, await submitted.Content.ReadAsStringAsync());
            var submittedCount = await ReadJson(submitted);
            using var approve = new HttpRequestMessage(HttpMethod.Post, $"/api/v2/counts/{countId}/approve")
            {
                Content = JsonContent.Create(new { reason = "Provider multi-line count review" }),
            };
            approve.Headers.TryAddWithoutValidation("If-Match", ETag(submittedCount.GetProperty("version").GetString()!));
            approve.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
            var approved = await client.SendAsync(approve);
            approved.StatusCode.Should().Be(HttpStatusCode.OK, await approved.Content.ReadAsStringAsync());

            var transferRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v2/transfers")
            {
                Content = JsonContent.Create(new
                {
                    fromLocationId = source,
                    toLocationId = destination,
                    lines = new[] { new { productId = sugar, quantity = 4m }, new { productId = rice, quantity = 3m } },
                }),
            };
            transferRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
            var createdTransfer = await client.SendAsync(transferRequest);
            createdTransfer.StatusCode.Should().Be(HttpStatusCode.Created, await createdTransfer.Content.ReadAsStringAsync());
            var transfer = await ReadJson(createdTransfer);
            transfer.GetProperty("lines").GetArrayLength().Should().Be(2);
            var transferId = transfer.GetProperty("id").GetGuid();
            var legacyDispatch = await client.PostAsync($"/api/v1/transfers/{transferId}/dispatch", null);
            legacyDispatch.StatusCode.Should().Be(HttpStatusCode.Conflict, await legacyDispatch.Content.ReadAsStringAsync());
            using (var transferAfterLegacyAttempt = JsonDocument.Parse(await client.GetStringAsync($"/api/v2/transfers/{transferId}")))
                transferAfterLegacyAttempt.RootElement.GetProperty("status").GetString().Should().Be("Draft");
            var dispatched = await PostWithVersionAndKey(client, $"/api/v2/transfers/{transferId}/dispatch", transfer.GetProperty("version").GetString()!);
            dispatched.StatusCode.Should().Be(HttpStatusCode.OK, await dispatched.Content.ReadAsStringAsync());
            transfer = await ReadJson(dispatched);

            var transferLines = transfer.GetProperty("lines").EnumerateArray().ToArray();
            var sugarLine = transferLines.Single(line => line.GetProperty("productId").GetGuid() == sugar);
            var riceLine = transferLines.Single(line => line.GetProperty("productId").GetGuid() == rice);
            var firstReceiptExpectedVersion = transfer.GetProperty("version").GetString()!;
            var firstReceiptKey = Guid.NewGuid().ToString("D");
            var firstReceipt = await Receive(client, transferId, firstReceiptExpectedVersion, new[]
            {
                new { lineId = sugarLine.GetProperty("id").GetGuid(), quantityReceived = 1m },
                new { lineId = riceLine.GetProperty("id").GetGuid(), quantityReceived = 2m },
            }, isFinal: false, discrepancyReason: (string?)null, firstReceiptKey);
            firstReceipt.StatusCode.Should().Be(HttpStatusCode.OK, await firstReceipt.Content.ReadAsStringAsync());
            transfer = await ReadJson(firstReceipt);
            var replayedFirstReceipt = await Receive(client, transferId, firstReceiptExpectedVersion, new[]
            {
                new { lineId = sugarLine.GetProperty("id").GetGuid(), quantityReceived = 1m },
                new { lineId = riceLine.GetProperty("id").GetGuid(), quantityReceived = 2m },
            }, isFinal: false, discrepancyReason: (string?)null, firstReceiptKey);
            replayedFirstReceipt.StatusCode.Should().Be(HttpStatusCode.OK, await replayedFirstReceipt.Content.ReadAsStringAsync());
            var replayedTransfer = await ReadJson(replayedFirstReceipt);
            replayedTransfer.GetProperty("version").GetString().Should().Be(transfer.GetProperty("version").GetString());
            var partiallyReceivedLines = transfer.GetProperty("lines").EnumerateArray().ToArray();
            partiallyReceivedLines.Single(line => line.GetProperty("productId").GetGuid() == sugar).GetProperty("outstandingQuantity").GetDecimal().Should().Be(3m);
            partiallyReceivedLines.Single(line => line.GetProperty("productId").GetGuid() == rice).GetProperty("outstandingQuantity").GetDecimal().Should().Be(1m);

            var secondReceipt = await Receive(client, transferId, transfer.GetProperty("version").GetString()!, new[]
            {
                new { lineId = sugarLine.GetProperty("id").GetGuid(), quantityReceived = 3m },
                new { lineId = riceLine.GetProperty("id").GetGuid(), quantityReceived = 1m },
            }, isFinal: true, discrepancyReason: (string?)null);
            secondReceipt.StatusCode.Should().Be(HttpStatusCode.OK, await secondReceipt.Content.ReadAsStringAsync());
            var completedTransfer = await ReadJson(secondReceipt);
            completedTransfer.GetProperty("status").GetString().Should().Contain("Received");
            completedTransfer.GetProperty("lines").EnumerateArray().Should().OnlyContain(line => line.GetProperty("outstandingQuantity").GetDecimal() == 0m);

            var receiptsResponse = await client.GetAsync($"/api/v2/transfers/{transferId}/receipts?page=1&pageSize=20");
            receiptsResponse.StatusCode.Should().Be(HttpStatusCode.OK, await receiptsResponse.Content.ReadAsStringAsync());
            (await ReadJson(receiptsResponse)).GetProperty("items").GetArrayLength().Should().Be(2);
            var stockAtDestination = await client.GetAsync($"/api/v1/stock?page=1&pageSize=200&locationId={destination}");
            stockAtDestination.StatusCode.Should().Be(HttpStatusCode.OK, await stockAtDestination.Content.ReadAsStringAsync());
            var destinationStock = (await ReadJson(stockAtDestination)).GetProperty("items").EnumerateArray().ToArray();
            destinationStock.Single(item => item.GetProperty("productId").GetGuid() == sugar).GetProperty("qtyOnHand").GetDecimal().Should().Be(4m);
            destinationStock.Single(item => item.GetProperty("productId").GetGuid() == rice).GetProperty("qtyOnHand").GetDecimal().Should().Be(3m);

            var shortageTransferRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v2/transfers")
            {
                Content = JsonContent.Create(new
                {
                    fromLocationId = source,
                    toLocationId = destination,
                    lines = new[] { new { productId = sugar, quantity = 2m } },
                }),
            };
            shortageTransferRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
            var shortageCreated = await client.SendAsync(shortageTransferRequest);
            shortageCreated.StatusCode.Should().Be(HttpStatusCode.Created, await shortageCreated.Content.ReadAsStringAsync());
            var shortageTransfer = await ReadJson(shortageCreated);
            var shortageTransferId = shortageTransfer.GetProperty("id").GetGuid();
            var shortageDispatched = await PostWithVersionAndKey(client, $"/api/v2/transfers/{shortageTransferId}/dispatch", shortageTransfer.GetProperty("version").GetString()!);
            shortageDispatched.StatusCode.Should().Be(HttpStatusCode.OK, await shortageDispatched.Content.ReadAsStringAsync());
            shortageTransfer = await ReadJson(shortageDispatched);
            var shortageLineId = shortageTransfer.GetProperty("lines")[0].GetProperty("id").GetGuid();
            var finalShortage = await Receive(client, shortageTransferId, shortageTransfer.GetProperty("version").GetString()!,
                [new { lineId = shortageLineId, quantityReceived = 1m }], isFinal: true, discrepancyReason: "One unit not delivered");
            finalShortage.StatusCode.Should().Be(HttpStatusCode.OK, await finalShortage.Content.ReadAsStringAsync());
            var finalizedShortage = await ReadJson(finalShortage);
            finalizedShortage.GetProperty("status").GetString().Should().Be("ReceivedWithDiscrepancy");
            finalizedShortage.GetProperty("finalShortage").GetBoolean().Should().BeTrue();
            finalizedShortage.GetProperty("discrepancyReason").GetString().Should().Be("One unit not delivered");
            var shortageReceiptsResponse = await client.GetAsync($"/api/v2/transfers/{shortageTransferId}/receipts?page=1&pageSize=20");
            shortageReceiptsResponse.StatusCode.Should().Be(HttpStatusCode.OK, await shortageReceiptsResponse.Content.ReadAsStringAsync());
            var shortageReceipts = (await ReadJson(shortageReceiptsResponse)).GetProperty("items").EnumerateArray().ToArray();
            shortageReceipts.Should().ContainSingle(receipt => receipt.GetProperty("isFinal").GetBoolean() && receipt.GetProperty("finalShortage").GetBoolean());

            var stockVersionResponse = await client.GetAsync($"/api/v2/stock/version?locationId={source}&productId={sugar}");
            stockVersionResponse.StatusCode.Should().Be(HttpStatusCode.OK, await stockVersionResponse.Content.ReadAsStringAsync());
            var stockVersion = (await ReadJson(stockVersionResponse)).GetProperty("version").GetString()!;
            var stockAdjustmentKey = Guid.NewGuid().ToString("D");
            var stockAdjustment = await AdjustStock(client, source, sugar, stockVersion, stockAdjustmentKey);
            stockAdjustment.StatusCode.Should().Be(HttpStatusCode.OK, await stockAdjustment.Content.ReadAsStringAsync());
            var stockAdjustmentResult = await ReadJson(stockAdjustment);
            var replayedStockAdjustment = await AdjustStock(client, source, sugar, stockVersion, stockAdjustmentKey);
            replayedStockAdjustment.StatusCode.Should().Be(HttpStatusCode.OK, await replayedStockAdjustment.Content.ReadAsStringAsync());
            (await ReadJson(replayedStockAdjustment)).GetProperty("result").GetRawText().Should().Be(stockAdjustmentResult.GetProperty("result").GetRawText());
            var sourceStock = await client.GetAsync($"/api/v1/stock?page=1&pageSize=200&locationId={source}");
            sourceStock.StatusCode.Should().Be(HttpStatusCode.OK, await sourceStock.Content.ReadAsStringAsync());
            (await ReadJson(sourceStock)).GetProperty("items").EnumerateArray().Single(item => item.GetProperty("productId").GetGuid() == sugar)
                .GetProperty("qtyOnHand").GetDecimal().Should().Be(6m);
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

    private static async Task<Guid> CreateLocation(HttpClient client, string name)
    {
        var response = await client.PostAsJsonAsync("/api/v1/locations", new { name, kind = "Shop" });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await ReadJson(response)).GetProperty("id").GetGuid();
    }

    private static async Task<Guid> CreateProduct(HttpClient client, string sku, string name)
    {
        var response = await client.PostAsJsonAsync("/api/v1/products", new { name, sku, sellingPrice = 10m, costPrice = 6m });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await ReadJson(response)).GetProperty("id").GetGuid();
    }

    private static async Task SeedStock(HttpClient client, Guid locationId, Guid productId, decimal quantity)
    {
        var response = await client.PostAsJsonAsync("/api/v1/stock/adjustments", new
        {
            locationId,
            reasonCode = "Correction",
            note = "PostgreSQL workflow fixture",
            lines = new[] { new { productId, qtyDelta = quantity, unitCost = 6m } },
        });
        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.Created);
    }

    private static async Task<HttpResponseMessage> Receive(HttpClient client, Guid transferId, string version, object[] lines, bool isFinal, string? discrepancyReason, string? idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v2/transfers/{transferId}/receipts")
        {
            Content = JsonContent.Create(new { lines, isFinal, discrepancyReason }),
        };
        request.Headers.TryAddWithoutValidation("If-Match", ETag(version));
        request.Headers.Add("Idempotency-Key", idempotencyKey ?? Guid.NewGuid().ToString("D"));
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> AdjustStock(HttpClient client, Guid locationId, Guid productId, string version, string idempotencyKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v2/stock/adjustments")
        {
            Content = JsonContent.Create(new
            {
                locationId,
                reasonCode = "Correction",
                note = "PostgreSQL guarded replay fixture",
                lines = new[] { new { productId, variantId = (Guid?)null, quantity = 2m, direction = "Increase", unitCost = 6m } },
            }),
        };
        request.Headers.TryAddWithoutValidation("If-Match", ETag(version));
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> PostWithVersion(HttpClient client, string path, string version)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.TryAddWithoutValidation("If-Match", ETag(version));
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> PostWithVersionAndKey(HttpClient client, string path, string version)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.TryAddWithoutValidation("If-Match", ETag(version));
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
        return await client.SendAsync(request);
    }

    private static string ETag(string version) => $"\"{version}\"";

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }
}
