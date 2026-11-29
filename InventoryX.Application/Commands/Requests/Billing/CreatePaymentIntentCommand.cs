using InventoryX.Application.Behaviors;
using MediatR;

namespace InventoryX.Application.Commands.Requests.Billing;

public sealed record CreatePaymentIntentCommand(
    Guid QuoteId, string MethodKind, string? Provider = null, string? PhoneNumber = null,
    string? IdempotencyKey = null)
    : IRequest<CreatePaymentIntentDto>, IReadOnlyWriteExemptCommand;

public sealed record CreatePaymentIntentDto(
    Guid IntentId, string Status, string? AuthorizationUrl,
    string? ApprovalMessage, int PollAfterSeconds, decimal? Amount = null, string? Currency = null,
    DateTime? PeriodStart = null, DateTime? PeriodEnd = null, DateTime? BillingAnchor = null, DateTime? NextRenewalAt = null);

public sealed record StartRecoveryCommand(string MethodKind, string? Provider = null, string? PhoneNumber = null,
    string? IdempotencyKey = null, decimal? ExpectedTotalAmount = null, string? ExpectedCurrency = null)
    : IRequest<CreatePaymentIntentDto>, IReadOnlyWriteExemptCommand;
