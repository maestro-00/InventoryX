using System.Security.Cryptography;
using System.Text.Json;
using InventoryX.Application.Commands.Requests.Selling;
using InventoryX.Application.DTOs.Selling;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Repository;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models;
using InventoryX.Domain.Models.Common;
using InventoryX.Domain.Models.Inventory;
using InventoryX.Domain.Models.Selling;
using InventoryX.Domain.Models.Tenancy;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Commands.RequestHandlers.Selling;

/// <summary>Commits one reviewed return and its one-use approval in a single database transaction.</summary>
public sealed class ReviewedReturnCommandHandler(
    IAppDbContext context,
    IStockLedger stockLedger,
    IAfterSaleReviewService reviewService,
    IPosAccess posAccess,
    ITenantContext tenantContext,
    ISender? sender = null) : IRequestHandler<CommitReviewedReturnCommand, ReturnTransactionDto>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<ReturnTransactionDto> Handle(CommitReviewedReturnCommand request, CancellationToken cancellationToken)
    {
        var tenantId = tenantContext.TenantId ?? throw new ConflictException("A tenant is required for a reviewed return.");
        var actorId = tenantContext.UserId;
        if (string.IsNullOrWhiteSpace(actorId)) throw new ConflictException("An authenticated actor is required.");
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Length > 200)
            throw new FluentValidation.ValidationException("A valid Idempotency-Key is required.");

        var operationKind = request.Review.Action.Equals("exchange", StringComparison.OrdinalIgnoreCase)
            ? "sale.exchange.v2" : "sale.return.v2";
        var payloadHash = PayloadHash(request);
        var existing = await FindOperationAsync(tenantId, actorId, operationKind, request.IdempotencyKey, cancellationToken);
        if (existing is not null) return ResolveReplay(existing, payloadHash);

        try
        {
            await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
            existing = await FindOperationAsync(tenantId, actorId, operationKind, request.IdempotencyKey, cancellationToken);
            if (existing is not null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return ResolveReplay(existing, payloadHash);
            }

            var identity = new OperationIdentity
            {
                TenantId = tenantId,
                ActorId = actorId,
                OperationKind = operationKind,
                Key = request.IdempotencyKey,
                PayloadHash = payloadHash,
                AggregateIds = request.Review.SaleId.ToString(),
                State = OperationIdentityState.InProgress,
                NextPollDelayMs = 750,
            };
            context.OperationIdentities.Add(identity);
            await context.SaveChangesAsync(cancellationToken);

            var payload = await reviewService.ValidateReviewAsync(request.ReviewToken, request.Review, cancellationToken);
            var review = await reviewService.ReviewAsync(request.Review, cancellationToken);
            if (payload.Action is not ("return" or "exchange") || review.Action != payload.Action)
                throw new ConflictException("The reviewed action is not a return or exchange.");
            if (payload.ReviewDigest != review.ReviewDigest)
                throw new ConflictException("The reviewed financial and stock terms have changed. Review the after-sale action again.");
            if (request.IfMatch != payload.SourceVersion || review.SourceVersion != request.IfMatch)
                throw new ConflictException("The sale changed after review. Refresh the sale and review the return again.");
            await posAccess.RequireAsync(Permission.Refund, cancellationToken);
            if (review.Action == "exchange") await posAccess.RequireAsync(Permission.Sell, cancellationToken);

            var sale = await context.Sales.Include(item => item.Lines).Include(item => item.Payments)
                .FirstOrDefaultAsync(item => item.Id == request.Review.SaleId && item.TenantId == tenantId, cancellationToken)
                ?? throw new NotFoundException("Sale not found.");
            if (!await posAccess.CanViewOthersAsync(cancellationToken) && sale.CashierId != actorId)
                throw new NotFoundException("Sale not found.");
            if (!HasLocation(tenantContext.LocationScope, sale.LocationId))
                throw new ConflictException("The sale is outside the current location scope.");

            var grant = review.ApprovalRequired
                ? await ValidateApprovalAsync(request.ApprovalId, request.IdempotencyKey, payload, review, sale, tenantId, actorId, cancellationToken)
                : null;
            if (!review.ApprovalRequired && request.ApprovalId is not null)
                throw new ConflictException("This review does not accept an approval grant.");

            var ret = await ReturnProcessor.BuildReturnAsync(context, sale.Id,
                request.Review.Lines.Select(line => new CreateReturnLineDto
                {
                    SaleLineId = line.SaleLineId,
                    Qty = line.Quantity,
                    Disposition = line.Disposition,
                }).ToList(), request.RefundTender, grant?.ApproverUserId, request.Reason, cancellationToken,
                approvedByReviewedGrant: review.ApprovalRequired);
            if (review.Action == "exchange")
            {
                if (sender is null) throw new InvalidOperationException("The exchange sale sender is not configured.");
                if (request.Review.RegisterId is not Guid registerId || request.Review.ShiftId is not Guid shiftId)
                    throw new FluentValidation.ValidationException("Exchange review requires a register and open shift.");
                if (request.Review.Payments.Sum(payment => payment.Amount) < review.ReplacementTotal)
                    throw new FluentValidation.ValidationException("Exchange payments must cover the reviewed replacement total.");
                var replacementSale = await sender.Send(new CreateSaleCommand
                {
                    RegisterId = registerId,
                    ShiftId = shiftId,
                    Status = "Completed",
                    Lines = review.ReplacementLines.Select(line => new CreateSaleLineDto
                    {
                        ProductId = line.ProductId,
                        VariantId = line.VariantId,
                        Qty = line.Quantity,
                        UnitPrice = line.UnitPrice,
                        TaxComponentsJson = line.TaxComponentsJson,
                    }).ToList(),
                    Payments = request.Review.Payments.Select(payment => new CreateSalePaymentDto
                    {
                        Tender = payment.Tender,
                        Amount = payment.Amount,
                        Reference = payment.Reference,
                    }).ToList(),
                    AcceptHistoricalFiscalSnapshot = true,
                }, cancellationToken);
                ret.ExchangeSaleId = replacementSale.Id;
            }
            ret.OriginalSale = sale;
            await ReturnProcessor.ApplyEffectsAsync(context, stockLedger, ret, cancellationToken);
            context.ReturnTransactions.Add(ret);

            if (grant is not null)
            {
                grant.ConsumedAtUtc = DateTime.UtcNow;
                grant.ConsumedOperationKey = request.IdempotencyKey;
                if (grant.ChallengeId is Guid challengeId)
                {
                    var challenge = await context.ApprovalChallenges.FirstAsync(item => item.Id == challengeId, cancellationToken);
                    challenge.Status = ApprovalChallengeStatus.Consumed;
                    challenge.ConsumedAtUtc = grant.ConsumedAtUtc;
                }
            }

            await context.SaveChangesAsync(cancellationToken);
            var result = ReturnMapping.ToDto(ret);
            result.OperationId = identity.Id;
            identity.State = OperationIdentityState.Completed;
            identity.ResultJson = JsonSerializer.Serialize(result, JsonOptions);
            identity.ResultStatusCode = 201;
            identity.ResultReferenceType = "ReturnTransaction";
            identity.ResultReferenceId = ret.Id.ToString();
            identity.NextPollDelayMs = null;
            identity.UpdatedAtUtc = DateTime.UtcNow;
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        catch (DbUpdateException)
        {
            context.DiscardChanges();
            var winner = await FindOperationAsync(tenantId, actorId, operationKind, request.IdempotencyKey, cancellationToken);
            if (winner is not null) return ResolveReplay(winner, payloadHash);
            throw;
        }
        catch
        {
            context.DiscardChanges();
            throw;
        }
    }

    private async Task<ApprovalGrant> ValidateApprovalAsync(Guid? approvalId, string operationKey,
        AfterSaleReviewTokenPayload payload, AfterSaleReviewDto review, Sale sale, Guid tenantId,
        string requesterId, CancellationToken cancellationToken)
    {
        if (approvalId is null) throw new ConflictException("This return requires a verified manager approval.");
        var grant = await context.ApprovalGrants.FirstOrDefaultAsync(item => item.Id == approvalId
            && item.TenantId == tenantId && item.RequesterUserId == requesterId, cancellationToken)
            ?? throw new ConflictException("Approval grant is invalid for this operation.");
        if (grant.OperationKey != operationKey || grant.Action != payload.Action
            || grant.ReviewDigest != payload.PayloadDigest || grant.SourceVersion != payload.SourceVersion
            || grant.Amount != review.AffectedTotal
            || grant.ExpiresAtUtc <= DateTime.UtcNow || grant.ReviewExpiresAtUtc <= DateTime.UtcNow
            || grant.ConsumedAtUtc is not null)
            throw new ConflictException("Approval grant is expired, consumed, or bound to a different review.");

        var manager = await context.Users.FirstOrDefaultAsync(user => user.Id == grant.ApproverUserId
            && user.TenantId == tenantId && user.Status == UserStatus.Active, cancellationToken)
            ?? throw new ConflictException("The approving manager is no longer active.");
        var role = manager.RoleId is null ? null : await context.AppRoles.FirstOrDefaultAsync(item => item.Id == manager.RoleId, cancellationToken);
        var required = review.Action == "exchange" ? Permission.Refund | Permission.Sell : Permission.Refund;
        if (role is null || (role.Permissions & required) != required
            || role.MaxUnauthorizedRefundAmount is decimal max && review.AffectedTotal > max
            || !HasLocation(manager.LocationScope, sale.LocationId))
            throw new ConflictException("The approving manager no longer has authority for this action.");
        return grant;
    }

    private Task<OperationIdentity?> FindOperationAsync(Guid tenantId, string actorId, string operationKind,
        string key, CancellationToken cancellationToken) => context.OperationIdentities.AsNoTracking()
        .SingleOrDefaultAsync(item => item.TenantId == tenantId && item.ActorId == actorId
            && item.OperationKind == operationKind && item.Key == key, cancellationToken);

    private static ReturnTransactionDto ResolveReplay(OperationIdentity identity, string payloadHash)
    {
        if (!string.Equals(identity.PayloadHash, payloadHash, StringComparison.Ordinal))
            throw new OperationIdentityConflictException("The Idempotency-Key was already used with a different request.");
        if (identity.State == OperationIdentityState.Completed && identity.ResultJson is not null)
            return JsonSerializer.Deserialize<ReturnTransactionDto>(identity.ResultJson, JsonOptions)
                ?? throw new InvalidOperationException("The saved return result could not be restored.");
        throw new OperationInProgressException(identity.Id, identity.NextPollDelayMs ?? 750);
    }

    private static string PayloadHash(CommitReviewedReturnCommand request)
    {
        var canonical = JsonSerializer.SerializeToUtf8Bytes(new
        {
            request.ReviewToken,
            request.Review,
            request.IfMatch,
            request.ApprovalId,
            request.RefundTender,
            request.Reason,
        }, JsonOptions);
        return Convert.ToHexString(SHA256.HashData(canonical));
    }

    private static bool HasLocation(string? scope, Guid locationId) => scope?.Trim() == "*"
        || (scope ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(value => Guid.TryParse(value, out var id) && id == locationId);
}

