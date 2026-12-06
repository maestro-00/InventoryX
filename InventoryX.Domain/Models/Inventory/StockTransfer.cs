using System.ComponentModel.DataAnnotations.Schema;
using InventoryX.Domain.Models.Common;

namespace InventoryX.Domain.Models.Inventory;

public enum StockTransferStatus { Draft, Dispatched, Received, ReceivedWithDiscrepancy, Cancelled }
public enum StockTransferProtocolVersion { LegacyV1 = 1, IncrementalV2 = 2 }

public sealed class StockTransfer : BaseModel
{
    public StockTransfer() => RowVersion = NewConcurrencyVersion();

    public Guid FromLocationId { get; set; }
    public Guid ToLocationId { get; set; }
    public StockTransferStatus Status { get; set; } = StockTransferStatus.Draft;
    public StockTransferProtocolVersion ProtocolVersion { get; set; } = StockTransferProtocolVersion.LegacyV1;
    public string? DiscrepancyReason { get; set; }
    public bool LegacySummary { get; set; }
    public bool FinalShortage { get; set; }
    public DateTime? FinalizedAt { get; set; }
    public ICollection<StockTransferLine> Lines { get; set; } = [];
    public ICollection<StockTransferReceipt> Receipts { get; set; } = [];

    public void AdvanceVersion()
    {
        RowVersion = NewConcurrencyVersion();
        UpdatedAt = DateTime.UtcNow;
    }

    private static byte[] NewConcurrencyVersion() => Guid.NewGuid().ToByteArray();
}

public sealed class StockTransferLine : BaseModel
{
    public Guid StockTransferId { get; set; }
    public Guid ProductId { get; set; }
    public Guid? VariantId { get; set; }
    public Guid? BatchId { get; set; }
    [Column(TypeName = "decimal(18,3)")]
    public decimal QtyDispatched { get; set; }
    [Column(TypeName = "decimal(18,3)")]
    public decimal? QtyReceived { get; set; }
    [Column(TypeName = "decimal(18,3)")]
    public decimal CumulativeQtyReceived { get; set; }

    [NotMapped]
    public decimal OutstandingQuantity => Math.Max(0m, QtyDispatched - CumulativeQtyReceived);
}

/// <summary>An immutable receipt event for an incremental v2 transfer.</summary>
public sealed class StockTransferReceipt : BaseModel
{
    private StockTransferReceipt() { }

    public StockTransferReceipt(
        Guid stockTransferId,
        Guid operationId,
        string clientOperationId,
        string? receivedBy,
        string? discrepancyReason,
        bool isFinal,
        bool finalShortage,
        string expectedTransferVersion,
        string resultingTransferVersion,
        Guid? auditLogId,
        IEnumerable<StockTransferReceiptLine> lines)
    {
        StockTransferId = stockTransferId;
        OperationId = operationId;
        ClientOperationId = clientOperationId;
        ReceivedBy = receivedBy;
        DiscrepancyReason = discrepancyReason;
        IsFinal = isFinal;
        FinalShortage = finalShortage;
        ExpectedTransferVersion = expectedTransferVersion;
        ResultingTransferVersion = resultingTransferVersion;
        AuditLogId = auditLogId;
        Lines = lines.ToList();
    }

    public Guid StockTransferId { get; private set; }
    public Guid OperationId { get; private set; }
    public string ClientOperationId { get; private set; } = string.Empty;
    public DateTime ReceivedAt { get; private set; } = DateTime.UtcNow;
    public string? ReceivedBy { get; private set; }
    public string? DiscrepancyReason { get; private set; }
    public bool IsFinal { get; private set; }
    public bool FinalShortage { get; private set; }
    public string ExpectedTransferVersion { get; private set; } = string.Empty;
    public string ResultingTransferVersion { get; private set; } = string.Empty;
    public Guid? AuditLogId { get; private set; }
    public ICollection<StockTransferReceiptLine> Lines { get; private set; } = [];
}

/// <summary>Immutable per-transfer-line quantities recorded by one receipt event.</summary>
public sealed class StockTransferReceiptLine : BaseModel
{
    private StockTransferReceiptLine() { }

    public StockTransferReceiptLine(
        Guid transferLineId,
        Guid productId,
        Guid? variantId,
        Guid? batchId,
        decimal quantityReceived,
        decimal outstandingQuantityAfter,
        string? discrepancyReason)
    {
        StockTransferLineId = transferLineId;
        ProductId = productId;
        VariantId = variantId;
        BatchId = batchId;
        QuantityReceived = quantityReceived;
        OutstandingQuantityAfter = outstandingQuantityAfter;
        DiscrepancyReason = discrepancyReason;
    }

    public Guid StockTransferReceiptId { get; private set; }
    public Guid StockTransferLineId { get; private set; }
    public Guid ProductId { get; private set; }
    public Guid? VariantId { get; private set; }
    public Guid? BatchId { get; private set; }
    [Column(TypeName = "decimal(18,3)")]
    public decimal QuantityReceived { get; private set; }
    [Column(TypeName = "decimal(18,3)")]
    public decimal OutstandingQuantityAfter { get; private set; }
    public string? DiscrepancyReason { get; private set; }
}
