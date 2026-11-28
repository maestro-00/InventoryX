using MediatR;

namespace InventoryX.Application.Queries.Requests.Billing;

/// <summary>Safe, server-confirmed status for one tenant-owned payment intent.</summary>
public sealed record PaymentIntentStatusDto(Guid IntentId, string Status, int PollAfterSeconds, string? AuthorizationUrl = null, string? ApprovalMessage = null);

public sealed record GetPaymentIntentStatusQuery(Guid Id) : IRequest<PaymentIntentStatusDto>;
