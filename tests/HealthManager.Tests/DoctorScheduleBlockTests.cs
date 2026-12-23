using FluentAssertions;
using HealthManager.Application;
using HealthManager.Domain;
using HealthManager.Infrastructure;
using HealthManager.Infrastructure.Persistence;
using static HealthManager.Tests.TestHelpers;

namespace HealthManager.Tests;

public sealed class DoctorScheduleBlockTests
{
    private sealed class Fixture
    {
        public Guid ClinicId { get; } = Guid.NewGuid();
        public Guid DoctorId { get; } = Guid.NewGuid();
        public Guid OtherDoctorId { get; } = Guid.NewGuid();
        public Guid PatientId { get; } = Guid.NewGuid();
        public Guid PatientB { get; } = Guid.NewGuid();
        public Guid TypeId { get; } = Guid.NewGuid();
        // 13:00 UTC = 10:00 America/Sao_Paulo, inside the 08:00-18:00 default window.
        public DateTimeOffset Start { get; } = new DateTimeOffset(DateTimeOffset.UtcNow.Date.AddDays(10).AddHours(13), TimeSpan.Zero);
        public AppDbContext Db { get; } = CreateDbContext();

        public static async Task<Fixture> CreateAsync()
        {
            var f = new Fixture();
            f.Db.Clinics.Add(new Clinic { Id = f.ClinicId, Name = "Clinica A", Slug = "clinica-a", Timezone = "America/Sao_Paulo" });
            f.Db.Doctors.AddRange(
                new Doctor { Id = f.DoctorId, ClinicId = f.ClinicId, Name = "Dr. A", Crm = "123", Email = "dra@clinica.test" },
                new Doctor { Id = f.OtherDoctorId, ClinicId = f.ClinicId, Name = "Dr. B", Crm = "456", Email = "drb@clinica.test" });
            f.Db.Patients.AddRange(
                new Patient { Id = f.PatientId, ClinicId = f.ClinicId, Name = "Paciente A", Cpf = "11111111111", Phone = "11999999999" },
                new Patient { Id = f.PatientB, ClinicId = f.ClinicId, Name = "Paciente B", Cpf = "22222222222", Phone = "11888888888" });
            f.Db.AppointmentTypes.Add(new AppointmentType { Id = f.TypeId, ClinicId = f.ClinicId, Name = "Consulta" });
            await f.Db.SaveChangesAsync();
            return f;
        }

        public DoctorScheduleBlockService Blocks(UserRole role = UserRole.Admin, FakeTenantProvider? tenant = null)
            => new(Db, tenant ?? new FakeTenantProvider(ClinicId, role));

        public AppointmentService Appointments()
            => new(Db, new FakeTenantProvider(ClinicId), new OutboxService(Db),
                new WhatsAppMessagingService(Db, new FakeMetaCloudApiClient(), new OutboxService(Db)));

        public CreateAppointmentRequest NewAppointment(Guid doctorId, DateTimeOffset startAt, Guid? patientId = null, int minutes = 30)
            => new(patientId ?? PatientId, doctorId, startAt, minutes, null, TypeId, 0);
    }

    [Fact]
    public async Task CreateAsync_ShouldNormalizeOffsetToUtcAndCountActiveConflicts()
    {
        var f = await Fixture.CreateAsync();
        var active = await f.Appointments().CreateAsync(f.NewAppointment(f.DoctorId, f.Start), CancellationToken.None);
        var cancelled = await f.Appointments().CreateAsync(f.NewAppointment(f.DoctorId, f.Start.AddHours(1), f.PatientB), CancellationToken.None);
        await f.Appointments().UpdateStatusAsync(cancelled.Id, new UpdateAppointmentStatusRequest(AppointmentStatus.Cancelled), CancellationToken.None);

        var local = f.Start.ToOffset(TimeSpan.FromHours(-3));
        var response = await f.Blocks().CreateAsync(
            new CreateScheduleBlockRequest(f.DoctorId, local.AddHours(-1), local.AddHours(3), "  Congresso  "), CancellationToken.None);

        response.StartAt.Offset.Should().Be(TimeSpan.Zero);
        response.StartAt.Should().Be(f.Start.AddHours(-1));
        response.Reason.Should().Be("Congresso");
        response.ConflictingAppointments.Should().Be(1);
        f.Db.Appointments.Single(x => x.Id == active.Id).Status.Should().Be(AppointmentStatus.Scheduled);
        f.Db.Appointments.Single(x => x.Id == cancelled.Id).Status.Should().Be(AppointmentStatus.Cancelled);
    }

