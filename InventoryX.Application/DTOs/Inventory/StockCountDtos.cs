namespace InventoryX.Application.DTOs.Inventory;

public sealed record StockCountSummaryDto(
    Guid Id,
    Guid LocationId,
    string Scope,
    string Status,
    DateTime OpenedAt,
    int TotalLines,
    int CountedLines,
    string Version);

public sealed record UncountedCountLineExampleDto(Guid LineId, Guid ProductId, string ProductName, string? Sku);

public sealed record StockCountDetailDto(
    Guid Id,
    Guid LocationId,
    string Scope,
    string Status,
    DateTime OpenedAt,
    DateTime? SubmittedAt,
    DateTime? ApprovedAt,
    string? ReviewerReason,
    int TotalLines,
    int CountedLines,
    IReadOnlyList<UncountedCountLineExampleDto> UncountedExamples,
    string Version);

public sealed record StockCountLineDto(
    Guid Id,
    Guid ProductId,
    string ProductName,
    string? Sku,
    string? Barcode,
    Guid? VariantId,
    string? VariantSku,
    string? VariantBarcode,
    Guid? BatchId,
    string? BatchNumber,
    DateTime? ExpiresAt,
    decimal ExpectedQty,
    decimal? CountedQty,
    decimal VarianceQty,
    decimal VarianceValue);
