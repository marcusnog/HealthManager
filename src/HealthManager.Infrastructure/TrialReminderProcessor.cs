using HealthManager.Application;
using HealthManager.Domain;
using HealthManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace HealthManager.Infrastructure;

public sealed class TrialReminderProcessor(
    AppDbContext db, IHttpContextAccessor http, TimeProvider clock,
    TrialReminderOptions options, ITrialReminderMailer mailer, ILogger<TrialReminderProcessor> logger)
{
    private const int MaxAttempts = TrialReminderDelivery.MaxAutomaticAttempts;
    private const int BatchSize = 25;

    // This query is worker-only. Join administrators to their own clinic explicitly.
    private IQueryable<Recipient> Eligible(DateTimeOffset now, int days)
    {
        var until = now.AddDays(days);
        var after = until.AddDays(-1);
        return from trial in db.ClinicSubscriptions.IgnoreQueryFilters().LocalTrials()
               join clinic in db.Clinics on trial.ClinicId equals (Guid?)clinic.Id
               join admin in db.Users on trial.ClinicId equals admin.ClinicId
               where trial.Status == "trialing" && trial.CurrentPeriodEnd > after && trial.CurrentPeriodEnd <= until
                   && clinic.Status == ClinicStatus.Active && clinic.DeletedAt == null
                   && admin.DeletedAt == null && admin.IsActive && admin.Role == UserRole.Admin && admin.Email != ""
               select new Recipient
               {
                   ClinicId = clinic.Id, SubscriptionId = trial.Id, UserId = admin.Id,
                   End = trial.CurrentPeriodEnd!.Value, Email = admin.Email
               };
    }

    public async Task<int> ProcessAsync(CancellationToken ct)
    {
        if (http.HttpContext is not null)
            throw new InvalidOperationException("Trial reminders cannot run in a request.");
        await PublishAvailabilityAsync(ct);
        var sent = 0;
        foreach (var days in TrialReminderSchedule.Windows)
        {
            var now = clock.GetUtcNow();
            await DiscardIneligibleManualAsync(now, days, ct);
            if (!options.Configured) continue;

            var batch = await Eligible(now, days)
                .Where(r => !db.TrialReminderDeliveries.IgnoreQueryFilters().Any(d =>
                    d.Sequence == 0 && d.SubscriptionId == r.SubscriptionId && d.TrialEndsAt == r.End &&
                    d.UserId == r.UserId && d.DaysBefore == days &&
                    (d.DeletedAt != null || d.SentAt != null || d.Attempts >= MaxAttempts || d.NextAttemptAt > now)))
                .OrderBy(r => r.End).ThenBy(r => r.UserId).Take(BatchSize).ToListAsync(ct);
            foreach (var recipient in batch)
            {
                ct.ThrowIfCancellationRequested();
                if (await DeliverAsync(recipient, days, ct)) sent++;
            }
            // Each confirmed resend has its own row. A manual request is claimed only once.
            now = clock.GetUtcNow();
            var eligible = Eligible(now, days);
            var manual = await PendingManual(days)
                .Where(d => d.NextAttemptAt <= now && eligible.Any(r => r.SubscriptionId == d.SubscriptionId &&
                    r.ClinicId == d.ClinicId && r.UserId == d.UserId && r.End == d.TrialEndsAt))
                .OrderBy(d => d.CreatedAt).ThenBy(d => d.Id).Take(BatchSize).ToListAsync(ct);
            foreach (var delivery in manual)
            {
                ct.ThrowIfCancellationRequested();
                var recipient = await FindRecipientAsync(delivery, ct);
                if (recipient is null)
                    await SkipManualAsync(delivery, ct);
                else if (await ClaimAndSendAsync(delivery, recipient, days, ct))
                    sent++;
            }
        }
        return sent;
    }

    private async Task PublishAvailabilityAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        DateTimeOffset? until = options.Configured ? now.Add(TrialReminderWorkerAvailability.Validity) : null;
        if (db.Database.IsNpgsql())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "TrialReminderWorkerAvailabilities" ("Id", "CheckedAt", "AvailableUntil")
                VALUES ({TrialReminderWorkerAvailability.SingletonId}, {now}, {until})
                ON CONFLICT ("Id") DO UPDATE
                SET "CheckedAt" = EXCLUDED."CheckedAt", "AvailableUntil" = EXCLUDED."AvailableUntil"
                """, ct);
            return;
        }

        var signal = await db.TrialReminderWorkerAvailabilities.FindAsync(
            [TrialReminderWorkerAvailability.SingletonId], ct);
        if (signal is null)
        {
            signal = new TrialReminderWorkerAvailability();
            db.TrialReminderWorkerAvailabilities.Add(signal);
        }
        signal.CheckedAt = now;
        signal.AvailableUntil = until;
        await db.SaveChangesAsync(ct);
    }

    private IQueryable<TrialReminderDelivery> PendingManual(int days) =>
        db.TrialReminderDeliveries.IgnoreQueryFilters()
            .Where(d => d.DeletedAt == null && d.Sequence > 0 && d.RequestedBy != null &&
                d.Attempts == 0 && d.SentAt == null && d.SkippedAt == null && d.DaysBefore == days);

    private async Task DiscardIneligibleManualAsync(DateTimeOffset now, int days, CancellationToken ct)
    {
        // Independent of the send batch so eligible queued rows cannot delay obsolete work.
        var eligible = Eligible(now, days);
        var obsolete = await PendingManual(days)
            .Where(d => !eligible.Any(r => r.SubscriptionId == d.SubscriptionId &&
                r.ClinicId == d.ClinicId && r.UserId == d.UserId && r.End == d.TrialEndsAt))
            .OrderBy(d => d.CreatedAt).ThenBy(d => d.Id).Take(BatchSize).ToListAsync(ct);
        foreach (var delivery in obsolete)
        {
            ct.ThrowIfCancellationRequested();
            await SkipManualAsync(delivery, ct);
        }
    }

    private Task<Recipient?> FindRecipientAsync(TrialReminderDelivery delivery, CancellationToken ct) =>
        Eligible(clock.GetUtcNow(), delivery.DaysBefore)
            .SingleOrDefaultAsync(r => r.SubscriptionId == delivery.SubscriptionId &&
                r.ClinicId == delivery.ClinicId && r.UserId == delivery.UserId && r.End == delivery.TrialEndsAt, ct);

    private async Task SkipManualAsync(TrialReminderDelivery delivery, CancellationToken ct)
    {
        delivery.SkippedAt = clock.GetUtcNow();
        delivery.NextAttemptAt = delivery.TrialEndsAt;
        delivery.Attempts = 0;
        delivery.LastAttemptAt = null;
        delivery.Revision = Guid.NewGuid();
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.Entry(delivery).State = EntityState.Detached;
        }
    }

    private async Task<bool> DeliverAsync(Recipient recipient, int days, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var delivery = await db.TrialReminderDeliveries.IgnoreQueryFilters().SingleOrDefaultAsync(d =>
            d.Sequence == 0 && d.SubscriptionId == recipient.SubscriptionId && d.UserId == recipient.UserId &&
            d.TrialEndsAt == recipient.End && d.DaysBefore == days, ct);
        if (delivery is null)
        {
            delivery = new TrialReminderDelivery
            {
                SubscriptionId = recipient.SubscriptionId, ClinicId = recipient.ClinicId,
                UserId = recipient.UserId, TrialEndsAt = recipient.End, DaysBefore = days
            };
            db.TrialReminderDeliveries.Add(delivery);
        }
        else if (delivery.DeletedAt != null || delivery.SentAt != null || delivery.NextAttemptAt > now ||
                 delivery.Attempts >= MaxAttempts) return false;

        return await ClaimAndSendAsync(delivery, recipient, days, ct);
    }

    private async Task<bool> ClaimAndSendAsync(TrialReminderDelivery delivery, Recipient recipient, int days, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        delivery.LastAttemptAt = now;
        delivery.FailedAt = null;
        delivery.Attempts++;
        delivery.NextAttemptAt = now.AddMinutes(5);
        delivery.Revision = Guid.NewGuid();
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException ||
            ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.Entry(delivery).State = EntityState.Detached;
            return false;
        }

        // Discard stale work after extensions, account changes and transitions to the next window.
        var email = await Eligible(clock.GetUtcNow(), days)
            .Where(r => r.SubscriptionId == recipient.SubscriptionId && r.ClinicId == recipient.ClinicId &&
                r.UserId == recipient.UserId && r.End == recipient.End)
            .Select(r => r.Email).SingleOrDefaultAsync(ct);
        if (email is null)
        {
            if (delivery.Sequence > 0)
                await SkipManualAsync(delivery, ct);
            return false;
        }
        try
        {
            await mailer.SendAsync(email, recipient.End, days, ct);
            delivery.SentAt = clock.GetUtcNow();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            delivery.FailedAt = clock.GetUtcNow();
            delivery.NextAttemptAt = delivery.FailedAt.Value.AddMinutes(15);
            logger.LogWarning("Trial reminder attempt {Attempt} of {Limit} failed ({ErrorType}).",
                delivery.Attempts, delivery.Sequence == 0 ? MaxAttempts : 1, ex.GetType().Name);
        }
        delivery.Revision = Guid.NewGuid();
        await db.SaveChangesAsync(CancellationToken.None);
        return delivery.SentAt.HasValue;
    }

    private sealed class Recipient
    {
        public Guid ClinicId { get; init; }
        public Guid SubscriptionId { get; init; }
        public Guid UserId { get; init; }
        public DateTimeOffset End { get; init; }
        public required string Email { get; init; }
    }
}