    [Theory]
    [InlineData(-1, "posterior")]
    [InlineData(93, "92 dias")]
    public async Task CreateAsync_ShouldRejectInvalidIntervals(int days, string message)
    {
        var f = await Fixture.CreateAsync();
        var end = days < 0 ? f.Start.AddHours(-1) : f.Start.AddDays(days);

        var action = async () => await f.Blocks().CreateAsync(new CreateScheduleBlockRequest(f.DoctorId, f.Start, end), CancellationToken.None);

        await action.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{message}*");
    }

    [Fact]
    public async Task CreateAsync_ShouldRejectPastDuplicateAndForeignDoctor()
    {
        var f = await Fixture.CreateAsync();
        var service = f.Blocks();

        var past = async () => await service.CreateAsync(
            new CreateScheduleBlockRequest(f.DoctorId, DateTimeOffset.UtcNow.AddDays(-3), DateTimeOffset.UtcNow.AddDays(-2)), CancellationToken.None);
        await past.Should().ThrowAsync<InvalidOperationException>().WithMessage("*futuro*");

        await service.CreateAsync(new CreateScheduleBlockRequest(f.DoctorId, f.Start, f.Start.AddHours(2)), CancellationToken.None);
        var duplicate = async () => await service.CreateAsync(new CreateScheduleBlockRequest(f.DoctorId, f.Start, f.Start.AddHours(2)), CancellationToken.None);
        await duplicate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*identico*");

        // Overlapping but not identical is allowed.
        await service.CreateAsync(new CreateScheduleBlockRequest(f.DoctorId, f.Start.AddHours(1), f.Start.AddHours(5)), CancellationToken.None);

        var foreign = async () => await service.CreateAsync(
            new CreateScheduleBlockRequest(Guid.NewGuid(), f.Start, f.Start.AddHours(2)), CancellationToken.None);
        await foreign.Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task AppointmentCreate_ShouldAllowCommitmentOverlapAndPreservePatientConflict()
    {
        var f = await Fixture.CreateAsync();
        await f.Blocks().CreateAsync(new CreateScheduleBlockRequest(f.DoctorId, f.Start, f.Start.AddHours(2)), CancellationToken.None);
        var appointments = f.Appointments();

        var inside = await appointments.CreateAsync(f.NewAppointment(f.DoctorId, f.Start.AddMinutes(30)), CancellationToken.None);
        inside.Status.Should().Be(AppointmentStatus.Scheduled);

        var straddling = await appointments.CreateAsync(f.NewAppointment(f.DoctorId, f.Start.AddMinutes(-15), f.PatientB), CancellationToken.None);
        straddling.Status.Should().Be(AppointmentStatus.Scheduled);

        await appointments.CreateAsync(f.NewAppointment(f.DoctorId, f.Start.AddMinutes(-30)), CancellationToken.None);
        await appointments.CreateAsync(f.NewAppointment(f.DoctorId, f.Start.AddHours(2), f.PatientB), CancellationToken.None);
        await appointments.CreateAsync(f.NewAppointment(f.OtherDoctorId, f.Start.AddMinutes(30)), CancellationToken.None);
        var duplicate = async () => await appointments.CreateAsync(f.NewAppointment(f.DoctorId, f.Start.AddMinutes(30)), CancellationToken.None);
        await duplicate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Conflito de horario*");
        f.Db.DoctorScheduleBlocks.Count().Should().Be(1);
    }

    [Fact]
    public async Task AppointmentCreateGroup_ShouldAllowCommitmentOverlap()
    {
        var f = await Fixture.CreateAsync();
        await f.Blocks().CreateAsync(new CreateScheduleBlockRequest(f.DoctorId, f.Start, f.Start.AddHours(2)), CancellationToken.None);

        var group = await f.Appointments().CreateGroupAsync(
            new CreateGroupAppointmentRequest([f.PatientId, f.PatientB], f.DoctorId, f.Start.AddMinutes(30), 30, null, f.TypeId, 0), CancellationToken.None);

        group.Should().HaveCount(2).And.OnlyContain(x => x.Status == AppointmentStatus.Scheduled);
    }

    [Fact]
    public async Task AppointmentUpdate_ShouldAllowTimeDoctorAndDurationChangesIntoCommitment()
    {
        var f = await Fixture.CreateAsync();
        var appointments = f.Appointments();
        var inside = await appointments.CreateAsync(f.NewAppointment(f.DoctorId, f.Start.AddMinutes(30)), CancellationToken.None);
        var outside = await appointments.CreateAsync(f.NewAppointment(f.DoctorId, f.Start.AddHours(5), f.PatientB), CancellationToken.None);
        await f.Blocks().CreateAsync(new CreateScheduleBlockRequest(f.DoctorId, f.Start, f.Start.AddHours(2)), CancellationToken.None);

        // Appointment already inside a block: editing notes/amount must still work.
        await appointments.UpdateAsync(inside.Id, new UpdateAppointmentRequest(null, null, null, "obs", null, 50), CancellationToken.None);

        var move = await appointments.UpdateAsync(outside.Id, new UpdateAppointmentRequest(null, f.Start.AddMinutes(60), null, null, null, null), CancellationToken.None);
        move.StartAt.Should().Be(f.Start.AddMinutes(60));

        await appointments.UpdateAsync(outside.Id, new UpdateAppointmentRequest(f.OtherDoctorId, null, null, null, null, null), CancellationToken.None);
        var reassign = await appointments.UpdateAsync(outside.Id, new UpdateAppointmentRequest(f.DoctorId, null, null, null, null, null), CancellationToken.None);
        reassign.DoctorId.Should().Be(f.DoctorId);
        var extended = await appointments.UpdateAsync(outside.Id, new UpdateAppointmentRequest(null, null, 45, null, null, null), CancellationToken.None);
        extended.EndAt.Should().Be(f.Start.AddMinutes(105));
    }

    [Fact]
    public async Task ReactivatingCancelledAppointment_ShouldAllowCommitmentOverlap()
    {
        var f = await Fixture.CreateAsync();
        var appointments = f.Appointments();
        var first = await appointments.CreateAsync(f.NewAppointment(f.DoctorId, f.Start.AddMinutes(30)), CancellationToken.None);
        var second = await appointments.CreateAsync(f.NewAppointment(f.DoctorId, f.Start.AddMinutes(60), f.PatientB), CancellationToken.None);
        await appointments.UpdateStatusAsync(first.Id, new UpdateAppointmentStatusRequest(AppointmentStatus.Cancelled), CancellationToken.None);
        await appointments.UpdateStatusAsync(second.Id, new UpdateAppointmentStatusRequest(AppointmentStatus.Cancelled), CancellationToken.None);
        await f.Blocks().CreateAsync(new CreateScheduleBlockRequest(f.DoctorId, f.Start, f.Start.AddHours(3)), CancellationToken.None);

        var reactivate = await appointments.UpdateStatusAsync(first.Id, new UpdateAppointmentStatusRequest(AppointmentStatus.Scheduled), CancellationToken.None);
        reactivate.Status.Should().Be(AppointmentStatus.Scheduled);
        await appointments.UpdateStatusAsync(first.Id, new UpdateAppointmentStatusRequest(AppointmentStatus.Cancelled), CancellationToken.None);
        var confirmed = await appointments.UpdateStatusAsync(first.Id, new UpdateAppointmentStatusRequest(AppointmentStatus.Confirmed), CancellationToken.None);
        confirmed.Status.Should().Be(AppointmentStatus.Confirmed);

        // Factual correction of a terminal state is also allowed.
        var completed = await appointments.UpdateStatusAsync(second.Id, new UpdateAppointmentStatusRequest(AppointmentStatus.Completed), CancellationToken.None);
        completed.Status.Should().Be(AppointmentStatus.Completed);
    }

    [Fact]
    public async Task DeleteAsync_ShouldAllowRecreatingIdenticalCommitment()
    {
        var f = await Fixture.CreateAsync();
        var block = await f.Blocks().CreateAsync(new CreateScheduleBlockRequest(f.DoctorId, f.Start, f.Start.AddHours(2)), CancellationToken.None);

        await f.Blocks().DeleteAsync(block.Id, CancellationToken.None);

        await f.Appointments().CreateAsync(f.NewAppointment(f.DoctorId, f.Start.AddMinutes(30)), CancellationToken.None);
        // Recreating the identical interval after soft delete must be allowed.
        await f.Blocks().CreateAsync(new CreateScheduleBlockRequest(f.DoctorId, f.Start, f.Start.AddHours(2)), CancellationToken.None);
    }

    [Fact]
    public async Task Blocks_ShouldBeIsolatedPerClinic()
    {
        var f = await Fixture.CreateAsync();
        var block = await f.Blocks().CreateAsync(new CreateScheduleBlockRequest(f.DoctorId, f.Start, f.Start.AddHours(2)), CancellationToken.None);

        var otherClinicService = new DoctorScheduleBlockService(f.Db, new FakeTenantProvider(Guid.NewGuid()));

        (await otherClinicService.ListAsync(new ScheduleBlockQuery(), CancellationToken.None)).Items.Should().BeEmpty();
        var delete = async () => await otherClinicService.DeleteAsync(block.Id, CancellationToken.None);
        await delete.Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task ListAsync_ShouldFilterByOverlapAndDoctor()
    {
        var f = await Fixture.CreateAsync();
        var service = f.Blocks();
        // Starts before the queried day, ends inside it.
        await service.CreateAsync(new CreateScheduleBlockRequest(f.DoctorId, f.Start.AddDays(-2), f.Start.AddHours(1)), CancellationToken.None);
        await service.CreateAsync(new CreateScheduleBlockRequest(f.OtherDoctorId, f.Start.AddHours(1), f.Start.AddHours(2)), CancellationToken.None);
        await service.CreateAsync(new CreateScheduleBlockRequest(f.DoctorId, f.Start.AddDays(20), f.Start.AddDays(21)), CancellationToken.None);

        var day = DateOnly.FromDateTime(f.Start.UtcDateTime);
        var all = await service.ListAsync(new ScheduleBlockQuery(From: day, To: day), CancellationToken.None);
        all.Items.Should().HaveCount(2);

        var one = await service.ListAsync(new ScheduleBlockQuery(DoctorId: f.DoctorId, From: day, To: day), CancellationToken.None);
        one.Items.Should().ContainSingle().Which.DoctorName.Should().Be("Dr. A");
    }

    [Fact]
    public async Task DoctorRole_ShouldOnlyManageOwnSchedule()
    {
        var f = await Fixture.CreateAsync();
        var tenant = new FakeTenantProvider(f.ClinicId, UserRole.Doctor);
        f.Db.Users.Add(new User { Id = tenant.UserId!.Value, ClinicId = f.ClinicId, Name = "Dr. A", Email = "dra@clinica.test", Role = UserRole.Doctor });
        await f.Db.SaveChangesAsync();
        var service = f.Blocks(tenant: tenant);

        var own = await service.CreateAsync(new CreateScheduleBlockRequest(f.DoctorId, f.Start, f.Start.AddHours(2)), CancellationToken.None);
        await service.DeleteAsync(own.Id, CancellationToken.None);

        var other = async () => await service.CreateAsync(new CreateScheduleBlockRequest(f.OtherDoctorId, f.Start, f.Start.AddHours(2)), CancellationToken.None);
        await other.Should().ThrowAsync<ForbiddenAccessException>();

        var adminBlock = await f.Blocks().CreateAsync(new CreateScheduleBlockRequest(f.OtherDoctorId, f.Start, f.Start.AddHours(2)), CancellationToken.None);
        var deleteOther = async () => await service.DeleteAsync(adminBlock.Id, CancellationToken.None);
        await deleteOther.Should().ThrowAsync<ForbiddenAccessException>();
    }
}
