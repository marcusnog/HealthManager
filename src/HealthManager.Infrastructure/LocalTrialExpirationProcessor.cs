using HealthManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace HealthManager.Infrastructure;

public sealed class LocalTrialExpirationProcessor(AppDbContext db, IHttpContextAccessor http)
{
    public async Task<int> ProcessAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Only the background worker may scan across clinics.
        if (http.HttpContext is not null)
            throw new InvalidOperationException("Local trial expiration cannot run in a request.");

        var utcNow = now.ToUniversalTime();
        var due = db.ClinicSubscriptions.IgnoreQueryFilters()
            .Where(s => s.DeletedAt == null && s.Status == "trialing" && s.CancelAtPeriodEnd
                && s.CurrentPeriodEnd != null && s.CurrentPeriodEnd <= utcNow
                && s.StripeCustomerId == "local_test_customer_" + s.Id.ToString()
                && s.StripeSubscriptionId == "local_test_subscription_" + s.Id.ToString()
                && db.Clinics.Any(c => c.Id == s.ClinicId && c.DeletedAt == null));

        if (db.Database.IsInMemory())
        {
            // EF's in-memory provider does not implement ExecuteUpdate.
            var trials = await due.ToListAsync(cancellationToken);
            foreach (var trial in trials)
            {
                trial.Status = "canceled";
                trial.CancelAtPeriodEnd = false;
                trial.Revision = Guid.NewGuid();
            }
            if (trials.Count > 0)
                await db.SaveChangesAsync(cancellationToken);
            return trials.Count;
        }

        // Recheck eligibility in the UPDATE itself, including on concurrent worker runs.
        return await due.ExecuteUpdateAsync(set => set
            .SetProperty(s => s.Status, "canceled")
            .SetProperty(s => s.CancelAtPeriodEnd, false)
            .SetProperty(s => s.UpdatedAt, utcNow)
            .SetProperty(s => s.Revision, s => Guid.NewGuid()), cancellationToken);
    }
}
