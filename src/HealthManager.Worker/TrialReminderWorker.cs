using HealthManager.Infrastructure;

namespace HealthManager.Worker;

public sealed class TrialReminderWorker(
    IServiceScopeFactory scopeFactory, TrialReminderOptions options, ILogger<TrialReminderWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Configured)
        {
            if (options.EmailEnabled)
                logger.LogWarning("Trial reminder email disabled. SMTP configuration is incomplete.");
            else
                logger.LogInformation("Trial reminder email disabled.");
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var processor = scope.ServiceProvider.GetRequiredService<TrialReminderProcessor>();
                var count = await processor.ProcessAsync(stoppingToken);
                if (count > 0)
                    logger.LogInformation("Sent {Count} trial reminders.", count);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError("Trial reminder processing failed ({ErrorType}).", ex.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
