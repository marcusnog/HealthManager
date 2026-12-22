using System.Text.Json;
using HealthManager.Domain;
using Microsoft.EntityFrameworkCore;

namespace HealthManager.Application;

public sealed record TrialHistoryResponse(
    IReadOnlyList<TrialHistoryEntry> Items, int TotalCount, int Page, int PageSize);

public sealed record TrialHistoryEntry(
    Guid Id, string ClinicName, string Action, DateTimeOffset RecordedAt,
    string? PerformedBy, int? Days, DateTimeOffset? PreviousEnd, DateTimeOffset? NewEnd);

public sealed partial class PlatformSubscriptionsService
{
    public async Task<TrialHistoryResponse> ListTrialHistoryAsync(
        Guid? subscriptionId, string? action, string? search, int page, CancellationToken ct)
    {
        RequirePlatformActor();
        const int pageSize = 10;
        search = search?.Trim();
        if (page < 1 || subscriptionId == Guid.Empty || action is not (null or "reactivate" or "extend") || search?.Length > 100)
            throw new InvalidOperationException("Filtro ou página inválidos.");

        var trials = from s in db.ClinicSubscriptions.AsNoTracking().LocalTrials()
                     join c in db.Clinics.AsNoTracking() on s.ClinicId equals (Guid?)c.Id
                     select new { s.Id, s.ClinicId, c.Name };

        if (subscriptionId.HasValue)
        {
            trials = trials.Where(t => t.Id == subscriptionId);
            if (!await trials.AnyAsync(ct)) throw new KeyNotFoundException("Teste local não encontrado.");
        }
        if (!string.IsNullOrEmpty(search))
        {
            var term = search.ToLowerInvariant();
            trials = trials.Where(t => t.Name.ToLower().Contains(term));
        }

        var changes = from log in db.AuditLogs.AsNoTracking()
                      join trial in trials on new { log.EntityId, log.ClinicId }
                          equals new { EntityId = (Guid?)trial.Id, trial.ClinicId }
                      where log.EntityName == nameof(ClinicSubscription)
                          && (log.Action == "trial.reactivated" || log.Action == "trial.extended")
                      select new { log.Id, log.UserId, log.CreatedAt, log.Action, log.PayloadJson, trial.Name };
        if (action != null)
        {
            var eventName = action == "extend" ? "trial.extended" : "trial.reactivated";
            changes = changes.Where(x => x.Action == eventName);
        }

        var total = await changes.CountAsync(ct);
        var offset = (long)(page - 1) * pageSize;
        if (offset >= total) return new([], total, page, pageSize);

        var actors = db.Users.AsNoTracking().Where(u => u.Role == UserRole.PlatformAdmin && u.ClinicId == null);
        var rows = await (from change in changes
                          join actor in actors on change.UserId equals (Guid?)actor.Id into matches
                          from actor in matches.DefaultIfEmpty()
                          orderby change.CreatedAt descending, change.Id descending
                          select new
                          {
                              change.Id, change.Name, change.Action, change.CreatedAt, change.PayloadJson,
                              Actor = actor == null ? null : actor.Name
                          }).Skip((int)offset).Take(pageSize).ToListAsync(ct);

        var items = rows.Select(row =>
        {
            var (days, before, after) = ReadTrialChange(row.PayloadJson);
            var actor = row.Actor?.Trim();
            return new TrialHistoryEntry(row.Id, row.Name,
                row.Action == "trial.extended" ? "extend" : "reactivate", row.CreatedAt,
                string.IsNullOrEmpty(actor) || actor.Contains('@') ? null : actor, days, before, after);
        }).ToArray();
        return new(items, total, page, pageSize);
    }

    private static (int? Days, DateTimeOffset? Before, DateTimeOffset? After) ReadTrialChange(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return default;
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return default;

            DateTimeOffset? Date(string field) =>
                root.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String
                    && value.TryGetDateTimeOffset(out var date) ? date : null;
            int? days = root.TryGetProperty("days", out var count) && count.ValueKind == JsonValueKind.Number
                && count.TryGetInt32(out var n) && n is >= 1 and <= 365 ? n : null;
            return (days, Date("previousEnd"), Date("newEnd"));
        }
        catch (JsonException)
        {
            // An unreadable legacy record must not hide the other changes on this page.
            return default;
        }
    }
}
