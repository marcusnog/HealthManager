using HealthManager.Domain;
using Microsoft.EntityFrameworkCore;

namespace HealthManager.Application;

public sealed record ClinicAccessResponse(bool Blocked, DateTimeOffset CheckedAt, DateTimeOffset? TrialEndsAt, int? TrialReminderDays = null, bool CanManageSubscription = false);

public static class TrialReminderSchedule
{
    public static IReadOnlyList<int> Windows { get; } = Array.AsReadOnly(new[] { 1, 3, 7 });

    public static int? DaysBefore(DateTimeOffset? end, DateTimeOffset now)
    {
        if (end is null || end <= now) return null;
        var days = (int)Math.Ceiling((end.Value - now).TotalDays);
        return Windows.Contains(days) ? days : null;
    }
}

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
        var trial = await db.ClinicSubscriptions.AsNoTracking().LocalTrials()
            .Where(s => s.ClinicId == clinicId && (s.Status == "trialing" || s.Status == "canceled"))
            .Select(s => new
            {
                End = s.CurrentPeriodEnd,
                Remind = s.Status == "trialing" && db.Clinics.Any(c => c.Id == clinicId && c.Status == ClinicStatus.Active)
            })
            .SingleOrDefaultAsync(ct);
        var now = clock.GetUtcNow();
        var end = trial?.End;
        return new ClinicAccessResponse(end <= now, now, end,
            trial?.Remind == true ? TrialReminderSchedule.DaysBefore(end, now) : null);
    }
}
