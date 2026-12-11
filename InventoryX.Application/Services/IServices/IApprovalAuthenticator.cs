using InventoryX.Application.DTOs.Selling;

namespace InventoryX.Application.Services.IServices;

public interface IApprovalAuthenticator
{
    Task<ApprovalAuthenticationResult> AuthenticateAsync(
        string managerIdentifier,
        string password,
        string? twoFactorCode,
        CancellationToken cancellationToken);
    Task<ApprovalAuthenticationResult> VerifyTwoFactorAsync(
        string managerUserId,
        string twoFactorCode,
        CancellationToken cancellationToken);
}
