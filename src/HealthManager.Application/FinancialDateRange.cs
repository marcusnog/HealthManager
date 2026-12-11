using Microsoft.EntityFrameworkCore;

namespace HealthManager.Application;

internal sealed record FinancialDateRange(DateOnly? DateFrom, DateOnly? DateTo, DateTimeOffset? Start, DateTimeOffset? End)
{
    internal static async Task<FinancialDateRange> CreateAsync(IApplicationDbContext db, Guid clinicId,
        DateOnly? from, DateOnly? to, bool currentMonth, bool useClinicTime, CancellationToken ct)
    {
        var zone = TimeZoneInfo.Utc;
        if (useClinicTime && (currentMonth || from.HasValue || to.HasValue))
        {
            var timezone = await db.Clinics.Where(c => c.Id == clinicId).Select(c => c.Timezone).SingleAsync(ct);
            zone = AppHelpers.ResolveTimeZone(timezone);
        }
        if (currentMonth)
        {
            var now = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone);
            from = new DateOnly(now.Year, now.Month, 1);
            to = from.Value.AddMonths(1).AddDays(-1);
        }
        return new(from, to,
            from.HasValue ? ReportDates.Utc(from.Value, TimeOnly.MinValue, zone) : null,
            to.HasValue && to != DateOnly.MaxValue ? ReportDates.Utc(to.Value.AddDays(1), TimeOnly.MinValue, zone) : null);
    }

    internal IQueryable<Domain.Payment> ByPaymentDate(IQueryable<Domain.Payment> payments)
    {
        if (Start.HasValue) payments = payments.Where(p => p.PaidAt >= Start.Value);
        if (End.HasValue) payments = payments.Where(p => p.PaidAt < End.Value);
        return payments;
    }
}
