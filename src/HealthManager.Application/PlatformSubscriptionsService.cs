using System.Text.Json;
using System.Text.Json.Serialization;
using HealthManager.Domain;
using Microsoft.EntityFrameworkCore;

namespace HealthManager.Application;

public sealed record LocalTrialManagement(string Action, Guid Revision, DateTimeOffset CheckedAt);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ManageLocalTrialRequest(string Action, int Days, Guid Revision);

public sealed record LocalTrialResult(DateTimeOffset CurrentPeriodEnd);

public sealed record PlatformSubscriptionItem(
    Guid Id,
    string Stage,
    DateTimeOffset RecordedAt,
    string Plan,
    string Cycle,
    string Status,
    string? ClinicName,
    string? MaskedEmail,
    DateTimeOffset? CurrentPeriodEnd,
    bool CancelAtPeriodEnd,
    string? InvitationStatus,
    DateTimeOffset? SignupCreatedAt = null,
    DateTimeOffset? InvitationSentAt = null,
    DateTimeOffset? InvitationExpiresAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LocalTrialManagement? TrialManagement = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? StripeTrial = null);

public sealed record PlatformSubscriptionsSummary(int ActiveCount, int PendingRegistrationCount, int PaymentIssueCount);

public sealed record PlatformSubscriptionsResponse(IReadOnlyList<PlatformSubscriptionItem> Items, int TotalCount, int Page, int PageSize, PlatformSubscriptionsSummary Summary);

public sealed partial class PlatformSubscriptionsService(IApplicationDbContext db, ITenantProvider tenant, TimeProvider clock)
{
    private static readonly string[] KnownStripeStatuses = ["active", "past_due", "canceled", "unpaid", "incomplete", "incomplete_expired", "trialing", "paused"];

    public async Task<PlatformSubscriptionsResponse> ListAsync(string? stage, int page, int pageSize, CancellationToken ct,
        string? search = null, string? plan = null, string? status = null, string? cycle = null)
    {
        if (!tenant.IsPlatformAdmin) throw new ForbiddenAccessException();
        search = search?.Trim();
        if (stage is not (null or "pending" or "registered") || page < 1 || pageSize is < 1 or > 100 ||
            search?.Length > 100 || plan is not (null or "essencial" or "profissional" or "clinica") ||
            cycle is not (null or "monthly" or "annual") ||
            (status is not (null or "unknown") && !KnownStripeStatuses.Contains(status)))
            throw new InvalidOperationException("Filtro ou paginação inválidos.");

        var pending = db.PendingSubscriptionSignups.AsNoTracking()
            .Where(x => x.PaidAt != null && x.ClosedAt == null && x.ConsumedAt == null)
            .Select(x => new
            {
                x.Id,
                Stage = "pending",
                RecordedAt = x.PaidAt ?? x.CreatedAt,
                x.Plan,
                x.Cycle,
                Status = x.StripeStatus,
                ClinicName = (string?)null,
                Email = (string?)x.AdminEmail,
                CurrentPeriodEnd = (DateTimeOffset?)null,
                CancelAtPeriodEnd = false,
                x.InvitationExpiresAt,
                x.InvitationSentAt,
                SignupCreatedAt = (DateTimeOffset?)x.CreatedAt,
                StripeTrial = x.StripeStatus == "trialing"
            });
        var registered = from subscription in db.ClinicSubscriptions.AsNoTracking()
                         join clinic in db.Clinics.AsNoTracking() on subscription.ClinicId equals (Guid?)clinic.Id
                         select new
                         {
                             subscription.Id,
                             Stage = "registered",
                             RecordedAt = subscription.CreatedAt,
                             subscription.Plan,
                             subscription.Cycle,
                             Status = (string?)subscription.Status,
                             ClinicName = (string?)clinic.Name,
                             Email = (string?)null,
                             subscription.CurrentPeriodEnd,
                             subscription.CancelAtPeriodEnd,
                             InvitationExpiresAt = (DateTimeOffset?)null,
                             InvitationSentAt = (DateTimeOffset?)null,
                             SignupCreatedAt = (DateTimeOffset?)null,
                             // A local test is trialing too, but its identifiers never start with sub_.
                             StripeTrial = subscription.Status == "trialing" && subscription.StripeSubscriptionId.StartsWith("sub_")
                         };

        var query = stage switch
        {
            "pending" => pending,
            "registered" => registered,
            _ => pending.Concat(registered)
        };
        if (!string.IsNullOrEmpty(search))
        {
            var normalizedSearch = search.ToLowerInvariant();
            query = query.Where(x => x.Stage == "registered" && x.ClinicName != null && x.ClinicName.ToLower().Contains(normalizedSearch));
        }
        if (plan != null) query = query.Where(x => x.Plan == plan);
        if (cycle != null) query = query.Where(x => x.Cycle == cycle);
        if (status == "unknown") query = query.Where(x => x.Status == null || !KnownStripeStatuses.Contains(x.Status));
        else if (status != null) query = query.Where(x => x.Status == status);

        var counts = await query.GroupBy(_ => 1).Select(group => new
        {
            TotalCount = group.Count(),
            ActiveCount = group.Count(x => x.Status == "active"),
            PendingRegistrationCount = group.Count(x => x.Stage == "pending"),
            PaymentIssueCount = group.Count(x => x.Status == "past_due" || x.Status == "unpaid")
        }).SingleOrDefaultAsync(ct);
        var totalCount = counts?.TotalCount ?? 0;
        var summary = new PlatformSubscriptionsSummary(counts?.ActiveCount ?? 0, counts?.PendingRegistrationCount ?? 0, counts?.PaymentIssueCount ?? 0);
        var offset = (long)(page - 1) * pageSize;
        if (offset >= totalCount) return new([], totalCount, page, pageSize, summary);

        var rows = await query.OrderByDescending(x => x.RecordedAt).ThenBy(x => x.Id).ThenBy(x => x.Stage)
            .Skip((int)offset).Take(pageSize).ToListAsync(ct);
        var now = clock.GetUtcNow();
        var candidates = rows.Where(x => x.Stage == "registered" && x.Status is "trialing" or "canceled")
            .Select(x => x.Id).ToArray();
        var local = candidates.Length == 0 ? null : await db.ClinicSubscriptions.AsNoTracking().LocalTrials()
            .Where(s => candidates.Contains(s.Id))
            .Select(s => new { s.Id, s.Revision, s.Status, s.CurrentPeriodEnd })
            .ToDictionaryAsync(s => s.Id, ct);

        LocalTrialManagement? ForRow(Guid id, string? status, DateTimeOffset? end)
        {
            if (local is null || !local.TryGetValue(id, out var trial) || trial.Status != status || trial.CurrentPeriodEnd != end)
                return null;
            return Management(trial.Revision, status, end, now);
        }
        var items = rows.Select(x => new PlatformSubscriptionItem(
            x.Id, x.Stage, x.RecordedAt, x.Plan, x.Cycle, KnownStatus(x.Status), x.ClinicName, MaskEmail(x.Email),
            x.CurrentPeriodEnd, x.CancelAtPeriodEnd,
            x.Stage == "pending" ? InvitationStatus(x.InvitationExpiresAt, x.InvitationSentAt, now) : null,
            x.SignupCreatedAt, x.InvitationSentAt, x.InvitationExpiresAt,
            x.Stage == "registered" ? ForRow(x.Id, x.Status, x.CurrentPeriodEnd) : null,
            x.StripeTrial ? true : null)).ToList();
        return new(items, totalCount, page, pageSize, summary);
    }

