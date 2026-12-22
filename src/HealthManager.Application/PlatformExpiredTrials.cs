using System.Globalization;
using HealthManager.Domain;
using Microsoft.EntityFrameworkCore;

namespace HealthManager.Application;

public sealed record ExpiredTrialsResponse(
    IReadOnlyList<PlatformSubscriptionItem> Items, int TotalCount, int Page, int PageSize, DateTimeOffset CheckedAt);

public sealed partial class PlatformSubscriptionsService
{
    public async Task<ExpiredTrialsResponse> ListExpiredTrialsAsync(
        int? days, string? from, string? to, string? search, int page, int pageSize, CancellationToken ct)
    {
        RequirePlatformActor();
        search = search?.Trim();
        if (search?.Length > 100 || page < 1 || pageSize is < 1 or > 100)
            throw new InvalidOperationException("Filtro ou paginação inválidos.");

        var now = clock.GetUtcNow();
        var (start, until) = ExpiredTrialRange(days, from, to, now);
        var trials = from s in db.ClinicSubscriptions.AsNoTracking().LocalTrials()
                     join c in db.Clinics.AsNoTracking() on s.ClinicId equals (Guid?)c.Id
                     where c.Status == ClinicStatus.Active && (s.Status == "trialing" || s.Status == "canceled")
                         && s.CurrentPeriodEnd <= now
                     select new
                     {
                         s.Id, s.CreatedAt, s.Plan, s.Cycle, s.Status, c.Name,
                         s.CurrentPeriodEnd, s.CancelAtPeriodEnd, s.Revision
                     };
        if (start.HasValue) trials = trials.Where(t => t.CurrentPeriodEnd >= start);
        if (until.HasValue) trials = trials.Where(t => t.CurrentPeriodEnd < until);
        if (!string.IsNullOrEmpty(search))
        {
            var name = search.ToLowerInvariant();
            trials = trials.Where(t => t.Name.ToLower().Contains(name));
        }

        var total = await trials.CountAsync(ct);
        var offset = (long)(page - 1) * pageSize;
        if (offset >= total) return new([], total, page, pageSize, now);

        var rows = await trials.OrderByDescending(t => t.CurrentPeriodEnd).ThenBy(t => t.Id)
            .Skip((int)offset).Take(pageSize).ToListAsync(ct);
        var items = rows.Select(t => new PlatformSubscriptionItem(
            t.Id, "registered", t.CreatedAt, t.Plan, t.Cycle, t.Status, t.Name, null,
            t.CurrentPeriodEnd, t.CancelAtPeriodEnd, null,
            TrialManagement: Management(t.Revision, t.Status, t.CurrentPeriodEnd, now))).ToArray();
        return new(items, total, page, pageSize, now);
    }

    private static (DateTimeOffset? Start, DateTimeOffset? Until) ExpiredTrialRange(
        int? days, string? from, string? to, DateTimeOffset now)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        DateTimeOffset Midnight(DateOnly day)
        {
            var local = day.ToDateTime(TimeOnly.MinValue);
            // Some historical São Paulo dates started at 01:00 due to daylight saving.
            if (zone.IsInvalidTime(local)) local = local.AddHours(1);
            return TimeZoneInfo.ConvertTimeToUtc(local, zone);
        }

        if (from is null && to is null)
        {
            if (days == 0) return (null, null);
            if (days is not (null or 7 or 30 or 90))
                throw new InvalidOperationException("Período inválido.");
            return (Midnight(today.AddDays(1 - (days ?? 30))), null);
        }

        if (days.HasValue ||
            !DateOnly.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var first) ||
            !DateOnly.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var last) ||
            first > last)
            throw new InvalidOperationException("Informe um intervalo de datas válido.");
        if (first > today) return (now.AddDays(1), null);
        return (Midnight(first), last < today ? Midnight(last.AddDays(1)) : null);
    }
}
