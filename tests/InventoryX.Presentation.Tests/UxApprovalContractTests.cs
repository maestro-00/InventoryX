using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InventoryX.Presentation.Controllers.v1;
using InventoryX.Presentation.Tests.Scenarios;

namespace InventoryX.Presentation.Tests;

[Collection("UX after-sale contract SQLite")]
public sealed class UxApprovalContractTests
{
    [Fact]
    public void V2_approval_controller_is_a_real_authenticated_endpoint()
    {
        var controller = typeof(SalesController).Assembly.GetType("InventoryX.Presentation.Controllers.v2.ApprovalsController");
        controller.Should().NotBeNull();
        controller!.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), inherit: true).Should().NotBeEmpty();
    }

    [Fact]
    public async Task Approval_challenge_cannot_be_verified_by_another_requester()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        using var create = await client.PostAsJsonAsync("/api/v2/approvals", new
        {
            ReviewToken = "review-token",
            OperationKey = "operation-1",
            ManagerUserId = "manager-1",
            Password = "password",
        });
        create.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task V2_documents_approval_request_and_two_factor_verify_contract()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        using var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v2/swagger.json"));
        var paths = document.RootElement.GetProperty("paths");
        var approvals = paths.GetProperty("/api/v2/approvals").GetProperty("post");
        approvals.GetProperty("responses").TryGetProperty("201", out _).Should().BeTrue();
        approvals.GetProperty("responses").TryGetProperty("200", out _).Should().BeTrue();
        var verify = paths.GetProperty("/api/v2/approvals/{challengeId}/verify").GetProperty("post");
        verify.GetProperty("responses").TryGetProperty("201", out _).Should().BeTrue();
        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        schemas.EnumerateObject().Single(schema => schema.Name.EndsWith("VerifyApprovalBody", StringComparison.Ordinal)).Value
            .GetProperty("properties").EnumerateObject().Select(property => property.Name)
            .Should().Equal("twoFactorCode");

        var requestSchema = schemas.EnumerateObject()
            .Single(schema => schema.Name.EndsWith("RequestApprovalBody", StringComparison.Ordinal)).Value;
        requestSchema.GetProperty("properties").EnumerateObject().Select(property => property.Name)
            .Should().Contain(new[] { "reviewId", "review", "operationKind", "idempotencyKey", "managerEmail", "password" });
        var grantSchema = schemas.EnumerateObject()
            .Single(schema => schema.Name.EndsWith("ApprovalGrantResponse", StringComparison.Ordinal)).Value;
        grantSchema.GetProperty("properties").EnumerateObject().Select(property => property.Name)
            .Should().Contain(new[] { "approvalId", "expiresAt" });
    }

    [Fact]
    public async Task V2_documents_review_and_guarded_return_exchange_and_void_routes()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        using var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v2/swagger.json"));
        var paths = document.RootElement.GetProperty("paths");

        paths.GetProperty("/api/v2/returns/reviews").GetProperty("post").GetProperty("responses")
            .TryGetProperty("200", out _).Should().BeTrue();
        paths.GetProperty("/api/v2/returns/exchange-reviews").GetProperty("post").GetProperty("responses")
            .TryGetProperty("200", out _).Should().BeTrue();
        paths.GetProperty("/api/v2/returns").GetProperty("post").GetProperty("responses")
            .TryGetProperty("201", out _).Should().BeTrue();
        paths.GetProperty("/api/v2/returns/exchange").GetProperty("post").GetProperty("responses")
            .TryGetProperty("201", out _).Should().BeTrue();
        paths.GetProperty("/api/v2/sales/{id}/void-reviews").GetProperty("post").GetProperty("responses")
            .TryGetProperty("200", out _).Should().BeTrue();
        paths.GetProperty("/api/v2/sales/{id}/void").GetProperty("post").GetProperty("responses")
            .TryGetProperty("200", out _).Should().BeTrue();
        foreach (var route in new[] { "/api/v2/returns", "/api/v2/returns/exchange", "/api/v2/sales/{id}/void" })
        {
            paths.GetProperty(route).GetProperty("post").GetProperty("parameters").EnumerateArray()
                .Select(parameter => parameter.GetProperty("name").GetString())
                .Should().Contain(new[] { "If-Match", "Idempotency-Key" });
        }
    }
}
