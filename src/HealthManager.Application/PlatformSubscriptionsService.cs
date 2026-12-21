using Microsoft.EntityFrameworkCore;

namespace HealthManager.Application;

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
    string? InvitationStatus);

public sealed record PlatformSubscriptionsResponse(IReadOnlyList<PlatformSubscriptionItem> Items, int TotalCount, int Page, int PageSize);

public sealed class PlatformSubscriptionsService(IApplicationDbContext db, ITenantProvider tenant)
{
    public async Task<PlatformSubscriptionsResponse> ListAsync(string? stage, int page, int pageSize, CancellationToken ct)
    {
        if (!tenant.IsPlatformAdmin) throw new ForbiddenAccessException();
        if (stage is not (null or "pending" or "registered") || page < 1 || pageSize is < 1 or > 100)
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
                x.InvitationSentAt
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
                             InvitationSentAt = (DateTimeOffset?)null
                         };

        var query = stage switch
        {
            "pending" => pending,
            "registered" => registered,
            _ => pending.Concat(registered)
        };
        var totalCount = await query.CountAsync(ct);
        var offset = (long)(page - 1) * pageSize;
        if (offset >= totalCount) return new([], totalCount, page, pageSize);

        var rows = await query.OrderByDescending(x => x.RecordedAt).ThenBy(x => x.Id).ThenBy(x => x.Stage)
            .Skip((int)offset).Take(pageSize).ToListAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var items = rows.Select(x => new PlatformSubscriptionItem(
            x.Id, x.Stage, x.RecordedAt, x.Plan, x.Cycle, KnownStatus(x.Status), x.ClinicName, MaskEmail(x.Email),
            x.CurrentPeriodEnd, x.CancelAtPeriodEnd,
            x.Stage == "pending" ? InvitationStatus(x.InvitationExpiresAt, x.InvitationSentAt, now) : null)).ToList();
        return new(items, totalCount, page, pageSize);
    }

    private static string KnownStatus(string? status) => status is
        "active" or "past_due" or "canceled" or "unpaid" or "incomplete" or "incomplete_expired" or "trialing" or "paused"
        ? status : "unknown";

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
