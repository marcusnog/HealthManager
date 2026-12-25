using HealthManager.Application;

namespace HealthManager.Api;

/// <summary>The single availability check of subscription billing: the startup mode, confirmed again against the environment.</summary>
public static class SubscriptionBilling
{
    /// <summary>Existing subscriptions can be read and managed (webhook, current, sync, portal, completion).</summary>
    public static bool Available(IWebHostEnvironment environment, SubscriptionService service) => service.Mode switch
    {
        SubscriptionMode.Test => environment.IsDevelopment() || environment.IsEnvironment("Testing") || environment.IsStaging(),
        SubscriptionMode.Live => environment.IsProduction(),
        _ => false
    };

    /// <summary>New signups and clinic checkouts are being sold.</summary>
    public static bool AcceptsNew(IWebHostEnvironment environment, SubscriptionService service) =>
        Available(environment, service) && service.AcceptsNewContracts;

    /// <summary>Mode reported to clients; null is omitted from the JSON and means off.</summary>
    public static string? ModeName(IWebHostEnvironment environment, SubscriptionService service) =>
        !Available(environment, service) ? null : service.Mode == SubscriptionMode.Live ? "live" : "test";
}

/// <summary>Lets the Admin of an expired local trial reach this action while subscription billing is available.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class AllowDuringExpiredTrialAttribute : Attribute;
