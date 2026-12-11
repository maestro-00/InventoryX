using InventoryX.Application.DTOs.Selling;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models;
using InventoryX.Domain.Models.Tenancy;
using Microsoft.AspNetCore.Identity;

namespace InventoryX.Infrastructure.Services;

public sealed class ApprovalAuthenticator(
    UserManager<User> userManager,
    SignInManager<User> signInManager,
    ITenantContext tenantContext) : IApprovalAuthenticator
{
    public async Task<ApprovalAuthenticationResult> AuthenticateAsync(
        string managerIdentifier,
        string password,
        string? twoFactorCode,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var manager = await userManager.FindByIdAsync(managerIdentifier)
            ?? await userManager.FindByEmailAsync(managerIdentifier);
        if (manager is null || manager.Status != UserStatus.Active || manager.TenantId != tenantContext.TenantId)
            return new ApprovalAuthenticationResult(ApprovalAuthenticationStatus.InvalidCredentials);

        // CheckPasswordSignInAsync applies the existing Identity lockout policy and does not issue a session cookie.
        var passwordResult = await signInManager.CheckPasswordSignInAsync(manager, password, lockoutOnFailure: true);
        if (passwordResult.IsLockedOut)
            return new ApprovalAuthenticationResult(ApprovalAuthenticationStatus.LockedOut);
        if (!passwordResult.Succeeded)
            return new ApprovalAuthenticationResult(ApprovalAuthenticationStatus.InvalidCredentials);

        if (manager.TwoFactorEnabled)
        {
            if (string.IsNullOrWhiteSpace(twoFactorCode))
                return new ApprovalAuthenticationResult(ApprovalAuthenticationStatus.TwoFactorRequired, manager.Id);
            var validCode = await userManager.VerifyTwoFactorTokenAsync(
                manager, userManager.Options.Tokens.AuthenticatorTokenProvider, twoFactorCode);
            if (!validCode)
                return await RecordTwoFactorFailureAsync(manager);
        }

        await userManager.ResetAccessFailedCountAsync(manager);
        return new ApprovalAuthenticationResult(ApprovalAuthenticationStatus.Approved, manager.Id);
    }

    public async Task<ApprovalAuthenticationResult> VerifyTwoFactorAsync(
        string managerUserId,
        string twoFactorCode,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var manager = await userManager.FindByIdAsync(managerUserId);
        if (manager is null || manager.Status != UserStatus.Active || manager.TenantId != tenantContext.TenantId
            || !manager.TwoFactorEnabled)
            return new ApprovalAuthenticationResult(ApprovalAuthenticationStatus.InvalidCredentials);
        if (await userManager.IsLockedOutAsync(manager))
            return new ApprovalAuthenticationResult(ApprovalAuthenticationStatus.LockedOut);
        var validCode = !string.IsNullOrWhiteSpace(twoFactorCode)
            && await userManager.VerifyTwoFactorTokenAsync(manager,
                userManager.Options.Tokens.AuthenticatorTokenProvider, twoFactorCode);
        if (!validCode) return await RecordTwoFactorFailureAsync(manager);
        await userManager.ResetAccessFailedCountAsync(manager);
        return new ApprovalAuthenticationResult(ApprovalAuthenticationStatus.Approved, manager.Id);
    }

    private async Task<ApprovalAuthenticationResult> RecordTwoFactorFailureAsync(User manager)
    {
        var failed = await userManager.AccessFailedAsync(manager);
        return new ApprovalAuthenticationResult(failed.Succeeded && !await userManager.IsLockedOutAsync(manager)
            ? ApprovalAuthenticationStatus.InvalidCredentials
            : ApprovalAuthenticationStatus.LockedOut);
    }
}
