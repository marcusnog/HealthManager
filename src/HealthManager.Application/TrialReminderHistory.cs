using System.Text.Json;
using System.Text.Json.Serialization;
using HealthManager.Domain;
using Microsoft.EntityFrameworkCore;

namespace HealthManager.Application;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ResendTrialReminderRequest(Guid Revision);
public sealed record TrialReminderQueued(Guid Id);
public sealed record TrialReminderHistory(IReadOnlyList<TrialReminderEntry> Items, int TotalCount, int Page, int PageSize, bool ResendAvailable);
public sealed record TrialReminderEntry(
    Guid Id, Guid Revision, string? MaskedEmail, DateTimeOffset TrialEndsAt, int DaysBefore, bool Manual,
    DateTimeOffset RecordedAt, int Attempts, DateTimeOffset? LastAttemptAt, DateTimeOffset? SentAt,
    string Status, DateTimeOffset? NextAttemptAt, bool CanResend, DateTimeOffset? ResendAfter);

public sealed partial class PlatformSubscriptionsService
{
    private sealed record ReminderRow(TrialReminderDelivery Delivery, string? Email, bool Active, bool Superseded);

    private Guid RequirePlatformActor()
    {
        if (!tenant.IsPlatformAdmin || tenant.UserId is not Guid actor || actor == Guid.Empty)
            throw new ForbiddenAccessException();
        return actor;
    }

    private async Task<IQueryable<ReminderRow>> RemindersAsync(Guid id, CancellationToken ct, Guid? target = null)
    {
        var trial = await (from s in db.ClinicSubscriptions.AsNoTracking().LocalTrials()
                           join c in db.Clinics on s.ClinicId equals (Guid?)c.Id
                           where s.Id == id
                           select new { s.ClinicId, s.CurrentPeriodEnd, Active = s.Status == "trialing" && c.Status == ClinicStatus.Active })
            .SingleOrDefaultAsync(ct) ?? throw new KeyNotFoundException("Teste local não encontrado.");

        var deliveries = db.TrialReminderDeliveries.Where(d => d.SubscriptionId == id && d.ClinicId == trial.ClinicId);
        var selected = target.HasValue ? deliveries.Where(d => d.Id == target.Value) : deliveries;
        return from d in selected
               join u in db.Users.Where(u => u.ClinicId == trial.ClinicId) on d.UserId equals u.Id into users
               from admin in users.DefaultIfEmpty()
               orderby d.CreatedAt descending, d.Id descending
               select new ReminderRow(d, admin == null ? null : admin.Email,
                   trial.Active && trial.CurrentPeriodEnd == d.TrialEndsAt && admin != null &&
                   admin.IsActive && admin.Role == UserRole.Admin && admin.Email != "",
                   deliveries.Any(other => other.UserId == d.UserId && other.TrialEndsAt == d.TrialEndsAt &&
                       other.DaysBefore == d.DaysBefore && other.Sequence > d.Sequence));
    }

    private static TrialReminderEntry Describe(ReminderRow row, DateTimeOffset now, bool resendAvailable)
    {
        var d = row.Delivery;
        var manual = d.Sequence > 0;
        var current = row.Active && TrialReminderSchedule.DaysBefore(d.TrialEndsAt, now) == d.DaysBefore;
        var incomplete = d.SentAt == null && d.Attempts > 0 && d.LastAttemptAt != null && d.FailedAt == null;
        var exhausted = manual || d.Attempts >= TrialReminderDelivery.MaxAutomaticAttempts;
        var status = d.SentAt != null ? "sent"
            : d.SkippedAt != null ? "skipped"
            : incomplete && d.NextAttemptAt > now ? "sending"
            : incomplete && exhausted ? "unknown"
            : d.Attempts > 0 && exhausted ? "failed"
            : manual && now >= d.TrialEndsAt.AddDays(1 - d.DaysBefore) ? "skipped"
            : !manual && !current ? "skipped"
            : d.Attempts == 0 ? "queued" : "retrying";
        var completed = status is "sent" or "failed";
        var availableAt = (d.SentAt ?? d.FailedAt ?? d.UpdatedAt).AddMinutes(15);
        var eligible = resendAvailable && current && completed && !row.Superseded;
        return new(d.Id, d.Revision, MaskEmail(row.Email), d.TrialEndsAt, d.DaysBefore, manual,
            d.CreatedAt, d.Attempts, d.LastAttemptAt, d.SentAt, status,
            status == "retrying" ? d.NextAttemptAt : null, eligible && now >= availableAt,
            eligible && now < availableAt && TrialReminderSchedule.DaysBefore(d.TrialEndsAt, availableAt) == d.DaysBefore
                ? availableAt : null);
    }

    private async Task<bool> WorkerAvailableAsync(DateTimeOffset now, CancellationToken ct)
    {
        var signal = await db.TrialReminderWorkerAvailabilities.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == TrialReminderWorkerAvailability.SingletonId, ct);
        return signal?.IsAvailable(now) == true;
    }

    public async Task<TrialReminderHistory> ListRemindersAsync(Guid id, int page, CancellationToken ct)
    {
        RequirePlatformActor();
        const int pageSize = 10;
        if (page < 1) throw new InvalidOperationException("Página inválida.");
        var query = (await RemindersAsync(id, ct)).AsNoTracking();
        var count = await query.CountAsync(ct);
        var offset = (long)(page - 1) * pageSize;
        var now = clock.GetUtcNow();
        var available = await WorkerAvailableAsync(now, ct);
        if (offset >= count) return new([], count, page, pageSize, available);
        var rows = await query.Skip((int)offset).Take(pageSize).ToListAsync(ct);
        return new(rows.Select(row => Describe(row, now, available)).ToList(), count, page, pageSize, available);
    }

    public async Task<TrialReminderQueued> ResendReminderAsync(
        Guid id, Guid deliveryId, ResendTrialReminderRequest request, CancellationToken ct)
    {
        var actor = RequirePlatformActor();
        if (request.Revision == Guid.Empty) throw new InvalidOperationException("Informe a versão do aviso.");
        var query = await RemindersAsync(id, ct, deliveryId);
        var row = await query.SingleOrDefaultAsync(ct)
            ?? throw new KeyNotFoundException("Aviso não encontrado.");
        var previous = row.Delivery;
        var now = clock.GetUtcNow();
        if (previous.Revision != request.Revision ||
            !Describe(row, now, await WorkerAvailableAsync(now, ct)).CanResend)
            throw new DbUpdateConcurrencyException("Reenvio indisponível. Atualize o histórico.");

        // Rotate the previous row in the same transaction as the queue entry and audit log.
        previous.Revision = Guid.NewGuid();
        var queued = new TrialReminderDelivery
        {
            ClinicId = previous.ClinicId, SubscriptionId = id, UserId = previous.UserId,
            TrialEndsAt = previous.TrialEndsAt, DaysBefore = previous.DaysBefore,
            Sequence = previous.Sequence + 1, RequestedBy = actor, NextAttemptAt = now
        };
        db.TrialReminderDeliveries.Add(queued);
        db.AuditLogs.Add(new AuditLog
        {
            ClinicId = previous.ClinicId, UserId = actor, EntityName = nameof(TrialReminderDelivery),
            EntityId = queued.Id, Action = "trial.reminder.resend.requested",
            PayloadJson = JsonSerializer.Serialize(new { subscriptionId = id, previousId = deliveryId, queued.DaysBefore, queued.TrialEndsAt })
        });
        await db.SaveChangesAsync(ct);
        return new(queued.Id);
    }
}
