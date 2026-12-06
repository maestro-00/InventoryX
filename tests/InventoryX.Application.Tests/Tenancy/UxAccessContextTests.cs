using System.Text.Json;
using FluentAssertions;
using InventoryX.Application.DTOs.Tenancy;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Queries.RequestHandlers.Tenancy;
using InventoryX.Application.Queries.Requests.Tenancy;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Inventory;
using InventoryX.Domain.Models.Tenancy;
using Microsoft.AspNetCore.Http;

namespace InventoryX.Application.Tests.Tenancy;

public sealed class UxAccessContextTests : IDisposable
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _allowedLocationId = Guid.NewGuid();
    private readonly TestDb _db;

    public UxAccessContextTests()
    {
        _db = new TestDb(_tenantId, "cashier-user");
        _db.TenantContext.Role = "Cashier";
        _db.TenantContext.LocationScope = _allowedLocationId.ToString("D");
    }

    [Fact]
    public async Task Cashier_access_context_contains_only_identity_permissions_locations_and_safe_entitlements()
    {
        await using var context = _db.CreateContext();
        context.Tenants.Add(new Tenant { Id = _tenantId, Name = "Shop" });
        context.AppRoles.Add(new Role
        {
            Name = "Cashier",
            IsSystem = true,
            Permissions = Permission.Sell,
        });
        var plan = new PlanDefinition
        {
            Id = Guid.NewGuid(),
            Name = "Standard",
            Tier = PlanTier.Standard,
            PurchaseOrders = true,
            BatchExpiry = true,
            IsActive = true,
        };
        context.PlanDefinitions.Add(plan);
        context.Subscriptions.Add(new Subscription
        {
            TenantId = _tenantId,
            PlanDefinitionId = plan.Id,
            Plan = plan,
            Status = SubscriptionStatus.Active,
            CurrentPeriodStart = DateTime.UtcNow,
            CurrentPeriodEnd = DateTime.UtcNow.AddMonths(1),
        });
        context.Locations.AddRange(
            new Location { Id = _allowedLocationId, TenantId = _tenantId, Name = "Main" },
            new Location { Id = Guid.NewGuid(), TenantId = _tenantId, Name = "Restricted" });
        await context.SaveChangesAsync();

        var handler = new GetAccessContextQueryHandler(context, _db.TenantContext);
        AccessContextDto result = await handler.Handle(new GetAccessContextQuery(), CancellationToken.None);

        result.UserId.Should().Be("cashier-user");
        result.TenantId.Should().Be(_tenantId);
        result.Role.Should().Be("Cashier");
        result.Permissions.Should().Contain("Sell").And.NotContain("ManageUsers");
        result.AllowedLocationIds.Should().Equal(_allowedLocationId);
        result.PermissionRevision.Should().NotBeNullOrWhiteSpace();
        result.EntitlementRevision.Should().NotBeNullOrWhiteSpace();
        result.AccessMode.Should().Be("normal");
        result.EffectiveFeatures.Should().ContainKey("purchaseOrders");

        var json = JsonSerializer.Serialize(result);
        json.Should().NotContain("paymentMethod").And.NotContain("invoice").And.NotContain("amount");
    }

    [Fact]
    public async Task Missing_current_identity_is_not_a_permissive_access_context()
    {
        await using var context = _db.CreateContext(new TestTenantContext());
        var handler = new GetAccessContextQueryHandler(context, new TestTenantContext());

        var act = () => handler.Handle(new GetAccessContextQuery(), CancellationToken.None);

        var exception = await act.Should().ThrowAsync<CustomException>();
        exception.Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    public void Dispose() => _db.Dispose();
}
