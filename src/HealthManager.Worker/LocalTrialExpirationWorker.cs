using HealthManager.Infrastructure;

namespace HealthManager.Worker;

public sealed class LocalTrialExpirationWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<LocalTrialExpirationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        var firstRun = true;
        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var processor = scope.ServiceProvider.GetRequiredService<LocalTrialExpirationProcessor>();
                var count = await processor.ProcessAsync(DateTimeOffset.UtcNow, stoppingToken);
                if (firstRun || count > 0)
                    logger.LogInformation("Local trial expiration completed. Canceled {Count} trials.", count);
                firstRun = false;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Local trial expiration failed. Retrying on the next tick.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
