using InventoryX.Application.DTOs.Selling;

namespace InventoryX.Application.Services.IServices;

public interface IAfterSaleReviewService
{
    Task<AfterSaleReviewDto> ReviewAsync(AfterSaleReviewRequest request, CancellationToken cancellationToken);
    Task<AfterSaleReviewTokenPayload> ValidateReviewAsync(string reviewToken, AfterSaleReviewRequest request, CancellationToken cancellationToken);
}

public interface IAfterSaleReviewTokenService
{
    string Protect(string payload);
    string Unprotect(string token);
}
