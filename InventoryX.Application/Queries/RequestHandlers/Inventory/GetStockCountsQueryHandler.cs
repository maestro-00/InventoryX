using InventoryX.Application.DTOs.Common;
using InventoryX.Application.DTOs.Inventory;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Queries.Requests.Inventory;
using InventoryX.Application.Repository;
using InventoryX.Domain.Models.Inventory;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Queries.RequestHandlers.Inventory;

public sealed class GetStockCountsQueryHandler(IAppDbContext context)
    : IRequestHandler<GetStockCountsQuery, PagedResult<StockCountSummaryDto>>
{
    public async Task<PagedResult<StockCountSummaryDto>> Handle(
        GetStockCountsQuery request,
        CancellationToken cancellationToken)
    {
        var query = context.StockCounts.AsNoTracking();
        if (request.LocationId is Guid locationId)
            query = query.Where(count => count.LocationId == locationId);
        if (!string.IsNullOrWhiteSpace(request.Status))
        {
            if (!Enum.TryParse<StockCountStatus>(request.Status, true, out var status))
                throw new FluentValidation.ValidationException("Unknown stock-count status.");
            query = query.Where(count => count.Status == status);
        }

        var total = await query.LongCountAsync(cancellationToken);
        var rows = await query
            .OrderByDescending(count => count.OpenedAt)
            .ThenBy(count => count.Id)
            .Skip(request.Skip)
            .Take(request.PageSize)
            .Select(count => new
            {
                count.Id,
                count.LocationId,
                count.Scope,
                count.Status,
                count.OpenedAt,
                TotalLines = count.Lines.Count(),
                CountedLines = count.Lines.Count(line => line.CountedQty != null),
                count.RowVersion,
            })
            .ToListAsync(cancellationToken);

        var items = rows.Select(row => new StockCountSummaryDto(
            row.Id,
            row.LocationId,
            row.Scope.ToString(),
            row.Status.ToString(),
            row.OpenedAt,
            row.TotalLines,
            row.CountedLines,
            Convert.ToBase64String(row.RowVersion ?? [])))
            .ToArray();
        return PagedResult<StockCountSummaryDto>.Create(items, request.Page, request.PageSize, total);
    }
}

public sealed class GetStockCountDetailQueryHandler(IAppDbContext context)
    : IRequestHandler<GetStockCountDetailQuery, StockCountDetailDto>
{
    public async Task<StockCountDetailDto> Handle(
        GetStockCountDetailQuery request,
        CancellationToken cancellationToken)
    {
        var count = await context.StockCounts.AsNoTracking()
            .Where(row => row.Id == request.CountId)
            .Select(row => new
            {
                row.Id,
                row.LocationId,
                row.Scope,
                row.Status,
                row.OpenedAt,
                row.SubmittedAt,
                row.ApprovedAt,
                row.ReviewerReason,
                TotalLines = row.Lines.Count(),
                CountedLines = row.Lines.Count(line => line.CountedQty != null),
                row.RowVersion,
            })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException("Stock count not found.");

        var examples = await (
            from line in context.StockCountLines.AsNoTracking()
            join product in context.Products.AsNoTracking() on line.ProductId equals product.Id
            where line.StockCountId == count.Id && line.CountedQty == null && !product.IsDeleted
            orderby product.Name, line.Id
            select new UncountedCountLineExampleDto(line.Id, product.Id, product.Name, product.Sku))
            .Take(5)
            .ToListAsync(cancellationToken);

        return new StockCountDetailDto(
            count.Id,
            count.LocationId,
            count.Scope.ToString(),
            count.Status.ToString(),
            count.OpenedAt,
            count.SubmittedAt,
            count.ApprovedAt,
            count.ReviewerReason,
            count.TotalLines,
            count.CountedLines,
            examples,
            Convert.ToBase64String(count.RowVersion ?? []));
    }
}

public sealed class GetStockCountLinesQueryHandler(IAppDbContext context)
    : IRequestHandler<GetStockCountLinesQuery, PagedResult<StockCountLineDto>>
{
    public async Task<PagedResult<StockCountLineDto>> Handle(
        GetStockCountLinesQuery request,
        CancellationToken cancellationToken)
    {
        if (!await context.StockCounts.AnyAsync(count => count.Id == request.CountId, cancellationToken))
            throw new NotFoundException("Stock count not found.");

        var query =
            from line in context.StockCountLines.AsNoTracking()
            join product in context.Products.AsNoTracking() on line.ProductId equals product.Id
            where line.StockCountId == request.CountId && !product.IsDeleted
            select new { Line = line, Product = product };

        if (!string.IsNullOrWhiteSpace(request.Barcode))
        {
            var barcode = request.Barcode.Trim();
            query = query.Where(row => row.Product.Barcode == barcode ||
                context.ProductVariants.Any(variant => variant.Id == row.Line.VariantId && variant.Barcode == barcode));
        }
        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var term = $"%{request.Search.Trim()}%";
            query = query.Where(row =>
                EF.Functions.Like(row.Product.Name, term) ||
                (row.Product.Sku != null && EF.Functions.Like(row.Product.Sku, term)) ||
                (row.Product.Barcode != null && EF.Functions.Like(row.Product.Barcode, term)) ||
                context.ProductVariants.Any(variant => variant.Id == row.Line.VariantId &&
                    ((variant.Sku != null && EF.Functions.Like(variant.Sku, term)) ||
                     (variant.Barcode != null && EF.Functions.Like(variant.Barcode, term)))) ||
                context.Batches.Any(batch => batch.Id == row.Line.BatchId && EF.Functions.Like(batch.BatchNumber, term)));
        }

        var total = await query.LongCountAsync(cancellationToken);
        var rows = await query
            .OrderBy(row => row.Product.Name)
            .ThenBy(row => row.Line.Id)
            .Skip(request.Skip)
            .Take(request.PageSize)
            .Select(row => new
            {
                row.Line.Id,
                row.Line.ProductId,
                ProductName = row.Product.Name,
                row.Product.Sku,
                row.Product.Barcode,
                row.Line.VariantId,
                VariantSku = context.ProductVariants.Where(variant => variant.Id == row.Line.VariantId)
                    .Select(variant => variant.Sku).FirstOrDefault(),
                VariantBarcode = context.ProductVariants.Where(variant => variant.Id == row.Line.VariantId)
                    .Select(variant => variant.Barcode).FirstOrDefault(),
                row.Line.BatchId,
                BatchNumber = context.Batches.Where(batch => batch.Id == row.Line.BatchId)
                    .Select(batch => batch.BatchNumber).FirstOrDefault(),
                ExpiresAt = context.Batches.Where(batch => batch.Id == row.Line.BatchId)
                    .Select(batch => batch.ExpiresAt).FirstOrDefault(),
                row.Line.ExpectedQty,
                row.Line.CountedQty,
                row.Line.VarianceQty,
                row.Line.VarianceValue,
            })
            .ToListAsync(cancellationToken);

        var items = rows.Select(row => new StockCountLineDto(
            row.Id,
            row.ProductId,
            row.ProductName,
            row.Sku,
            row.Barcode,
            row.VariantId,
            row.VariantSku,
            row.VariantBarcode,
            row.BatchId,
            row.BatchNumber,
            row.ExpiresAt,
            row.ExpectedQty,
            row.CountedQty,
            row.VarianceQty,
            row.VarianceValue)).ToArray();
        return PagedResult<StockCountLineDto>.Create(items, request.Page, request.PageSize, total);
    }
}
