using HealthManager.Domain;
using Microsoft.EntityFrameworkCore;

namespace HealthManager.Application;

public sealed record ClinicAccessResponse(bool Blocked, DateTimeOffset CheckedAt, DateTimeOffset? TrialEndsAt);

public static class LocalTrialQueries
{
    public static IQueryable<ClinicSubscription> LocalTrials(this IQueryable<ClinicSubscription> subscriptions) =>
        subscriptions.Where(s => s.DeletedAt == null
            && s.StripeCustomerId == "local_test_customer_" + s.Id.ToString()
            && s.StripeSubscriptionId == "local_test_subscription_" + s.Id.ToString());
}

public sealed class ClinicAccessService(IApplicationDbContext db, TimeProvider clock)
{
    public async Task<ClinicAccessResponse> CheckAsync(Guid clinicId, CancellationToken ct)
    {
        var end = await db.ClinicSubscriptions.AsNoTracking().LocalTrials()
            .Where(s => s.ClinicId == clinicId && (s.Status == "trialing" || s.Status == "canceled"))
            .Select(s => s.CurrentPeriodEnd)
            .SingleOrDefaultAsync(ct);
        var now = clock.GetUtcNow();
        return new ClinicAccessResponse(end <= now, now, end);
    }
}
