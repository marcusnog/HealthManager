using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using System.Text.Json;
using HealthManager.Domain;
using Microsoft.EntityFrameworkCore;

namespace HealthManager.Tests.Integration;

public sealed class PatientCreditTests
{
    private static readonly Guid PatientId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
    private static readonly Guid AccountId = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
    private static readonly string Balance = $"/financial/patients/{PatientId}/credit";
    private const string Manual = "/financial/receivables/manual";
    private const string Payments = "/financial/payments";

    private static async Task<Guid> Advance(HttpClient client, decimal amount)
    {
        var response = await client.PostAsJsonAsync(Manual, new { patientId = PatientId, amount, generateCredit = true, paymentMethod = "Pix" });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task PaysConsultationWithAdvanceAndCashWithoutCountingMoneyTwice()
    {
        await using var factory = new ApiTestFactory();
        using var client = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", "ChangeMe123!");
        await factory.WithDbContextAsync(async db =>
        {
            (await db.Receivables.SingleAsync(x => x.Id == AccountId)).ClinicSharePercentage = 70;
            await db.SaveChangesAsync();
        });
        const string period = "/financial/receivables?period=Custom";
        var before = (await client.GetFromJsonAsync<JsonElement>(period)).GetProperty("periodTotals");
        var sourceId = await Advance(client, 60);
        (await client.GetFromJsonAsync<decimal>(Balance)).Should().Be(60);
        var request = new { receivableId = AccountId, patientId = PatientId, amount = 190, creditAmount = 60, paymentMethod = "Cash" };
        (await client.PostAsJsonAsync(Payments, request)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.PostAsJsonAsync(Payments, request)).IsSuccessStatusCode.Should().BeFalse();
        (await client.GetFromJsonAsync<decimal>(Balance)).Should().Be(0);
        var after = (await client.GetFromJsonAsync<JsonElement>(period)).GetProperty("periodTotals");
        after.GetProperty("billed").GetDecimal().Should().Be(before.GetProperty("billed").GetDecimal());
        after.GetProperty("received").GetDecimal().Should().Be(before.GetProperty("received").GetDecimal() + 250m);
        Guid advance = default, application = default;
        await factory.WithDbContextAsync(async db =>
        {
            var rows = await db.Payments.Where(x => x.ReceivableId == AccountId || x.ReceivableId == sourceId).ToListAsync();
            rows.Sum(x => x.Amount).Should().Be(250);
            rows.Sum(x => x.ClinicRevenueAmount).Should().Be(175);
            rows.Sum(x => x.ProfessionalPayableAmount).Should().Be(75);
            advance = rows.Single(x => x.ReceivableId == sourceId).Id;
            application = rows.Single(x => x.CreditSourcePaymentId == advance).Id;
            (await db.Receivables.SingleAsync(x => x.Id == AccountId)).Status.Should().Be(ReceivableStatus.Paid);
        });
        (await client.DeleteAsync($"{Payments}/{advance}")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.DeleteAsync($"{Payments}/{application}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<decimal>(Balance)).Should().Be(60);
        await factory.WithDbContextAsync(async db =>
        {
            var account = await db.Receivables.SingleAsync(x => x.Id == AccountId);
            account.ReceivedAmount.Should().Be(190);
            account.Status.Should().Be(ReceivableStatus.Partial);
        });
    }

    [Fact]
    public async Task AllowsCreditOnlyAcrossAdvancesAndPreservesRemainder()
    {
        await using var factory = new ApiTestFactory();
        using var client = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", "ChangeMe123!");
        await Advance(client, 60);
        await Advance(client, 210);
        var request = new { receivableId = AccountId, patientId = PatientId, amount = 0, creditAmount = 250, paymentMethod = "Pix" };
        (await client.PostAsJsonAsync(Payments, request)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.GetFromJsonAsync<decimal>(Balance)).Should().Be(20);
        await factory.WithDbContextAsync(async db =>
        {
            var rows = await db.Payments.Where(x => x.ReceivableId == AccountId).ToListAsync();
            rows.Sum(x => x.CreditApplied).Should().Be(250);
            rows.Sum(x => x.Amount).Should().Be(0);
            (await db.Receivables.SingleAsync(x => x.Id == AccountId)).Status.Should().Be(ReceivableStatus.Paid);
        });
    }

    [Fact]
    public async Task RejectsWrongPatientInsufficientCreditAndUnauthorizedAccess()
    {
        await using var factory = new ApiTestFactory();
        await factory.SeedSecondClinicPatientAsync();
        using var client = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", "ChangeMe123!");
        using var doctor = await factory.CreateAuthenticatedClientAsync("henrique.lima@clinicaaurora.com", "ChangeMe123!");
        var other = Guid.Parse("99999999-9999-9999-9999-999999999999");
        (await doctor.GetAsync(Balance)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync($"/financial/patients/{other}/credit")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync(Manual, new { amount = 50, generateCredit = true, paymentMethod = "Pix" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await Advance(client, 60);
        var request = new { receivableId = AccountId, patientId = other, amount = 10, creditAmount = 60, paymentMethod = "Pix" };
        (await client.PostAsJsonAsync(Payments, request)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync(Payments, request with { patientId = PatientId, creditAmount = 61 })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await client.PostAsJsonAsync(Payments, request with { patientId = PatientId, amount = 191 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.GetFromJsonAsync<decimal>(Balance)).Should().Be(60);
        (await client.DeleteAsync($"/patients/{PatientId}")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
