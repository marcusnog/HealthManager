using HealthManager.Domain;
using Microsoft.EntityFrameworkCore;

namespace HealthManager.Application;

public sealed record ExpiringTrialsSummary(
    int Within24Hours, int Within3Days, int Within7Days, int Within15Days, int Within30Days);

public sealed record ExpiringTrialsResponse(
    IReadOnlyList<PlatformSubscriptionItem> Items, int TotalCount, int Page, int PageSize,
    DateTimeOffset CheckedAt, ExpiringTrialsSummary Summary);

public sealed partial class PlatformSubscriptionsService
{
    public async Task<ExpiringTrialsResponse> ListExpiringTrialsAsync(
        int days, string? search, int page, int pageSize, CancellationToken ct)
    {
        RequirePlatformActor();
        search = search?.Trim();
        if (days is not (1 or 3 or 7 or 15 or 30) || search?.Length > 100 || page < 1 || pageSize is < 1 or > 100)
            throw new InvalidOperationException("Filtro ou paginação inválidos.");

        var now = clock.GetUtcNow();
        var day1 = now.AddDays(1);
        var day3 = now.AddDays(3);
        var day7 = now.AddDays(7);
        var day15 = now.AddDays(15);
        var day30 = now.AddDays(30);
        var trials = from s in db.ClinicSubscriptions.AsNoTracking().LocalTrials()
                     join c in db.Clinics.AsNoTracking() on s.ClinicId equals (Guid?)c.Id
                     where c.Status == ClinicStatus.Active && s.Status == "trialing"
                         && s.CurrentPeriodEnd > now && s.CurrentPeriodEnd <= day30
                     select new
                     {
                         s.Id, s.CreatedAt, s.Plan, s.Cycle, s.Status, c.Name,
                         s.CurrentPeriodEnd, s.CancelAtPeriodEnd, s.Revision
                     };

        if (!string.IsNullOrEmpty(search))
        {
            var name = search.ToLowerInvariant();
            trials = trials.Where(t => t.Name.ToLower().Contains(name));
        }

        var summary = await trials.GroupBy(_ => 1).Select(g => new ExpiringTrialsSummary(
            g.Count(t => t.CurrentPeriodEnd <= day1),
            g.Count(t => t.CurrentPeriodEnd <= day3),
            g.Count(t => t.CurrentPeriodEnd <= day7),
            g.Count(t => t.CurrentPeriodEnd <= day15),
            g.Count())).SingleOrDefaultAsync(ct) ?? new(0, 0, 0, 0, 0);

        var total = days switch
        {
            1 => summary.Within24Hours,
            3 => summary.Within3Days,
            7 => summary.Within7Days,
            15 => summary.Within15Days,
            _ => summary.Within30Days
        };
        var offset = (long)(page - 1) * pageSize;
        if (offset >= total) return new([], total, page, pageSize, now, summary);

        var cutoff = now.AddDays(days);
        var rows = await trials.Where(t => t.CurrentPeriodEnd <= cutoff)
            .OrderBy(t => t.CurrentPeriodEnd).ThenBy(t => t.Id)
            .Skip((int)offset).Take(pageSize).ToListAsync(ct);
        var items = rows.Select(t => new PlatformSubscriptionItem(
            t.Id, "registered", t.CreatedAt, t.Plan, t.Cycle, t.Status, t.Name, null,
            t.CurrentPeriodEnd, t.CancelAtPeriodEnd, null,
            TrialManagement: Management(t.Revision, t.Status, t.CurrentPeriodEnd, now))).ToArray();
        return new(items, total, page, pageSize, now, summary);
    }
}
