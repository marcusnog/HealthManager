using System.Security.Claims;
using HealthManager.Application;
using Microsoft.AspNetCore.Authorization;

namespace HealthManager.Api;

public sealed class SubscriptionAccessMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, SubscriptionService service)
    {
        var principal = context.User;
        var path = context.Request.Path;
        var endpoint = context.GetEndpoint();
        if (service.Enabled && endpoint is not null && endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null &&
            !path.StartsWithSegments("/auth") && !path.StartsWithSegments("/subscriptions") &&
            (principal.IsInRole("Admin") || principal.IsInRole("Secretary") || principal.IsInRole("Doctor")) &&
            Guid.TryParse(principal.FindFirstValue("clinic_id"), out var clinicId) &&
            await service.IsRestrictedAsync(clinicId, context.RequestAborted))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { status = 403, code = "subscription_required", detail = "Regularize a assinatura da clínica." }, context.RequestAborted);
            return;
        }
        await next(context);
    }
}

public sealed class SubscriptionSignupCleanup(IServiceScopeFactory scopes, ILogger<SubscriptionSignupCleanup> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15));
        do
        {
            // Before the cleanup, so a paid signup past its deadline is confirmed instead of closed.
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<SubscriptionService>().RecoverSignupsAsync(stoppingToken);
            }
            catch (Exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Could not recover unconfirmed signups; it will be retried.");
            }
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<SubscriptionService>().CleanupExpiredAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Could not close expired unpaid subscription signups.");
            }
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<SubscriptionService>().ReconcileEndedTrialsAsync(stoppingToken);
            }
            catch (Exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Could not reconcile ended trials; it will be retried.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

public sealed class SubscriptionInvitationDelivery(IServiceScopeFactory scopes, ILogger<SubscriptionInvitationDelivery> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        do
        {
            try
            {
                for (var index = 0; index < 25; index++)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    if (!await scope.ServiceProvider.GetRequiredService<SubscriptionService>().DeliverNextInvitationAsync(stoppingToken))
                        break;
                }
            }
            catch (Exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Subscription invitation queue processing failed; it will be retried.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
