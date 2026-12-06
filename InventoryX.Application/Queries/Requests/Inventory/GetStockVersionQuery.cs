using System.Security.Cryptography;
using System.Text;
using InventoryX.Application.Repository;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Queries.Requests.Inventory;

public sealed record GetStockVersionQuery(Guid LocationId, Guid ProductId) : IRequest<StockVersionDto>;
public sealed record StockVersionDto(string Version);

public sealed record StockVersionComponent(Guid ProductId, Guid? VariantId, Guid? BatchId, byte[]? RowVersion);

public static class StockVersionToken
{
    public static string Create(IEnumerable<StockVersionComponent> components)
    {
        var rows = components.OrderBy(row => row.ProductId).ThenBy(row => row.VariantId).ThenBy(row => row.BatchId).ToArray();
        if (rows.Length == 0)
            return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("empty-stock")));
        if (rows.Length == 1)
            return Convert.ToBase64String(rows[0].RowVersion ?? []);
        var canonical = string.Join("\n", rows.Select(row =>
            $"{row.ProductId:D}|{row.VariantId:D}|{row.BatchId:D}|{Convert.ToBase64String(row.RowVersion ?? [])}"));
        return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }
}

public sealed class GetStockVersionQueryHandler(IAppDbContext context)
    : IRequestHandler<GetStockVersionQuery, StockVersionDto>
{
    public async Task<StockVersionDto> Handle(GetStockVersionQuery request, CancellationToken cancellationToken)
    {
        var rows = await context.StockLevels.AsNoTracking()
            .Where(level => level.LocationId == request.LocationId && level.ProductId == request.ProductId)
            .Select(level => new StockVersionComponent(level.ProductId, level.VariantId, level.BatchId, level.RowVersion))
            .ToListAsync(cancellationToken);
        return new StockVersionDto(StockVersionToken.Create(rows));
    }
}
