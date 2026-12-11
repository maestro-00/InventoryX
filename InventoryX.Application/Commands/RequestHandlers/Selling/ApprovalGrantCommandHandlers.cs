using System.Text.Json;
using InventoryX.Application.Commands.Requests.Selling;
using InventoryX.Application.DTOs.Selling;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Repository;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models;
using InventoryX.Domain.Models.Selling;
using InventoryX.Domain.Models.Tenancy;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Commands.RequestHandlers.Selling;

public sealed class ApprovalGrantCommandHandlers(
    IAppDbContext context,
    ITenantContext tenantContext,
    IAfterSaleReviewService reviewService,
    IApprovalAuthenticator authenticator,
    IAfterSaleReviewTokenService tokenService) :
    IRequestHandler<RequestApprovalCommand, ApprovalGrantResponse>,
    IRequestHandler<VerifyApprovalCommand, ApprovalGrantResponse>
{
    private static readonly TimeSpan GrantLifetime = TimeSpan.FromMinutes(2);
    private const int MaxChallengeFailures = 3;

    public async Task<ApprovalGrantResponse> Handle(RequestApprovalCommand request, CancellationToken cancellationToken)
    {
        var binding = await ValidateReviewAndAuthorityAsync(request.ReviewToken, request.Review, cancellationToken);
        var requester = tenantContext.UserId;
        var tenantId = tenantContext.TenantId;
        if (string.IsNullOrWhiteSpace(requester) || tenantId is null)
            throw new ConflictException("An authenticated requester is required for approval.");
        if (!binding.Review.ApprovalRequired)
            throw new ConflictException("This action does not require manager approval.");
        if (!string.Equals(request.OperationKind, binding.Payload.Action, StringComparison.OrdinalIgnoreCase))
            throw new ConflictException("Approval operation kind does not match the reviewed action.");
        var operationKey = ValidateOperationKey(request.OperationKey);

        var existingGrant = await context.ApprovalGrants.FirstOrDefaultAsync(grant =>
            grant.TenantId == tenantId && grant.OperationKey == operationKey, cancellationToken);
        if (existingGrant is not null)
        {
            EnsureSameBinding(existingGrant, requester, binding.Payload, operationKey);
            if (existingGrant.ExpiresAtUtc <= DateTime.UtcNow)
                throw new ConflictException("Approval grant expired. Request a fresh review and approval.");
            await EnsureApproverAuthorityAsync(existingGrant.ApproverUserId, binding.Sale.LocationId, binding.Review, cancellationToken);
            return new ApprovalGrantResponse("approved", ApprovalId: existingGrant.Id, ExpiresAtUtc: existingGrant.ExpiresAtUtc);
        }

        var auth = await authenticator.AuthenticateAsync(request.ManagerIdentifier, request.Password,
            request.TwoFactorCode, cancellationToken);
        if (auth.Status is ApprovalAuthenticationStatus.InvalidCredentials or ApprovalAuthenticationStatus.LockedOut
            || string.IsNullOrWhiteSpace(auth.ManagerUserId))
            throw new ConflictException("Manager authentication failed or is locked. Try again or contact an administrator.");
        await EnsureApproverAuthorityAsync(auth.ManagerUserId, binding.Sale.LocationId, binding.Review, cancellationToken);

        var expires = Earlier(DateTime.UtcNow.Add(GrantLifetime), binding.Payload.ExpiresAtUtc);
        if (auth.Status == ApprovalAuthenticationStatus.TwoFactorRequired)
        {
            var challenge = await context.ApprovalChallenges.FirstOrDefaultAsync(item =>
                item.TenantId == tenantId && item.RequesterUserId == requester && item.OperationKey == operationKey,
                cancellationToken);
            if (challenge is null)
            {
                challenge = new ApprovalChallenge
                {
                    RequesterUserId = requester,
                    ManagerUserId = auth.ManagerUserId,
                    Action = binding.Payload.Action,
                    ReviewDigest = binding.Payload.PayloadDigest,
                    SourceVersion = binding.Payload.SourceVersion,
                    OperationKey = operationKey,
                    ProtectedReviewPayload = tokenService.Protect(JsonSerializer.Serialize(
                        new ApprovalChallengeReviewPayload(request.ReviewToken, request.Review))),
                    Amount = binding.Review.AffectedTotal,
                    ReviewExpiresAtUtc = binding.Payload.ExpiresAtUtc,
                    ExpiresAtUtc = expires,
                };
                context.ApprovalChallenges.Add(challenge);
            }
            else
            {
                EnsureSameBinding(challenge, requester, binding.Payload, operationKey);
                if (challenge.ManagerUserId != auth.ManagerUserId)
                    throw new ConflictException("This operation already has an approval challenge for another manager.");
                challenge.Status = ApprovalChallengeStatus.PendingTwoFactor;
                challenge.ExpiresAtUtc = expires;
                challenge.FailedAttempts = 0;
            }
            await context.SaveChangesAsync(cancellationToken);
            return new ApprovalGrantResponse("two_factor_required", ChallengeId: challenge.Id, ExpiresAtUtc: expires);
        }

        if (auth.Status != ApprovalAuthenticationStatus.Approved)
            throw new ConflictException("Manager authentication failed. Try again.");
        var grant = CreateGrant(null, requester, auth.ManagerUserId, binding.Payload, binding.Review, operationKey, expires);
        context.ApprovalGrants.Add(grant);
        await context.SaveChangesAsync(cancellationToken);
        return new ApprovalGrantResponse("approved", ApprovalId: grant.Id, ExpiresAtUtc: grant.ExpiresAtUtc);
    }

    public async Task<ApprovalGrantResponse> Handle(VerifyApprovalCommand request, CancellationToken cancellationToken)
    {
        var requester = tenantContext.UserId;
        var tenantId = tenantContext.TenantId;
        if (string.IsNullOrWhiteSpace(requester) || tenantId is null)
            throw new ConflictException("An authenticated requester is required for approval.");
        var challenge = await context.ApprovalChallenges.FirstOrDefaultAsync(item =>
            item.Id == request.ChallengeId && item.TenantId == tenantId && item.RequesterUserId == requester,
            cancellationToken) ?? throw new NotFoundException("Approval challenge not found.");
        if (challenge.ExpiresAtUtc <= DateTime.UtcNow || challenge.ReviewExpiresAtUtc <= DateTime.UtcNow)
        {
            challenge.Status = ApprovalChallengeStatus.Expired;
            await context.SaveChangesAsync(cancellationToken);
            throw new ConflictException("Approval challenge expired. Request approval again.");
        }
        ApprovalChallengeReviewPayload challengePayload;
        try
        {
            challengePayload = JsonSerializer.Deserialize<ApprovalChallengeReviewPayload>(
                tokenService.Unprotect(challenge.ProtectedReviewPayload))
                ?? throw new JsonException("Missing review payload.");
        }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or JsonException or FormatException)
        {
            throw new ConflictException("Approval challenge is invalid. Request approval again.");
        }
        var binding = await ValidateReviewAndAuthorityAsync(challengePayload.ReviewToken, challengePayload.Review, cancellationToken);
        EnsureSameBinding(challenge, requester, binding.Payload, challenge.OperationKey);
        if (challenge.Status != ApprovalChallengeStatus.PendingTwoFactor)
            throw new ConflictException("Approval challenge is no longer active.");
        var auth = await authenticator.VerifyTwoFactorAsync(challenge.ManagerUserId, request.TwoFactorCode, cancellationToken);
        if (auth.Status != ApprovalAuthenticationStatus.Approved || auth.ManagerUserId != challenge.ManagerUserId)
        {
            challenge.FailedAttempts++;
            if (auth.Status == ApprovalAuthenticationStatus.LockedOut || challenge.FailedAttempts >= MaxChallengeFailures)
                challenge.Status = ApprovalChallengeStatus.Denied;
            await context.SaveChangesAsync(cancellationToken);
            throw new ConflictException(auth.Status == ApprovalAuthenticationStatus.LockedOut
                ? "Manager account is locked. Contact an administrator."
                : "The verification code was not accepted.");
        }

        await EnsureApproverAuthorityAsync(challenge.ManagerUserId, binding.Sale.LocationId, binding.Review, cancellationToken);
        var expiry = Earlier(challenge.ExpiresAtUtc, binding.Payload.ExpiresAtUtc);
        var grant = CreateGrant(challenge.Id, requester, challenge.ManagerUserId, binding.Payload,
            binding.Review, challenge.OperationKey, expiry);
        challenge.Status = ApprovalChallengeStatus.Verified;
        challenge.VerifiedAtUtc = DateTime.UtcNow;
        context.ApprovalGrants.Add(grant);
        await context.SaveChangesAsync(cancellationToken);
        return new ApprovalGrantResponse("approved", ApprovalId: grant.Id, ExpiresAtUtc: grant.ExpiresAtUtc);
    }

    private async Task<ValidatedApprovalBinding> ValidateReviewAndAuthorityAsync(
        string token, AfterSaleReviewRequest request, CancellationToken cancellationToken)
    {
        var payload = await reviewService.ValidateReviewAsync(token, request, cancellationToken);
        var review = await reviewService.ReviewAsync(request, cancellationToken);
        if (review.SourceVersion != payload.SourceVersion || review.Action != payload.Action)
            throw new ConflictException("The review changed. Review the action again.");
        var sale = await context.Sales.Include(item => item.Lines).FirstOrDefaultAsync(item =>
            item.Id == request.SaleId && item.TenantId == tenantContext.TenantId, cancellationToken)
            ?? throw new NotFoundException("Sale not found.");
        return new ValidatedApprovalBinding(payload, review, sale);
    }

    private async Task EnsureApproverAuthorityAsync(string managerUserId, Guid locationId,
        AfterSaleReviewDto review, CancellationToken cancellationToken)
    {
        var manager = await context.Users.FirstOrDefaultAsync(user => user.Id == managerUserId
            && user.TenantId == tenantContext.TenantId && user.Status == UserStatus.Active, cancellationToken)
            ?? throw new ConflictException("Manager does not have authority for this action.");
        var role = manager.RoleId is null ? null : await context.AppRoles.FirstOrDefaultAsync(item => item.Id == manager.RoleId, cancellationToken);
        var required = review.Action switch
        {
            "void" => Permission.VoidSale,
            "exchange" => Permission.Refund | Permission.Sell,
            _ => Permission.Refund,
        };
        if (role is null || (role.Permissions & required) != required)
            throw new ConflictException("Manager does not have authority for this action.");
        if (role.MaxUnauthorizedRefundAmount is decimal limit && review.AffectedTotal > limit)
            throw new ConflictException("Manager is not authorized for this amount.");
        if (!HasLocation(manager.LocationScope, locationId))
            throw new ConflictException("Manager is not authorized for this location.");
    }

    private static bool HasLocation(string? locationScope, Guid locationId)
        => locationScope?.Trim() == "*" || (locationScope ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(value => Guid.TryParse(value, out var id) && id == locationId);

    private static ApprovalGrant CreateGrant(Guid? challengeId, string requester, string manager,
        AfterSaleReviewTokenPayload payload, AfterSaleReviewDto review, string operationKey, DateTime expires)
        => new()
        {
            ChallengeId = challengeId,
            RequesterUserId = requester,
            ApproverUserId = manager,
            Action = payload.Action,
            ReviewDigest = payload.PayloadDigest,
            SourceVersion = payload.SourceVersion,
            OperationKey = operationKey,
            Amount = review.AffectedTotal,
            ReviewExpiresAtUtc = payload.ExpiresAtUtc,
            ExpiresAtUtc = expires,
        };

    private static void EnsureSameBinding(ApprovalChallenge challenge, string requester,
        AfterSaleReviewTokenPayload payload, string operationKey)
    {
        if (challenge.RequesterUserId != requester || challenge.OperationKey != operationKey
            || challenge.Action != payload.Action || challenge.ReviewDigest != payload.PayloadDigest
            || challenge.SourceVersion != payload.SourceVersion)
            throw new ConflictException("Approval challenge does not match this reviewed operation.");
    }

    private static void EnsureSameBinding(ApprovalGrant grant, string requester,
        AfterSaleReviewTokenPayload payload, string operationKey)
    {
        if (grant.RequesterUserId != requester || grant.OperationKey != operationKey
            || grant.Action != payload.Action || grant.ReviewDigest != payload.PayloadDigest
            || grant.SourceVersion != payload.SourceVersion)
            throw new ConflictException("Approval grant does not match this reviewed operation.");
    }

    private static string ValidateOperationKey(string key)
    {
        var trimmed = key.Trim();
        if (trimmed.Length is < 1 or > 200)
            throw new FluentValidation.ValidationException("Operation key must contain between 1 and 200 characters.");
        return trimmed;
    }

    private static DateTime Earlier(DateTime left, DateTime right) => left <= right ? left : right;

    private sealed record ValidatedApprovalBinding(
        AfterSaleReviewTokenPayload Payload,
        AfterSaleReviewDto Review,
        Sale Sale);
}
