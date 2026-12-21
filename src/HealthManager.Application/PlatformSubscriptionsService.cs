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
    string? InvitationStatus,
    DateTimeOffset? SignupCreatedAt = null,
    DateTimeOffset? InvitationSentAt = null,
    DateTimeOffset? InvitationExpiresAt = null);

public sealed record PlatformSubscriptionsSummary(int ActiveCount, int PendingRegistrationCount, int PaymentIssueCount);

public sealed record PlatformSubscriptionsResponse(IReadOnlyList<PlatformSubscriptionItem> Items, int TotalCount, int Page, int PageSize, PlatformSubscriptionsSummary Summary);

public sealed class PlatformSubscriptionsService(IApplicationDbContext db, ITenantProvider tenant)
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
                SignupCreatedAt = (DateTimeOffset?)x.CreatedAt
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
                             SignupCreatedAt = (DateTimeOffset?)null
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
        var now = DateTimeOffset.UtcNow;
        var items = rows.Select(x => new PlatformSubscriptionItem(
            x.Id, x.Stage, x.RecordedAt, x.Plan, x.Cycle, KnownStatus(x.Status), x.ClinicName, MaskEmail(x.Email),
            x.CurrentPeriodEnd, x.CancelAtPeriodEnd,
            x.Stage == "pending" ? InvitationStatus(x.InvitationExpiresAt, x.InvitationSentAt, now) : null,
            x.SignupCreatedAt, x.InvitationSentAt, x.InvitationExpiresAt)).ToList();
        return new(items, totalCount, page, pageSize, summary);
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
