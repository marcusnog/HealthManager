using System.Text.Json;
using HealthManager.Domain;
using Microsoft.EntityFrameworkCore;

namespace HealthManager.Application;

public sealed partial class FinancialService
{
    private IQueryable<Payment> AvailableAdvances(Guid clinicId, Guid patientId) =>
        dbContext.Payments.Where(p => p.ClinicId == clinicId && p.Status == PaymentStatus.Paid && p.CreditRemaining > 0 &&
            p.Receivable!.ClinicId == clinicId && p.Receivable.PatientId == patientId &&
            p.Receivable.AppointmentId == null && p.Receivable.Status == ReceivableStatus.Paid);

    public async Task<decimal> GetPatientCreditAsync(Guid patientId, CancellationToken ct)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        if (!await dbContext.Patients.AnyAsync(p => p.ClinicId == clinicId && p.Id == patientId, ct))
            throw new KeyNotFoundException("Paciente não encontrado.");
        return await AvailableAdvances(clinicId, patientId).SumAsync(p => p.CreditRemaining, ct) ?? 0m;
    }

    // Stage both sides in the same SaveChanges as the cash payment and receivable update.
    private async Task<Payment> ApplyCreditAsync(Receivable account, CreatePaymentRequest request, CancellationToken ct)
    {
        var clinicId = TenantGuard.RequireClinicId(tenantProvider);
        if (request.PatientId is not Guid patientId || account.AppointmentId is not Guid appointmentId ||
            !await dbContext.Appointments.AnyAsync(a => a.Id == appointmentId && a.ClinicId == clinicId &&
                a.PatientId == patientId && a.Patient!.ClinicId == clinicId && a.Status != AppointmentStatus.Cancelled, ct))
            throw new InvalidOperationException("O crédito só pode ser usado em uma consulta aberta do mesmo paciente.");
        if (await dbContext.PaymentIntents.AnyAsync(i => i.ClinicId == clinicId && i.ReceivableId == account.Id &&
                (i.Status == PaymentIntentStatus.Created || i.Status == PaymentIntentStatus.Processing), ct))
            throw new InvalidOperationException("Cancele a cobrança ativa antes de usar o crédito.");

        var advances = await AvailableAdvances(clinicId, patientId).OrderBy(p => p.PaidAt).ThenBy(p => p.Id).ToListAsync(ct);
        var remaining = request.CreditAmount;
        if (advances.Sum(p => p.CreditRemaining) < remaining)
            throw new DbUpdateConcurrencyException("Crédito insuficiente. Confira o saldo atualizado.");

        foreach (var advance in advances)
        {
            var used = Math.Min(remaining, advance.CreditRemaining!.Value);
            advance.CreditRemaining -= used;
            var entry = new Payment
            {
                ClinicId = clinicId, ReceivableId = account.Id, CreditSourcePaymentId = advance.Id,
                CreditApplied = used, Amount = 0, PaymentMethod = advance.PaymentMethod,
                PaidAt = DateTimeOffset.UtcNow, DestinationBank = advance.DestinationBank,
                Notes = "Abatimento de crédito do paciente"
            };
            ApplySplit(entry, account);
            dbContext.Payments.Add(entry);
            AuditCredit(entry, "patient-credit.applied");
            remaining -= used;
            if (remaining == 0) return entry;
        }
        throw new InvalidOperationException("Não foi possível aplicar o crédito.");
    }

    private void AuditCredit(Payment payment, string action) =>
        dbContext.AuditLogs.Add(new AuditLog
        {
            ClinicId = payment.ClinicId, UserId = tenantProvider.UserId, Action = action,
            EntityName = nameof(Payment), EntityId = payment.Id,
            PayloadJson = JsonSerializer.Serialize(new { payment.ReceivableId, payment.CreditSourcePaymentId, payment.CreditApplied, payment.CreditRemaining })
        });
}
