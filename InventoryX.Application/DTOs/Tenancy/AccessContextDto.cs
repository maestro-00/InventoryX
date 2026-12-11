namespace InventoryX.Application.DTOs.Tenancy;

/// <summary>Safe navigation and access bootstrap; deliberately excludes financial details.</summary>
public sealed record AccessContextDto(
    string UserId,
    Guid TenantId,
    string Role,
    IReadOnlyList<string> Permissions,
    IReadOnlyList<Guid> AllowedLocationIds,
    string PermissionRevision,
    string EntitlementRevision,
    IReadOnlyDictionary<string, bool> EffectiveFeatures,
    IReadOnlyDictionary<string, string> RequiredPlanLabels,
    string AccessMode,
    DateTime? OperationalDeadlineUtc);
