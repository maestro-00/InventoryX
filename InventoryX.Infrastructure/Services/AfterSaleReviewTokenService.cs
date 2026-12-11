using InventoryX.Application.Services.IServices;
using Microsoft.AspNetCore.DataProtection;

namespace InventoryX.Infrastructure.Services;

public sealed class AfterSaleReviewTokenService(IDataProtectionProvider provider) : IAfterSaleReviewTokenService
{
    private readonly IDataProtector _protector = provider.CreateProtector("InventoryX.AfterSaleReview.v1");
    public string Protect(string payload) => _protector.Protect(payload);
    public string Unprotect(string token) => _protector.Unprotect(token);
}
