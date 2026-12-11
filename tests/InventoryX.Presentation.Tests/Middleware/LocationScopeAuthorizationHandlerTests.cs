using FluentAssertions;
using InventoryX.Application.Commands.Requests.Inventory;
using InventoryX.Application.Queries.Requests.Inventory;
using InventoryX.Application.Repository;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Inventory;
using InventoryX.Presentation.Middleware;
using Moq;

namespace InventoryX.Presentation.Tests.Middleware;

public sealed class LocationScopeAuthorizationHandlerTests
{
    [Fact]
    public async Task Scoped_manager_is_denied_outside_scope_and_allowed_inside_scope()
    {
        var allowed = Guid.NewGuid();
        var denied = Guid.NewGuid();
        var tenant = new TestTenantContext { Role = "Manager", LocationScope = allowed.ToString() };
        var behavior = new LocationScopeAuthorizationHandler<RecordStockAdjustmentCommand, RecordStockAdjustmentResult>(
            tenant, Mock.Of<IAppDbContext>());

        var outside = () => behavior.Handle(
            new RecordStockAdjustmentCommand { LocationId = denied },
            _ => Task.FromResult(new RecordStockAdjustmentResult("Applied", [])), CancellationToken.None);
        await outside.Should().ThrowAsync<InventoryX.Application.Exceptions.CustomException>()
            .Where(exception => exception.StatusCode == 403);

        var result = await behavior.Handle(
            new RecordStockAdjustmentCommand { LocationId = allowed },
            _ => Task.FromResult(new RecordStockAdjustmentResult("Applied", [])), CancellationToken.None);
        result.Status.Should().Be("Applied");
    }

    [Fact]
    public async Task Scoped_manager_cannot_record_consumption_outside_their_location()
    {
        var allowed = Guid.NewGuid();
        var denied = Guid.NewGuid();
        var tenant = new TestTenantContext { Role = "Manager", LocationScope = allowed.ToString() };
        var behavior = new LocationScopeAuthorizationHandler<RecordConsumptionCommand, RecordStockAdjustmentResult>(
            tenant, Mock.Of<IAppDbContext>());

        var act = () => behavior.Handle(
            new RecordConsumptionCommand { LocationId = denied },
            _ => Task.FromResult(new RecordStockAdjustmentResult("Applied", [])), CancellationToken.None);

        await act.Should().ThrowAsync<InventoryX.Application.Exceptions.CustomException>()
            .Where(exception => exception.StatusCode == 403);
    }

    [Fact]
    public async Task Scoped_manager_cannot_read_a_count_from_another_location()
    {
        using var db = new TestDb(Guid.NewGuid(), "count-reader");
        await using var context = db.CreateContext();
        var allowedLocation = new Location { Name = "Allowed" };
        var otherLocation = new Location { Name = "Other" };
        context.AddRange(allowedLocation, otherLocation);
        await context.SaveChangesAsync();
        var count = new StockCount { LocationId = otherLocation.Id, Scope = StockCountScope.Full };
        context.StockCounts.Add(count);
        await context.SaveChangesAsync();

        var tenant = new TestTenantContext { Role = "Manager", LocationScope = allowedLocation.Id.ToString() };
        var behavior = new LocationScopeAuthorizationHandler<GetStockCountDetailQuery, object>(tenant, context);
        var act = () => behavior.Handle(new GetStockCountDetailQuery(count.Id),
            _ => Task.FromResult<object>(new object()), CancellationToken.None);

        await act.Should().ThrowAsync<InventoryX.Application.Exceptions.CustomException>()
            .Where(exception => exception.StatusCode == 403);
    }
}
