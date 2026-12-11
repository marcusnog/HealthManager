using HealthManager.Domain;

namespace HealthManager.Application;

public static class FinancialVisibility
{
    private sealed class DoctorAccount
    {
        public Guid UserId { get; init; }
        public Guid ReceivableId { get; init; }
    }

    private static IQueryable<DoctorAccount> DoctorAccounts(IApplicationDbContext db, Guid clinicId)
    {
        var doctors = db.Doctors.Where(d => d.ClinicId == clinicId && d.IsActive && d.Email != null && d.Email.Trim() != "");
        var users = db.Users.Where(u => u.ClinicId == clinicId && u.Role == UserRole.Doctor && u.IsActive);
        return from doctor in doctors
               join user in users on doctor.Email!.Trim().ToLower() equals user.Email.Trim().ToLower()
               where !doctors.Any(other => other.Id != doctor.Id && other.Email!.Trim().ToLower() == doctor.Email!.Trim().ToLower())
               join account in db.Receivables.Where(r => r.ClinicId == clinicId)
                   on (Guid?)doctor.Id equals (account.ProfessionalId ?? (account.Appointment != null ? account.Appointment.DoctorId : (Guid?)null))
               select new DoctorAccount { UserId = user.Id, ReceivableId = account.Id };
    }

    private static IQueryable<Guid> OwnAccounts(IApplicationDbContext db, ITenantProvider tenant)
        => DoctorAccounts(db, TenantGuard.RequireClinicId(tenant)).Where(a => a.UserId == tenant.UserId).Select(a => a.ReceivableId);

    internal static IQueryable<Receivable> VisibleReceivables(this IApplicationDbContext db, ITenantProvider tenant)
    {
        var accounts = db.Receivables.Where(r => r.ClinicId == tenant.ClinicId && r.DeletedAt == null);
        if (tenant.Role != UserRole.Doctor) return accounts;
        var own = OwnAccounts(db, tenant);
        return accounts.Where(r => own.Contains(r.Id));
    }

    internal static IQueryable<Payment> VisiblePayments(this IApplicationDbContext db, ITenantProvider tenant)
    {
        var payments = db.Payments.Where(p => p.ClinicId == tenant.ClinicId && p.DeletedAt == null);
        if (tenant.Role != UserRole.Doctor) return payments;
        var own = OwnAccounts(db, tenant);
        return payments.Where(p => own.Contains(p.ReceivableId));
    }

    internal static IQueryable<PaymentIntent> VisibleIntents(this IApplicationDbContext db, ITenantProvider tenant)
    {
        var intents = db.PaymentIntents.Where(p => p.ClinicId == tenant.ClinicId);
        if (tenant.Role != UserRole.Doctor) return intents;
        var own = OwnAccounts(db, tenant);
        return intents.Where(p => own.Contains(p.ReceivableId));
    }

    public static IQueryable<User> PaymentNotificationUsers(this IApplicationDbContext db, Guid clinicId, Guid receivableId)
    {
        var owners = DoctorAccounts(db, clinicId).Where(a => a.ReceivableId == receivableId).Select(a => a.UserId);
        return db.Users.Where(u => u.ClinicId == clinicId && u.IsActive && u.DeletedAt == null &&
            (u.Role != UserRole.Doctor || owners.Contains(u.Id)));
    }
}
