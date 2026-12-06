using InventoryX.Domain.Models.Inventory;
using InventoryX.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace InventoryX.Infrastructure.Tests;

public sealed class UxTransferReceiptTests
{
    [Fact]
    public void Legacy_transfer_status_numeric_values_remain_stable()
    {
        Assert.Equal(0, (int)StockTransferStatus.Draft);
        Assert.Equal(1, (int)StockTransferStatus.Dispatched);
        Assert.Equal(2, (int)StockTransferStatus.Received);
        Assert.Equal(3, (int)StockTransferStatus.ReceivedWithDiscrepancy);
        Assert.Equal(4, (int)StockTransferStatus.Cancelled);
    }

    [Fact]
    public void Transfer_receipts_have_immutable_storage_and_unique_operation_identity()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;
        using var context = new AppDbContext(options);

        var receipt = context.Model.GetEntityTypes()
            .SingleOrDefault(entity => entity.GetTableName() == "StockTransferReceipts");

        Assert.NotNull(receipt);
        Assert.Contains(receipt!.GetIndexes(), index =>
            index.IsUnique && index.Properties.Any(property => property.Name == "OperationId"));
        Assert.Contains(receipt.GetForeignKeys(), foreignKey =>
            foreignKey.PrincipalEntityType.GetTableName() == "StockTransfers");
    }

    [Fact]
    public void Transfer_aggregate_uses_a_concurrency_token_for_receipt_preconditions()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;
        using var context = new AppDbContext(options);
        var transfer = context.Model.FindEntityType(typeof(StockTransfer));

        Assert.NotNull(transfer);
        Assert.True(transfer!.FindProperty(nameof(StockTransfer.RowVersion))!.IsConcurrencyToken);
    }

    [Fact]
    public void Receipt_history_mapping_and_migration_preserve_legacy_receipts_without_replaying_stock()
    {
        using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=transfer_model_only;Username=unused;Password=unused").Options);

        Assert.False(context.Database.HasPendingModelChanges());
        var receipt = context.Model.FindEntityType(typeof(StockTransferReceipt))!;
        Assert.Contains(receipt.GetIndexes(), index => index.IsUnique &&
            index.Properties.Select(property => property.Name).SequenceEqual(new[] { "OperationId" }));
        Assert.Contains(receipt.GetIndexes(), index => index.IsUnique &&
            index.Properties.Select(property => property.Name).SequenceEqual(new[] { "TenantId", "StockTransferId", "ClientOperationId" }));
        Assert.Contains(receipt.GetForeignKeys(), foreignKey =>
            foreignKey.PrincipalEntityType.ClrType == typeof(StockTransfer));

        var script = context.GetService<IMigrator>().GenerateScript();
        Assert.Contains("SET \"CumulativeQtyReceived\" = COALESCE(\"QtyReceived\", 0)", script);
        Assert.Contains("\"LegacySummary\" = CASE WHEN \"Status\" IN (2, 3) THEN TRUE ELSE FALSE END", script);
        Assert.Contains("\"ProtocolVersion\" = 1", script);
        Assert.DoesNotContain("INSERT INTO \"StockMovements\"", script);
        Assert.DoesNotContain("INSERT INTO \"StockTransferReceipts\"", script);
    }
}