/// <summary>Commits a reviewed void and manager consent atomically with stock reversal and durable replay.</summary>
public sealed class ReviewedVoidCommandHandler(
    IAppDbContext context,
    IStockLedger stockLedger,
    IAfterSaleReviewService reviewService,
    IPosAccess posAccess,
    ITenantContext tenantContext) : IRequestHandler<CommitReviewedVoidCommand, SaleDto>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<SaleDto> Handle(CommitReviewedVoidCommand request, CancellationToken cancellationToken)
    {
        var tenantId = tenantContext.TenantId ?? throw new ConflictException("A tenant is required for a reviewed void.");
        var actorId = tenantContext.UserId;
        if (string.IsNullOrWhiteSpace(actorId)) throw new ConflictException("An authenticated actor is required.");
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Length > 200)
            throw new FluentValidation.ValidationException("A valid Idempotency-Key is required.");
        const string operationKind = "sale.void.v2";
        var payloadHash = PayloadHash(request);
        var existing = await FindOperationAsync(tenantId, actorId, request.IdempotencyKey, cancellationToken);
        if (existing is not null) return ResolveReplay(existing, payloadHash);

        try
        {
            await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
            existing = await FindOperationAsync(tenantId, actorId, request.IdempotencyKey, cancellationToken);
            if (existing is not null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return ResolveReplay(existing, payloadHash);
            }
            var identity = new OperationIdentity
            {
                TenantId = tenantId,
                ActorId = actorId,
                OperationKind = operationKind,
                Key = request.IdempotencyKey,
                PayloadHash = payloadHash,
                AggregateIds = request.Review.SaleId.ToString(),
                State = OperationIdentityState.InProgress,
                NextPollDelayMs = 750,
            };
            context.OperationIdentities.Add(identity);
            await context.SaveChangesAsync(cancellationToken);

            var payload = await reviewService.ValidateReviewAsync(request.ReviewToken, request.Review, cancellationToken);
            var review = await reviewService.ReviewAsync(request.Review, cancellationToken);
            if (payload.Action != "void" || review.Action != "void")
                throw new ConflictException("The reviewed action is not a void.");
            if (payload.ReviewDigest != review.ReviewDigest)
                throw new ConflictException("The reviewed financial and stock terms have changed. Review the void again.");
            if (request.IfMatch != payload.SourceVersion || review.SourceVersion != request.IfMatch)
                throw new ConflictException("The sale changed after review. Refresh the sale and review the void again.");
            await posAccess.RequireAsync(Permission.VoidSale, cancellationToken);

            var sale = await context.Sales.Include(item => item.Lines).Include(item => item.Payments)
                .FirstOrDefaultAsync(item => item.Id == request.Review.SaleId && item.TenantId == tenantId, cancellationToken)
                ?? throw new NotFoundException("Sale not found.");
            if (!await posAccess.CanViewOthersAsync(cancellationToken) && sale.CashierId != actorId)
                throw new NotFoundException("Sale not found.");
            if (!HasLocation(tenantContext.LocationScope, sale.LocationId))
                throw new ConflictException("The sale is outside the current location scope.");
            if (!review.ApprovalRequired || request.ApprovalId is null)
                throw new ConflictException("This void requires a verified manager approval.");

            var grant = await context.ApprovalGrants.FirstOrDefaultAsync(item => item.Id == request.ApprovalId
                && item.TenantId == tenantId && item.RequesterUserId == actorId, cancellationToken)
                ?? throw new ConflictException("Approval grant is invalid for this operation.");
            if (grant.OperationKey != request.IdempotencyKey || grant.Action != payload.Action
                || grant.ReviewDigest != payload.PayloadDigest || grant.SourceVersion != payload.SourceVersion
                || grant.Amount != review.AffectedTotal
                || grant.ExpiresAtUtc <= DateTime.UtcNow || grant.ReviewExpiresAtUtc <= DateTime.UtcNow
                || grant.ConsumedAtUtc is not null)
                throw new ConflictException("Approval grant is expired, consumed, or bound to a different review.");
            var manager = await context.Users.FirstOrDefaultAsync(user => user.Id == grant.ApproverUserId
                && user.TenantId == tenantId && user.Status == UserStatus.Active, cancellationToken)
                ?? throw new ConflictException("The approving manager is no longer active.");
            var managerRole = manager.RoleId is null ? null : await context.AppRoles.FirstOrDefaultAsync(item => item.Id == manager.RoleId, cancellationToken);
            if (managerRole is null || (managerRole.Permissions & Permission.VoidSale) != Permission.VoidSale
                || managerRole.MaxUnauthorizedRefundAmount is decimal amountLimit && review.AffectedTotal > amountLimit
                || !HasLocation(manager.LocationScope, sale.LocationId))
                throw new ConflictException("The approving manager no longer has authority for this void.");

            var movements = sale.Lines.Select(line => new StockMovementRequest(
                    MovementType.ReturnIn, line.ProductId, sale.LocationId, line.Qty - line.QtyReturned,
                    VariantId: line.VariantId, BatchId: line.BatchId, ReasonCode: "Void",
                    CorrelationId: sale.Id, OccurredAt: DateTime.UtcNow))
                .Where(movement => movement.QtyDelta > 0).ToList();
            if (movements.Count > 0) await stockLedger.AppendAsync(movements, cancellationToken);
            sale.Status = SaleStatus.Voided;
            sale.VoidedBy = actorId;
            sale.VoidedAt = DateTime.UtcNow;
            grant.ConsumedAtUtc = DateTime.UtcNow;
            grant.ConsumedOperationKey = request.IdempotencyKey;
            if (grant.ChallengeId is Guid challengeId)
            {
                var challenge = await context.ApprovalChallenges.FirstAsync(item => item.Id == challengeId, cancellationToken);
                challenge.Status = ApprovalChallengeStatus.Consumed;
                challenge.ConsumedAtUtc = grant.ConsumedAtUtc;
            }
            await context.SaveChangesAsync(cancellationToken);

            var result = SaleMapping.ToDto(sale, canRefund: true, canVoid: true);
            result.OperationId = identity.Id;
            identity.State = OperationIdentityState.Completed;
            identity.ResultJson = JsonSerializer.Serialize(result, JsonOptions);
            identity.ResultStatusCode = 200;
            identity.ResultReferenceType = "Sale";
            identity.ResultReferenceId = sale.Id.ToString();
            identity.NextPollDelayMs = null;
            identity.UpdatedAtUtc = DateTime.UtcNow;
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        catch (DbUpdateException)
        {
            context.DiscardChanges();
            var winner = await FindOperationAsync(tenantId, actorId, request.IdempotencyKey, cancellationToken);
            if (winner is not null) return ResolveReplay(winner, payloadHash);
            throw;
        }
        catch
        {
            context.DiscardChanges();
            throw;
        }
    }

    private Task<OperationIdentity?> FindOperationAsync(Guid tenantId, string actorId, string key, CancellationToken cancellationToken) =>
        context.OperationIdentities.AsNoTracking().SingleOrDefaultAsync(item => item.TenantId == tenantId
            && item.ActorId == actorId && item.OperationKind == "sale.void.v2" && item.Key == key, cancellationToken);

    private static SaleDto ResolveReplay(OperationIdentity identity, string payloadHash)
    {
        if (identity.PayloadHash != payloadHash)
            throw new OperationIdentityConflictException("The Idempotency-Key was already used with a different request.");
        if (identity.State == OperationIdentityState.Completed && identity.ResultJson is not null)
            return JsonSerializer.Deserialize<SaleDto>(identity.ResultJson, JsonOptions)
                ?? throw new InvalidOperationException("The saved void result could not be restored.");
        throw new OperationInProgressException(identity.Id, identity.NextPollDelayMs ?? 750);
    }

    private static string PayloadHash(CommitReviewedVoidCommand request) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new { request.ReviewToken, request.Review, request.IfMatch, request.ApprovalId }, JsonOptions)));

    private static bool HasLocation(string? scope, Guid locationId) => scope?.Trim() == "*"
        || (scope ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(value => Guid.TryParse(value, out var id) && id == locationId);
}
