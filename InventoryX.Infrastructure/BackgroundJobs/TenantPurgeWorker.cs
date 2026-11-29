using InventoryX.Application.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace InventoryX.Infrastructure.BackgroundJobs;

public sealed class TenantPurgeWorker(IServiceScopeFactory scopes, ILogger<TenantPurgeWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                if (scope.ServiceProvider.GetRequiredService<IOptions<BillingRolloutOptions>>().Value.EnablePurging)
                    await scope.ServiceProvider.GetRequiredService<TenantPurgeProcessor>().ProcessBatchAsync(DateTime.UtcNow, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) { logger.LogError(error, "Tenant deletion batch failed; uncommitted work will be retried."); }
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }
    }
}
