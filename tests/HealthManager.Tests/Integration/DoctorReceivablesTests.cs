using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using HealthManager.Application;
using HealthManager.Domain;
using Microsoft.EntityFrameworkCore;

namespace HealthManager.Tests.Integration;

public sealed class DoctorReceivablesTests
{
    private sealed record Account(Guid Id);
    private sealed record Page(List<Account> Items, int Total, ReceivablePeriodTotals? PeriodTotals);

    [Fact]
    public async Task Period_totals_scope_billing_balance_and_cash_before_table_filters()
    {
        await using var factory = new ApiTestFactory();
        using var doctor = await factory.CreateAuthenticatedClientAsync("henrique.lima@clinicaaurora.com", "ChangeMe123!");
        using var admin = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", "ChangeMe123!");
        var start = new DateTimeOffset(2031, 7, 1, 3, 0, 0, TimeSpan.Zero); // midnight in São Paulo
        var end = start.AddMonths(1);
        var foreignIntentId = Guid.NewGuid();
        var foreignAccountId = Guid.NewGuid();
        var futureAccountId = Guid.NewGuid();
        await factory.WithDbContextAsync(async db =>
        {
            var own = await db.Receivables.SingleAsync(r => r.AppointmentId != null);
            var visit = await db.Appointments.SingleAsync(a => a.Id == own.AppointmentId);
            var other = new Doctor { ClinicId = own.ClinicId, Name = "Outro médico", Crm = "CRM-2", Email = "outro@teste.local" };
            db.Doctors.Add(other);
            var otherVisit = new Appointment { ClinicId = own.ClinicId, DoctorId = other.Id, PatientId = visit.PatientId,
                AppointmentTypeId = visit.AppointmentTypeId, StartAt = start, EndAt = start.AddHours(1) };
            db.Appointments.Add(otherVisit);
            own.ProfessionalId = null; // legacy appointment link
            own.DueDate = start;
            own.ReceivedAmount = 70;
            own.Status = ReceivableStatus.Partial;
            db.Receivables.AddRange(
                new Receivable { ClinicId = own.ClinicId, ProfessionalId = visit.DoctorId, DueDate = end.AddSeconds(-1), OriginalAmount = 100 },
                new Receivable { Id = futureAccountId, ClinicId = own.ClinicId, ProfessionalId = visit.DoctorId, DueDate = end,
                    OriginalAmount = 600, ReceivedAmount = 100, Status = ReceivableStatus.Partial },
                new Receivable { ClinicId = own.ClinicId, ProfessionalId = visit.DoctorId, DueDate = start, OriginalAmount = 800, Status = ReceivableStatus.Cancelled },
                new Receivable { ClinicId = own.ClinicId, DueDate = start, OriginalAmount = 900 },
                new Receivable { Id = foreignAccountId, ClinicId = own.ClinicId, AppointmentId = otherVisit.Id, ProfessionalId = other.Id,
                    DueDate = start, OriginalAmount = 1000, ReceivedAmount = 500, Status = ReceivableStatus.Partial });
            db.Payments.AddRange(
                new Payment { ClinicId = own.ClinicId, ReceivableId = own.Id, Amount = 20, ProfessionalPayableAmount = 12, PaidAt = start.AddSeconds(-1) },
                new Payment { ClinicId = own.ClinicId, ReceivableId = own.Id, Amount = 50, ProfessionalPayableAmount = 30, PaidAt = end.AddSeconds(-1) },
                new Payment { ClinicId = own.ClinicId, ReceivableId = futureAccountId, Amount = 100, ProfessionalPayableAmount = 60, PaidAt = start },
                new Payment { ClinicId = own.ClinicId, ReceivableId = foreignAccountId, Amount = 500, ProfessionalPayableAmount = 300, PaidAt = start },
                new Payment { ClinicId = own.ClinicId, ReceivableId = own.Id, Amount = 40, ProfessionalPayableAmount = 24, PaidAt = start, Status = PaymentStatus.Refunded },
                new Payment { ClinicId = own.ClinicId, ReceivableId = own.Id, Amount = 30, ProfessionalPayableAmount = 18, PaidAt = start, DeletedAt = start });
            db.PaymentIntents.Add(new PaymentIntent { Id = foreignIntentId, ClinicId = own.ClinicId, ReceivableId = foreignAccountId,
                Amount = 10, IdempotencyKey = "other-doctor-intent" });
            await db.SaveChangesAsync();
        });

        const string dates = "dateFrom=2031-07-01&dateTo=2031-07-31";
        var list = await doctor.GetFromJsonAsync<Page>($"/financial/receivables?period=Custom&{dates}&pageSize=1");
        list!.Total.Should().Be(3);
        list.Items.Should().ContainSingle();
        list.PeriodTotals.Should().Be(new ReceivablePeriodTotals(new(2031, 7, 1), new(2031, 7, 31), 350, 150, 280, 70, 90));
        var filtered = await doctor.GetFromJsonAsync<Page>($"/financial/receivables?period=Custom&{dates}&status=Paid");
        filtered!.Total.Should().Be(0);
        filtered.PeriodTotals.Should().Be(list.PeriodTotals);
        (await admin.GetFromJsonAsync<Page>($"/financial/receivables?period=Custom&{dates}"))!.Total.Should().Be(5);
        (await doctor.GetFromJsonAsync<Page>($"/financial/payments?{dates}"))!.Total.Should().Be(3);
        (await doctor.GetFromJsonAsync<Page>($"/financial/payments?receivableId={foreignAccountId}"))!.Total.Should().Be(0);
        (await doctor.GetFromJsonAsync<Page>("/payment-intents"))!.Total.Should().Be(0);
        (await doctor.GetAsync($"/checkout/{foreignIntentId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await doctor.PostAsJsonAsync("/payment-intents", new { receivableId = foreignAccountId, amount = 1, idempotencyKey = "test-key" }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await doctor.PostAsJsonAsync("/payment-intents", new { receivableId = "ffffffff-ffff-ffff-ffff-ffffffffffff", amount = 1, idempotencyKey = "other-doctor-intent" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Current_month_and_existing_summaries_include_only_the_doctors_money()
    {
        await using var factory = new ApiTestFactory();
        using var doctor = await factory.CreateAuthenticatedClientAsync("henrique.lima@clinicaaurora.com", "ChangeMe123!");
        var now = DateTimeOffset.UtcNow;
        var today = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(now, "America/Sao_Paulo");
        var first = new DateOnly(today.Year, today.Month, 1);
        await factory.WithDbContextAsync(async db =>
        {
            var own = await db.Receivables.SingleAsync(r => r.AppointmentId != null);
            own.DueDate = now;
            own.Status = ReceivableStatus.Partial;
            own.ReceivedAmount = 30;
            var manual = new Receivable { ClinicId = own.ClinicId, OriginalAmount = 500, ReceivedAmount = 500, DueDate = now, Status = ReceivableStatus.Paid };
            db.Receivables.Add(manual);
            db.Payments.AddRange(
                new Payment { ClinicId = own.ClinicId, ReceivableId = own.Id, PaidAt = now, Amount = 20, ClinicRevenueAmount = 13, ProfessionalPayableAmount = 7 },
                new Payment { ClinicId = own.ClinicId, ReceivableId = own.Id, PaidAt = now, Amount = 10, ClinicRevenueAmount = 7, ProfessionalPayableAmount = 3, ProfessionalPaidAt = now },
                new Payment { ClinicId = own.ClinicId, ReceivableId = manual.Id, PaidAt = now, Amount = 500, ClinicRevenueAmount = 500 });
            db.Expenses.Add(new Expense { ClinicId = own.ClinicId, Amount = 90, PaidAt = now, Status = ExpenseStatus.Paid,
                CategoryId = await db.ExpenseCategories.Select(c => c.Id).FirstAsync() });
            await db.SaveChangesAsync();
        });
        var month = await doctor.GetFromJsonAsync<Page>("/financial/receivables?period=CurrentMonth");
        month!.PeriodTotals.Should().Be(new ReceivablePeriodTotals(first, first.AddMonths(1).AddDays(-1), 250, 30, 220, 30, 7));
        var summary = await doctor.GetFromJsonAsync<FinancialSummaryResponse>("/financial/summary");
        summary.Should().Be(new FinancialSummaryResponse(20, 0, 20, 30, 7, 0));
        var dashboard = await doctor.GetFromJsonAsync<DashboardSummaryResponse>($"/dashboard/summary?doctorId={Guid.NewGuid()}");
        dashboard!.MonthlyRevenue.Should().Be(30);
        dashboard.MonthlyExpenses.Should().Be(0);
        dashboard.MonthlyBalance.Should().Be(30);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Missing_or_ambiguous_doctor_link_exposes_no_financial_data(bool duplicate)
    {
        await using var factory = new ApiTestFactory();
        using var doctor = await factory.CreateAuthenticatedClientAsync("henrique.lima@clinicaaurora.com", "ChangeMe123!");
        await factory.WithDbContextAsync(async db =>
        {
            var profile = await db.Doctors.SingleAsync();
            if (duplicate) db.Doctors.Add(new Doctor { ClinicId = profile.ClinicId, Email = profile.Email!.ToUpperInvariant(), Crm = "CRM-2" });
            else profile.IsActive = false;
            await db.SaveChangesAsync();
        });
        var all = await doctor.GetFromJsonAsync<Page>("/financial/receivables?period=Custom");
        all!.Total.Should().Be(0);
        all.PeriodTotals.Should().Be(new ReceivablePeriodTotals(null, null, 0, 0, 0, 0, 0));
    }
}