    private static LocalTrialManagement? Management(Guid? revision, string? status, DateTimeOffset? end, DateTimeOffset now)
    {
        if (revision is not Guid version || version == Guid.Empty || end is null) return null;
        if (end <= now && status is "canceled" or "trialing") return new("reactivate", version, now);
        if (end > now && status == "trialing") return new("extend", version, now);
        return null;
    }

    public async Task<LocalTrialResult> ManageTrialAsync(Guid id, ManageLocalTrialRequest request, CancellationToken ct)
    {
        if (!tenant.IsPlatformAdmin || tenant.UserId is not Guid actor || actor == Guid.Empty)
            throw new ForbiddenAccessException();
        if (request.Days is < 1 or > 365 || request.Revision == Guid.Empty || request.Action is not ("extend" or "reactivate"))
            throw new InvalidOperationException("Informe uma ação válida, a versão atual e um prazo de 1 a 365 dias.");

        var trial = await db.ClinicSubscriptions.LocalTrials()
            .SingleOrDefaultAsync(s => s.Id == id && db.Clinics.Any(c => c.Id == s.ClinicId), ct)
            ?? throw new KeyNotFoundException("Teste local não encontrado.");
        var now = clock.GetUtcNow();
        var previousEnd = trial.CurrentPeriodEnd;
        var previousStatus = trial.Status;
        var allowed = Management(trial.Revision, previousStatus, previousEnd, now);
        if (allowed is null || allowed.Revision != request.Revision || allowed.Action != request.Action)
            throw new DbUpdateConcurrencyException("Atualize a assinatura antes de continuar.");

        var start = allowed.Action == "extend" ? previousEnd!.Value : now;
        var newEnd = start.AddDays(request.Days);
        trial.CurrentPeriodEnd = newEnd;
        trial.Status = "trialing";
        trial.CancelAtPeriodEnd = true;
        trial.Revision = Guid.NewGuid();
        db.AuditLogs.Add(new AuditLog
        {
            ClinicId = trial.ClinicId, UserId = actor, EntityName = nameof(ClinicSubscription), EntityId = trial.Id,
            Action = allowed.Action == "extend" ? "trial.extended" : "trial.reactivated",
            PayloadJson = JsonSerializer.Serialize(new { days = request.Days, previousStatus, previousEnd, newEnd })
        });
        await db.SaveChangesAsync(ct);
        return new LocalTrialResult(newEnd);
    }

    private static string KnownStatus(string? status) => status != null && KnownStripeStatuses.Contains(status) ? status : "unknown";

    private static string InvitationStatus(DateTimeOffset? expiresAt, DateTimeOffset? sentAt, DateTimeOffset now)
    {
        if (expiresAt <= now) return "expired";
        return sentAt.HasValue ? "sent" : "pending";
    }

    private static string? MaskEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        var value = email.Trim();
        var separator = value.IndexOf('@');
        if (separator <= 0 || separator == value.Length - 1 || separator != value.LastIndexOf('@')) return null;
        return $"{value[0]}***@{value[separator + 1]}***";
    }
}
