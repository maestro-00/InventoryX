using InventoryX.Application.Behaviors;
using InventoryX.Domain.Models.Tenancy;
using MediatR;

namespace InventoryX.Application.Commands.Requests.Billing;

public sealed record PreviewPlanChangeCommand(Guid TargetPlanId, BillingCycle BillingCycle, string IdempotencyKey)
    : IRequest<PlanChangePreviewDto>, IBillingIdempotentRequest;

public sealed record PlanChangeTermsDto(
    Guid PlanId,
    string PlanName,
    string Tier,
    string BillingCycle,
    decimal PublishedAmount,
    string Currency,
    IReadOnlyDictionary<string, bool> Features);

public sealed record PlanChangePreviewDto(
    string SelectionStatus,
    string? ResolvedPurpose,
    PlanChangeTermsDto CurrentTerms,
    PlanChangeTermsDto TargetTerms,
    Guid? QuoteId = null,
    DateTime? ExpiresAt = null,
    decimal? BaseAmount = null,
    decimal? TaxAmount = null,
    decimal? ProrationCredit = null,
    decimal? TotalAmount = null,
    DateTime? EffectiveAt = null,
    DateTime? NextRenewalAt = null,
    decimal? NextRenewalTotal = null,
    IReadOnlyList<string>? ExceededLimits = null,
    bool? RequiresAcknowledgement = null,
    string? CommitAction = null,
    string? CommitOperation = null,
    string? ReasonCode = null,
    IReadOnlyList<string>? Alternatives = null,
    string? ContactAction = null);
