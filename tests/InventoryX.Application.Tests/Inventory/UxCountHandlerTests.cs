using FluentAssertions;
using FluentValidation;
using InventoryX.Application.Commands.RequestHandlers.Inventory;
using InventoryX.Application.Commands.Requests.Inventory;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Queries.RequestHandlers.Inventory;
using InventoryX.Application.Queries.Requests.Inventory;
using InventoryX.Common.Tests;
using InventoryX.Domain.Models.Catalog;
using InventoryX.Domain.Models.Inventory;
using InventoryX.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Tests.Inventory;

public sealed class UxCountHandlerTests : IDisposable
{
    private readonly TestDb _db = new(Guid.NewGuid(), "ux-count-operator");

    [Fact]
    public async Task Line_update_rejects_more_than_two_hundred_dirty_lines()
    {
        await using var context = _db.CreateContext();
        var location = new Location { Name = "Main" };
        var products = Enumerable.Range(0, 201)
            .Select(index => new Product { Name = $"Count item {index}", SellingPrice = 1m })
            .ToArray();
        context.Add(location);
        context.AddRange(products);
        await context.SaveChangesAsync();
        context.StockLevels.AddRange(products.Select(product => new StockLevel
        {
            ProductId = product.Id,
            LocationId = location.Id,
            QtyOnHand = 1m,
        }));
        await context.SaveChangesAsync();

        var count = await new OpenStockCountCommandHandler(context, _db.TenantContext).Handle(
            new OpenStockCountCommand { LocationId = location.Id, Scope = "Full" }, CancellationToken.None);
        var command = new UpdateStockCountLinesCommand
        {
            CountId = count.Id,
            Lines = count.Lines.Select(line => new StockCountLineInput(line.Id, 0m)).ToList(),
        };

        var act = () => new UpdateStockCountLinesCommandHandler(context).Handle(command, CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task Zero_is_a_counted_value_and_is_distinct_from_uncounted()
    {
        await using var context = _db.CreateContext();
        var location = new Location { Name = "Main" };
        var product = new Product { Name = "Sugar", SellingPrice = 1m };
        context.AddRange(location, product);
        await context.SaveChangesAsync();
        context.StockLevels.Add(new StockLevel { ProductId = product.Id, LocationId = location.Id, QtyOnHand = 2m });
        await context.SaveChangesAsync();
        var count = await new OpenStockCountCommandHandler(context, _db.TenantContext).Handle(
            new OpenStockCountCommand { LocationId = location.Id, Scope = "Full" }, CancellationToken.None);
        await new UpdateStockCountLinesCommandHandler(context).Handle(new UpdateStockCountLinesCommand
        {
            CountId = count.Id,
            Lines = [new StockCountLineInput(count.Lines.Single().Id, 0m)],
        }, CancellationToken.None);

        var submitted = await new SubmitStockCountCommandHandler(context).Handle(new SubmitStockCountCommand
        {
            CountId = count.Id,
        }, CancellationToken.None);

        submitted.Status.Should().Be("AwaitingApproval");
        submitted.Lines.Single().CountedQty.Should().Be(0m);
        submitted.Lines.Single().VarianceQty.Should().Be(-2m);
    }

    [Fact]
    public async Task Whole_scope_submission_rejects_any_line_without_a_counted_value()
    {
        await using var context = _db.CreateContext();
        var location = new Location { Name = "Main" };
        var product = new Product { Name = "Sugar", SellingPrice = 1m };
        context.AddRange(location, product);
        await context.SaveChangesAsync();
        context.StockLevels.Add(new StockLevel { ProductId = product.Id, LocationId = location.Id, QtyOnHand = 2m });
        await context.SaveChangesAsync();
        var count = await new OpenStockCountCommandHandler(context, _db.TenantContext).Handle(
            new OpenStockCountCommand { LocationId = location.Id, Scope = "Full" }, CancellationToken.None);

        var act = () => new SubmitStockCountCommandHandler(context).Handle(
            new SubmitStockCountCommand { CountId = count.Id }, CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>();
        (await context.StockCounts.SingleAsync(row => row.Id == count.Id)).Status.Should().Be(StockCountStatus.Open);
    }

    [Fact]
    public async Task Root_row_version_advances_when_a_count_line_changes()
    {
        await using var context = _db.CreateContext();
        var location = new Location { Name = "Main" };
        var product = new Product { Name = "Sugar", SellingPrice = 1m };
        context.AddRange(location, product);
        await context.SaveChangesAsync();
        context.StockLevels.Add(new StockLevel { ProductId = product.Id, LocationId = location.Id, QtyOnHand = 2m });
        await context.SaveChangesAsync();
        var count = await new OpenStockCountCommandHandler(context, _db.TenantContext).Handle(
            new OpenStockCountCommand { LocationId = location.Id, Scope = "Full" }, CancellationToken.None);
        var openedVersion = (await context.StockCounts.SingleAsync(row => row.Id == count.Id)).RowVersion?.ToArray();

        await new UpdateStockCountLinesCommandHandler(context).Handle(new UpdateStockCountLinesCommand
        {
            CountId = count.Id,
            Lines = [new StockCountLineInput(count.Lines.Single().Id, 1m)],
        }, CancellationToken.None);
        var updatedVersion = (await context.StockCounts.SingleAsync(row => row.Id == count.Id)).RowVersion;

        updatedVersion.Should().NotBeNull();
        updatedVersion.Should().NotEqual(openedVersion);
    }

    [Fact]
    public async Task Line_update_rejects_a_stale_root_version()
    {
        await using var context = _db.CreateContext();
        var location = new Location { Name = "Main" };
        var product = new Product { Name = "Sugar", SellingPrice = 1m };
        context.AddRange(location, product);
        await context.SaveChangesAsync();
        context.StockLevels.Add(new StockLevel { ProductId = product.Id, LocationId = location.Id, QtyOnHand = 2m });
        await context.SaveChangesAsync();
        var count = await new OpenStockCountCommandHandler(context, _db.TenantContext).Handle(
            new OpenStockCountCommand { LocationId = location.Id, Scope = "Full" }, CancellationToken.None);
        var version = Convert.ToBase64String((await context.StockCounts.SingleAsync(row => row.Id == count.Id)).RowVersion!);
        var handler = new UpdateStockCountLinesCommandHandler(context);
        await handler.Handle(new UpdateStockCountLinesCommand
        {
            CountId = count.Id,
            ExpectedVersion = version,
            Lines = [new StockCountLineInput(count.Lines.Single().Id, 1m)],
        }, CancellationToken.None);

        var retry = () => handler.Handle(new UpdateStockCountLinesCommand
        {
            CountId = count.Id,
            ExpectedVersion = version,
            Lines = [new StockCountLineInput(count.Lines.Single().Id, 0m)],
        }, CancellationToken.None);

        await retry.Should().ThrowAsync<StaleRecordVersionException>();
    }

    [Fact]
    public async Task Rejecting_a_count_persists_the_reviewer_reason()
    {
        await using var context = _db.CreateContext();
        var location = new Location { Name = "Main" };
        var product = new Product { Name = "Sugar", SellingPrice = 1m };
        context.AddRange(location, product);
        await context.SaveChangesAsync();
        context.StockLevels.Add(new StockLevel { ProductId = product.Id, LocationId = location.Id, QtyOnHand = 2m });
        await context.SaveChangesAsync();
        var count = await new OpenStockCountCommandHandler(context, _db.TenantContext).Handle(
            new OpenStockCountCommand { LocationId = location.Id, Scope = "Full" }, CancellationToken.None);
        await new UpdateStockCountLinesCommandHandler(context).Handle(new UpdateStockCountLinesCommand
        {
            CountId = count.Id,
            Lines = [new StockCountLineInput(count.Lines.Single().Id, 1m)],
        }, CancellationToken.None);
        await new SubmitStockCountCommandHandler(context).Handle(
            new SubmitStockCountCommand { CountId = count.Id }, CancellationToken.None);

        await new RejectStockCountCommandHandler(context, _db.TenantContext).Handle(new RejectStockCountCommand
        {
            CountId = count.Id,
            Reason = "Recount the damaged shelf",
        }, CancellationToken.None);

        (await context.StockCounts.SingleAsync(row => row.Id == count.Id)).ReviewerReason
            .Should().Be("Recount the damaged shelf");
    }

    [Fact]
    public async Task Approving_a_count_persists_the_reviewer_reason_and_posts_variance_once()
    {
        await using var context = _db.CreateContext();
        var location = new Location { Name = "Main" };
        var product = new Product { Name = "Sugar", SellingPrice = 1m };
        context.AddRange(location, product);
        await context.SaveChangesAsync();
        var ledger = new StockLedger(context);
        await ledger.AppendAsync([new StockMovementRequest(MovementType.Adjustment, product.Id, location.Id, 3m)]);
        await context.SaveChangesAsync();
        var count = await new OpenStockCountCommandHandler(context, _db.TenantContext).Handle(
            new OpenStockCountCommand { LocationId = location.Id, Scope = "Full" }, CancellationToken.None);
        await new UpdateStockCountLinesCommandHandler(context).Handle(new UpdateStockCountLinesCommand
        {
            CountId = count.Id,
            Lines = [new StockCountLineInput(count.Lines.Single().Id, 2m)],
        }, CancellationToken.None);
        await new SubmitStockCountCommandHandler(context).Handle(
            new SubmitStockCountCommand { CountId = count.Id }, CancellationToken.None);

        await new ApproveStockCountCommandHandler(context, ledger, _db.TenantContext).Handle(
            new ApproveStockCountCommand { CountId = count.Id, Reason = "Verified shelf count" }, CancellationToken.None);

        (await context.StockCounts.SingleAsync(row => row.Id == count.Id)).ReviewerReason
            .Should().Be("Verified shelf count");
        (await context.StockLevels.SingleAsync()).QtyOnHand.Should().Be(2m);
        (await context.StockMovements.CountAsync(row => row.Type == MovementType.CountCorrection)).Should().Be(1);
    }

    [Fact]
    public async Task Count_list_and_lines_are_paged_and_search_scans_the_whole_scope()
    {
        await using var context = _db.CreateContext();
        var location = new Location { Name = "Main" };
        var products = Enumerable.Range(0, 7).Select(index => new Product
        {
            Name = $"Count item {index}",
            Sku = $"COUNT-{index}",
            Barcode = $"600000000000{index}",
            SellingPrice = 1m,
        }).ToArray();
        context.Add(location);
        context.AddRange(products);
        await context.SaveChangesAsync();
        context.StockLevels.AddRange(products.Select(product => new StockLevel
        {
            ProductId = product.Id,
            LocationId = location.Id,
            QtyOnHand = 1m,
        }));
        await context.SaveChangesAsync();
        var opened = await new OpenStockCountCommandHandler(context, _db.TenantContext).Handle(
            new OpenStockCountCommand { LocationId = location.Id, Scope = "Full" }, CancellationToken.None);
        await new OpenStockCountCommandHandler(context, _db.TenantContext).Handle(
            new OpenStockCountCommand { LocationId = location.Id, Scope = "Spot", ProductIds = [products[0].Id] },
            CancellationToken.None);

        var page = await new GetStockCountsQueryHandler(context).Handle(new GetStockCountsQuery
        {
            Page = 1,
            PageSize = 1,
        }, CancellationToken.None);
        var details = await new GetStockCountDetailQueryHandler(context).Handle(
            new GetStockCountDetailQuery(opened.Id), CancellationToken.None);
        var linePage = await new GetStockCountLinesQueryHandler(context).Handle(new GetStockCountLinesQuery
        {
            CountId = opened.Id,
            Page = 1,
            PageSize = 1,
            Search = "Count item 6",
            Barcode = "6000000000006",
        }, CancellationToken.None);
        var secondLinePage = await new GetStockCountLinesQueryHandler(context).Handle(
            new GetStockCountLinesQuery { CountId = opened.Id, Page = 2, PageSize = 1 }, CancellationToken.None);

        page.TotalCount.Should().Be(2);
        page.Items.Should().HaveCount(1);
        details.TotalLines.Should().Be(7);
        details.CountedLines.Should().Be(0);
        details.UncountedExamples.Should().HaveCount(5);
        linePage.TotalCount.Should().Be(1);
        var targetLineId = opened.Lines.Single(line => line.ProductId == products[6].Id).Id;
        linePage.Items.Should().ContainSingle(item => item.ProductId == products[6].Id && item.Id == targetLineId);
        secondLinePage.TotalCount.Should().Be(7);
        secondLinePage.Items.Should().ContainSingle(item => item.ProductId == products[1].Id);
    }

    [Fact]
    public async Task One_hundred_thousand_line_scope_returns_bounded_detail_and_pages()
    {
        await using var context = _db.CreateContext();
        var location = new Location { Name = "Main" };
        var product = new Product { Name = "Bulk-count item", SellingPrice = 1m };
        context.AddRange(location, product);
        await context.SaveChangesAsync();
        var count = new StockCount
        {
            LocationId = location.Id,
            Scope = StockCountScope.Full,
            OpenedAt = DateTime.UtcNow,
            RowVersion = Guid.NewGuid().ToByteArray(),
        };
        context.StockCounts.Add(count);
        await context.SaveChangesAsync();

        const int lineCount = 100_000;
        const int insertBatchSize = 1_000;
        const string insertLines = """
            WITH RECURSIVE sequence(value) AS (
                SELECT 1 UNION ALL SELECT value + 1 FROM sequence WHERE value < 1000
            )
            INSERT INTO "StockCountLines"
                ("Id", "StockCountId", "ProductId", "ExpectedQty", "CountedQty", "VarianceQty",
                 "UnitCost", "VarianceValue", "CreatedAt", "CreatedBy", "UpdatedAt", "UpdatedBy", "RowVersion", "TenantId")
            SELECT lower(substr(hex(randomblob(16)), 1, 8) || '-' || substr(hex(randomblob(16)), 9, 4) || '-' ||
                         substr(hex(randomblob(16)), 13, 4) || '-' || substr(hex(randomblob(16)), 17, 4) || '-' ||
                         substr(hex(randomblob(16)), 21, 12)),
                   @countId, @productId, 1, NULL, 0, 0, 0, @createdAt, NULL, NULL, NULL, NULL, @tenantId
            FROM sequence;
            """;
        for (var start = 0; start < lineCount; start += insertBatchSize)
        {
            await context.Database.ExecuteSqlRawAsync(insertLines,
                new Microsoft.Data.Sqlite.SqliteParameter("@countId", count.Id),
                new Microsoft.Data.Sqlite.SqliteParameter("@productId", product.Id),
                new Microsoft.Data.Sqlite.SqliteParameter("@createdAt", DateTime.UtcNow.ToString("O")),
                new Microsoft.Data.Sqlite.SqliteParameter("@tenantId", _db.TenantContext.TenantId!.Value));
        }

        var detail = await new GetStockCountDetailQueryHandler(context).Handle(
            new GetStockCountDetailQuery(count.Id), CancellationToken.None);
        var page = await new GetStockCountLinesQueryHandler(context).Handle(new GetStockCountLinesQuery
        {
            CountId = count.Id,
            Page = 500,
            PageSize = 500,
        }, CancellationToken.None);

        detail.TotalLines.Should().Be(lineCount);
        detail.CountedLines.Should().Be(0);
        detail.UncountedExamples.Should().HaveCount(5);
        page.TotalCount.Should().Be(lineCount);
        page.Page.Should().Be(500);
        page.PageSize.Should().Be(200);
        page.Items.Should().HaveCount(200);
    }

    [Fact]
    public async Task Empty_or_duplicate_line_updates_are_rejected_without_mutation()
    {
        await using var context = _db.CreateContext();
        var location = new Location { Name = "Main" };
        var product = new Product { Name = "Sugar", SellingPrice = 1m };
        context.AddRange(location, product);
        await context.SaveChangesAsync();
        context.StockLevels.Add(new StockLevel { ProductId = product.Id, LocationId = location.Id, QtyOnHand = 2m });
        await context.SaveChangesAsync();
        var count = await new OpenStockCountCommandHandler(context, _db.TenantContext).Handle(
            new OpenStockCountCommand { LocationId = location.Id, Scope = "Full" }, CancellationToken.None);
        var lineId = count.Lines.Single().Id;
        var handler = new UpdateStockCountLinesCommandHandler(context);

        var empty = () => handler.Handle(new UpdateStockCountLinesCommand { CountId = count.Id }, CancellationToken.None);
        var duplicate = () => handler.Handle(new UpdateStockCountLinesCommand
        {
            CountId = count.Id,
            Lines = [new StockCountLineInput(lineId, 1m), new StockCountLineInput(lineId, 0m)],
        }, CancellationToken.None);

        await empty.Should().ThrowAsync<ValidationException>();
        await duplicate.Should().ThrowAsync<ValidationException>();
        (await context.StockCountLines.SingleAsync(line => line.Id == lineId)).CountedQty.Should().BeNull();
    }

    [Fact]
    public async Task Stale_versions_block_submit_approval_and_rejection_without_effects()
    {
        await using var context = _db.CreateContext();
        var location = new Location { Name = "Main" };
        var product = new Product { Name = "Sugar", SellingPrice = 1m };
        context.AddRange(location, product);
        await context.SaveChangesAsync();
        var ledger = new StockLedger(context);
        await ledger.AppendAsync([new StockMovementRequest(MovementType.Adjustment, product.Id, location.Id, 3m)]);
        await context.SaveChangesAsync();
        var count = await new OpenStockCountCommandHandler(context, _db.TenantContext).Handle(
            new OpenStockCountCommand { LocationId = location.Id, Scope = "Full" }, CancellationToken.None);
        var originalVersion = Convert.ToBase64String(
            (await context.StockCounts.SingleAsync(row => row.Id == count.Id)).RowVersion!);
        await new UpdateStockCountLinesCommandHandler(context).Handle(new UpdateStockCountLinesCommand
        {
            CountId = count.Id,
            ExpectedVersion = originalVersion,
            Lines = [new StockCountLineInput(count.Lines.Single().Id, 2m)],
        }, CancellationToken.None);
        var submit = () => new SubmitStockCountCommandHandler(context).Handle(new SubmitStockCountCommand
        {
            CountId = count.Id,
            ExpectedVersion = originalVersion,
        }, CancellationToken.None);

        await submit.Should().ThrowAsync<StaleRecordVersionException>();
        var currentVersion = Convert.ToBase64String(
            (await context.StockCounts.SingleAsync(row => row.Id == count.Id)).RowVersion!);
        await new SubmitStockCountCommandHandler(context).Handle(new SubmitStockCountCommand
        {
            CountId = count.Id,
            ExpectedVersion = currentVersion,
        }, CancellationToken.None);
        var staleDecisionVersion = Convert.ToBase64String(Guid.NewGuid().ToByteArray());
        var approve = () => new ApproveStockCountCommandHandler(context, ledger, _db.TenantContext).Handle(
            new ApproveStockCountCommand { CountId = count.Id, ExpectedVersion = staleDecisionVersion }, CancellationToken.None);
        var reject = () => new RejectStockCountCommandHandler(context, _db.TenantContext).Handle(
            new RejectStockCountCommand { CountId = count.Id, ExpectedVersion = staleDecisionVersion }, CancellationToken.None);

        await approve.Should().ThrowAsync<StaleRecordVersionException>();
        await reject.Should().ThrowAsync<StaleRecordVersionException>();
        (await context.StockCounts.SingleAsync(row => row.Id == count.Id)).Status.Should().Be(StockCountStatus.AwaitingApproval);
        (await context.StockMovements.CountAsync(row => row.Type == MovementType.CountCorrection)).Should().Be(0);
    }

    [Fact]
    public async Task Count_discovery_and_detail_are_tenant_scoped()
    {
        var currentTenant = new TestTenantContext { TenantId = Guid.NewGuid(), UserId = "current-user" };
        var otherTenant = new TestTenantContext { TenantId = Guid.NewGuid(), UserId = "other-user" };
        Guid currentCountId;
        Guid otherCountId;
        await using (var currentContext = _db.CreateContext(currentTenant))
        {
            var count = new StockCount
            {
                LocationId = Guid.NewGuid(),
                Scope = StockCountScope.Full,
                OpenedAt = DateTime.UtcNow,
                RowVersion = Guid.NewGuid().ToByteArray(),
            };
            currentContext.StockCounts.Add(count);
            await currentContext.SaveChangesAsync();
            currentCountId = count.Id;
        }
        await using (var otherContext = _db.CreateContext(otherTenant))
        {
            var count = new StockCount
            {
                LocationId = Guid.NewGuid(),
                Scope = StockCountScope.Full,
                OpenedAt = DateTime.UtcNow,
                RowVersion = Guid.NewGuid().ToByteArray(),
            };
            otherContext.StockCounts.Add(count);
            await otherContext.SaveChangesAsync();
            otherCountId = count.Id;
        }
        await using var reader = _db.CreateContext(currentTenant);

        var page = await new GetStockCountsQueryHandler(reader).Handle(new GetStockCountsQuery(), CancellationToken.None);
        var foreignDetail = () => new GetStockCountDetailQueryHandler(reader).Handle(
            new GetStockCountDetailQuery(otherCountId), CancellationToken.None);

        page.TotalCount.Should().Be(1);
        page.Items.Should().ContainSingle(item => item.Id == currentCountId);
        await foreignDetail.Should().ThrowAsync<NotFoundException>();
    }

    public void Dispose() => _db.Dispose();
}
