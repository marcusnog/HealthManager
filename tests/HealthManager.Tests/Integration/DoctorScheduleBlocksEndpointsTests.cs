using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using HealthManager.Domain;

namespace HealthManager.Tests.Integration;

public sealed class DoctorScheduleBlocksEndpointsTests
{
    private const string DoctorId = "cccccccc-cccc-cccc-cccc-cccccccccccc";
    private static readonly Guid SeedClinicId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static DateTimeOffset Day => new(DateTimeOffset.UtcNow.Date.AddDays(14).AddHours(13), TimeSpan.Zero);

    private static object Appointment(DateTimeOffset startAt) => new
    {
        patientId = "dddddddd-dddd-dddd-dddd-dddddddddddd",
        doctorId = DoctorId,
        startAt,
        durationMinutes = 30,
        appointmentTypeId = "a7000001-0000-0000-0000-000000000001",
        amount = 0
    };

    [Fact]
    public async Task PersonalCommitment_ShouldAllowBookingAndRemainInAgenda()
    {
        await using var factory = new ApiTestFactory();
        using var client = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", "ChangeMe123!");

        var created = await client.PostAsJsonAsync("/doctor-schedule-blocks", new
        {
            doctorId = DoctorId,
            startAt = Day.ToOffset(TimeSpan.FromHours(-3)).AddHours(-1), // non-UTC offset must be accepted
            endAt = Day.ToOffset(TimeSpan.FromHours(-3)).AddHours(3),
            reason = "Cirurgia"
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var block = (await created.Content.ReadFromJsonAsync<BlockHttpResponse>())!;
        block.ConflictingAppointments.Should().Be(0);
        block.Reason.Should().Be("Cirurgia");

        var day = DateOnly.FromDateTime(Day.UtcDateTime);
        var list = await client.GetFromJsonAsync<PagedBlocks>($"/doctor-schedule-blocks?doctorId={DoctorId}&from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}");
        list!.Items.Should().ContainSingle().Which.Id.Should().Be(block.Id);

        var booking = await client.PostAsJsonAsync("/appointments", Appointment(Day.AddMinutes(30)));
        booking.StatusCode.Should().Be(HttpStatusCode.Created, await booking.Content.ReadAsStringAsync());
        (await client.GetFromJsonAsync<PagedBlocks>($"/doctor-schedule-blocks?doctorId={DoctorId}&from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}"))!.Items.Should().ContainSingle().Which.Id.Should().Be(block.Id);

        (await client.DeleteAsync($"/doctor-schedule-blocks/{block.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await client.PostAsJsonAsync("/appointments", Appointment(Day.AddMinutes(30)))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/appointments", Appointment(Day.AddHours(1)))).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Doctor_ShouldManageOnlyOwnCommitments()
    {
        await using var factory = new ApiTestFactory();
        var otherDoctorId = Guid.NewGuid();
        await factory.WithDbContextAsync(async db =>
        {
            db.Doctors.Add(new Doctor { Id = otherDoctorId, ClinicId = SeedClinicId, Name = "Dra. Outra", Crm = "999999", Email = "outra@clinicaaurora.com" });
            await db.SaveChangesAsync();
        });
        using var client = await factory.CreateAuthenticatedClientAsync("henrique.lima@clinicaaurora.com", "ChangeMe123!");

        var own = await client.PostAsJsonAsync("/doctor-schedule-blocks", new { doctorId = DoctorId, startAt = Day, endAt = Day.AddHours(2), reason = "Reuniao" });
        own.StatusCode.Should().Be(HttpStatusCode.Created, await own.Content.ReadAsStringAsync());

        var other = await client.PostAsJsonAsync("/doctor-schedule-blocks", new { doctorId = otherDoctorId, startAt = Day, endAt = Day.AddHours(2) });
        other.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Create_ShouldRejectInvalidIntervalAndUnknownDoctor()
    {
        await using var factory = new ApiTestFactory();
        using var client = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", "ChangeMe123!");

        (await client.PostAsJsonAsync("/doctor-schedule-blocks", new { doctorId = DoctorId, startAt = Day.AddHours(2), endAt = Day }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/doctor-schedule-blocks", new { doctorId = Guid.NewGuid(), startAt = Day, endAt = Day.AddHours(2) }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Endpoints_ShouldRequireAuthentication()
    {
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();

        (await client.GetAsync("/doctor-schedule-blocks")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private sealed record BlockHttpResponse(Guid Id, Guid DoctorId, string DoctorName, DateTimeOffset StartAt, DateTimeOffset EndAt, string? Reason, int? ConflictingAppointments);
    private sealed record PagedBlocks(List<BlockHttpResponse> Items, int Page, int PageSize, int Total);
}
