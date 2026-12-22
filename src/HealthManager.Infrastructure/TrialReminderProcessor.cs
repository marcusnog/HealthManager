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
        if (!options.Configured) return 0;

        var sent = 0;
        foreach (var days in TrialReminderSchedule.Windows)
        {
            var now = clock.GetUtcNow();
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
            var manual = await (from d in db.TrialReminderDeliveries.IgnoreQueryFilters()
                                join r in Eligible(clock.GetUtcNow(), days) on d.SubscriptionId equals r.SubscriptionId
                                where d.DeletedAt == null && d.Sequence > 0 && d.RequestedBy != null && d.Attempts == 0 &&
                                      d.SentAt == null && d.NextAttemptAt <= now && d.DaysBefore == days &&
                                      d.ClinicId == r.ClinicId && d.UserId == r.UserId && d.TrialEndsAt == r.End
                                orderby d.CreatedAt, d.Id
                                select new { Delivery = d, Recipient = r }).Take(BatchSize).ToListAsync(ct);
            foreach (var item in manual)
            {
                ct.ThrowIfCancellationRequested();
                if (await ClaimAndSendAsync(item.Delivery, item.Recipient, days, ct)) sent++;
            }
        }
        return sent;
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
        if (email is null) return false;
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
