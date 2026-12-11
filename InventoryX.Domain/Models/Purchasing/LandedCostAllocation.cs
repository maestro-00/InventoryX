using System.ComponentModel.DataAnnotations.Schema;
using InventoryX.Domain.Models.Common;

namespace InventoryX.Domain.Models.Purchasing;

/// <summary>Immutable posted landed-cost event for a goods receipt.</summary>
public sealed class LandedCostAllocation : BaseModel
{
    public Guid GoodsReceiptId { get; set; }
    public required string CostType { get; set; }
    [Column(TypeName = "decimal(18,4)")]
    public decimal TotalAmount { get; set; }
    public string? Notes { get; set; }
    public string? AllocatedBy { get; set; }
    public DateTime AllocatedAt { get; set; } = DateTime.UtcNow;
    public List<LandedCostAllocationLine> Lines { get; set; } = [];
}

public sealed class LandedCostAllocationLine : BaseModel
{
    public Guid LandedCostAllocationId { get; set; }
    public Guid GoodsReceiptLineId { get; set; }
    public Guid ProductId { get; set; }
    [Column(TypeName = "decimal(18,4)")]
    public decimal AllocatedAmount { get; set; }
    [Column(TypeName = "decimal(18,4)")]
    public decimal UnitCostBefore { get; set; }
    [Column(TypeName = "decimal(18,4)")]
    public decimal UnitCostAfter { get; set; }
}
