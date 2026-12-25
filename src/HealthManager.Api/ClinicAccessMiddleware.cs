using System.Security.Claims;
using HealthManager.Api.Controllers;
using HealthManager.Application;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;

namespace HealthManager.Api;

public sealed class ClinicAccessMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, ClinicAccessService access, IWebHostEnvironment environment)
    {
        var endpoint = context.GetEndpoint();
        var user = context.User;
        if (endpoint is not null && user.Identity?.IsAuthenticated == true
            && endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null
            && endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()?.ControllerTypeInfo.AsType() != typeof(AuthController)
            && (user.IsInRole("Admin") || user.IsInRole("Secretary") || user.IsInRole("Doctor")))
        {
            if (!Guid.TryParse(user.FindFirstValue("clinic_id"), out var clinicId))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            if ((await access.CheckAsync(clinicId, context.RequestAborted)).Blocked &&
                !(endpoint.Metadata.GetMetadata<AllowDuringExpiredTrialAttribute>() is not null && user.IsInRole("Admin") &&
                    SubscriptionBilling.Available(environment, context.RequestServices.GetRequiredService<SubscriptionService>())))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                context.Response.Headers.CacheControl = "no-store";
                await context.Response.WriteAsJsonAsync(new
                {
                    status = 403, code = "subscription_required",
                    detail = "O período de teste da clínica terminou."
                }, context.RequestAborted);
                return;
            }
        }
        await next(context);
    }
}
