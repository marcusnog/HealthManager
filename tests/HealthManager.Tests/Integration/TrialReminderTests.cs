using System.Collections.Concurrent;
using System.Net.Http.Json;
using FluentAssertions;
using HealthManager.Application;
using HealthManager.Domain;
using HealthManager.Infrastructure;
using HealthManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace HealthManager.Tests.Integration;

public sealed class TrialReminderTests
{
    private static readonly DateTimeOffset End = new(2027, 1, 20, 20, 24, 0, TimeSpan.Zero);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = End.AddDays(-7);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Mailbox : ITrialReminderMailer
    {
        public ConcurrentQueue<(string Email, DateTimeOffset End, int Days)> Messages { get; } = new();
        public bool Fail { get; set; }

        public Task SendAsync(string recipient, DateTimeOffset end, int days, CancellationToken ct)
        {
            if (Fail) throw new IOException("Simulated SMTP failure");
            Messages.Enqueue((recipient, end, days));
            return Task.CompletedTask;
        }
    }

    private static TrialReminderOptions Config() => new()
    {
        EmailEnabled = true, SmtpHost = "mail.invalid", From = "test@example.invalid",
        Username = "fake", Password = "fake"
    };

    private static TrialReminderProcessor Processor(AppDbContext db, Clock clock, Mailbox box,
        TrialReminderOptions? options = null) => new(db, new HttpContextAccessor(), clock, options ?? Config(),
        box, NullLogger<TrialReminderProcessor>.Instance);

    private static async Task<ClinicSubscription> SeedAsync(AppDbContext db)
    {
        var trial = ClinicAccessTests.Trial(End);
        var clinic = new Clinic { Id = trial.ClinicId!.Value, Name = "Teste", Slug = "teste" };
        var other = new Clinic { Name = "Outra", Slug = "outra" };
        db.Clinics.AddRange(clinic, other);
        db.ClinicSubscriptions.Add(trial);
        db.Users.AddRange(
            new User { ClinicId = clinic.Id, Email = "admin@example.invalid", Role = UserRole.Admin },
            new User { ClinicId = clinic.Id, Email = "inactive@example.invalid", Role = UserRole.Admin, IsActive = false },
            new User { ClinicId = clinic.Id, Email = "deleted@example.invalid", Role = UserRole.Admin, DeletedAt = End },
            new User { ClinicId = clinic.Id, Email = "doctor@example.invalid", Role = UserRole.Doctor },
            new User { ClinicId = clinic.Id, Email = "desk@example.invalid", Role = UserRole.Secretary },
            new User { Email = "platform@example.invalid", Role = UserRole.PlatformAdmin },
            new User { ClinicId = other.Id, Email = "other@example.invalid", Role = UserRole.Admin });
        await db.SaveChangesAsync();
        return trial;
    }

    [Fact]
    public async Task PanelAndWorkerAgreeOnExactWindowsAndExpiration()
    {
        var clock = new Clock();
        await using var factory = new ApiTestFactory
        {
            ConfigureTestServices = services => services.AddSingleton<TimeProvider>(clock)
        };
        using var client = await factory.CreateAuthenticatedClientAsync("henrique.lima@clinicaaurora.com", "ChangeMe123!");
        await factory.WithDbContextAsync(async db =>
        {
            db.ClinicSubscriptions.Add(ClinicAccessTests.Trial(End));
            await db.SaveChangesAsync();
        });
        foreach (var (hours, day) in new (double, int?)[]
        {
            (169, null), (168, 7), (144.1, 7), (144, null), (73, null), (72, 3),
            (48, null), (25, null), (24, 1), (0.1, 1), (0, null), (-1, null)
        })
        {
            clock.Now = End.AddHours(-hours);
            var result = await client.GetFromJsonAsync<ClinicAccessResponse>("/auth/clinic-access");
            result!.TrialReminderDays.Should().Be(day);
            result.Blocked.Should().Be(hours <= 0);
        }
    }

    [Fact]
    public async Task DisabledOrIncompleteConfigurationNeverClaimsOrSends()
    {
        await using var db = TestHelpers.CreateDbContext();
        await SeedAsync(db);
        var box = new Mailbox();
        var disabled = Config();
        disabled.EmailEnabled = false;
        var missing = Config();
        missing.Password = null;
        foreach (var options in new[] { new TrialReminderOptions(), disabled, missing })
            (await Processor(db, new Clock(), box, options).ProcessAsync(default)).Should().Be(0);
        box.Messages.Should().BeEmpty();
        (await db.TrialReminderDeliveries.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task DeliversOncePerActiveClinicAdminAndOnlyInEachWindow()
    {
        await using var db = TestHelpers.CreateDbContext();
        var trial = await SeedAsync(db);
        db.Users.Add(new User { ClinicId = trial.ClinicId, Role = UserRole.Admin, Email = "second@example.invalid" });
        await db.SaveChangesAsync();
        var clock = new Clock();
        var box = new Mailbox();
        var processor = Processor(db, clock, box);
        foreach (var days in new[] { 8, 7, 6, 5, 4, 3, 2, 1, 0, -1 })
        {
            clock.Now = End.AddDays(-days);
            (await processor.ProcessAsync(default)).Should().Be(days is 7 or 3 or 1 ? 2 : 0);
            db.ChangeTracker.Clear();
            (await processor.ProcessAsync(default)).Should().Be(0);
        }
        box.Messages.Should().HaveCount(6);
        foreach (var email in new[] { "admin@example.invalid", "second@example.invalid" })
            box.Messages.Where(m => m.Email == email).Select(m => m.Days).Should().Equal(7, 3, 1);
        (await db.TrialReminderDeliveries.IgnoreQueryFilters().CountAsync(d => d.SentAt != null)).Should().Be(6);
        (await db.OutboxEvents.CountAsync()).Should().Be(0);
        (await db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync()).Revision.Should().Be(trial.Revision);
    }

    [Fact]
    public async Task RetryHonorsBackoffAndStopsOnExtensionAndCancellation()
    {
        await using var db = TestHelpers.CreateDbContext();
        var trial = await SeedAsync(db);
        var clock = new Clock();
        var box = new Mailbox { Fail = true };
        var processor = Processor(db, clock, box);
        (await processor.ProcessAsync(default)).Should().Be(0);
        clock.Now = clock.Now.AddMinutes(14);
        box.Fail = false;
        (await processor.ProcessAsync(default)).Should().Be(0);
        clock.Now = clock.Now.AddMinutes(1);
        (await processor.ProcessAsync(default)).Should().Be(1);
        clock.Now = End.AddDays(-3);
        box.Fail = true;
        (await processor.ProcessAsync(default)).Should().Be(0);
        trial.CurrentPeriodEnd = End.AddDays(15);
        await db.SaveChangesAsync();
        box.Fail = false;
        clock.Now = clock.Now.AddMinutes(20);
        (await processor.ProcessAsync(default)).Should().Be(0);
        clock.Now = End.AddDays(8);
        (await processor.ProcessAsync(default)).Should().Be(1);
        trial.Status = "canceled";
        await db.SaveChangesAsync();
        clock.Now = End.AddDays(12);
        (await processor.ProcessAsync(default)).Should().Be(0);
        box.Messages.Select(m => m.End).Should().Equal(End, End.AddDays(15));
    }

    [Fact]
    public async Task ExternalAndDeletedTrialsAndSuspendedClinicsAreExcluded()
    {
        await using var db = TestHelpers.CreateDbContext();
        var trial = await SeedAsync(db);
        var box = new Mailbox();
        var processor = Processor(db, new Clock(), box);
        var clinic = await db.Clinics.SingleAsync(x => x.Id == trial.ClinicId);
        var original = trial.StripeCustomerId;
        trial.StripeCustomerId = "cus_external";
        await db.SaveChangesAsync();
        (await processor.ProcessAsync(default)).Should().Be(0);
        trial.StripeCustomerId = original;
        trial.DeletedAt = End;
        await db.SaveChangesAsync();
        (await processor.ProcessAsync(default)).Should().Be(0);
        trial.DeletedAt = null;
        clinic.Status = ClinicStatus.Suspended;
        await db.SaveChangesAsync();
        (await processor.ProcessAsync(default)).Should().Be(0);
        box.Messages.Should().BeEmpty();
    }

    [Fact]
    public void MessageUsesSaoPauloTimeWithoutPaymentLinks()
    {
        var message = TrialReminderMailer.Compose(End, 1);
        message.Subject.Should().Contain("24 horas");
        message.Body.Should().Contain("20/01/2027 às 17:24").And.Contain("não gera cobrança").And.NotContain("http");
    }

    [PostgreSqlFact]
    public async Task ConcurrentWorkersShareOneDurableClaim()
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("HEALTHMANAGER_TEST_POSTGRES"))
        {
            Database = "hm_reminders_" + Guid.NewGuid().ToString("N"), Pooling = false
        };
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection.ConnectionString).Options;
        await using var db = new AppDbContext(options);
        try
        {
            await db.Database.MigrateAsync();
            await SeedAsync(db);
            await using var other = new AppDbContext(options);
            var clock = new Clock();
            var box = new Mailbox();
            var results = await Task.WhenAll(Processor(db, clock, box).ProcessAsync(default),
                Processor(other, clock, box).ProcessAsync(default));
            results.Sum().Should().Be(1);
            (await Processor(other, clock, box).ProcessAsync(default)).Should().Be(0);
            box.Messages.Should().HaveCount(1);
            (await db.TrialReminderDeliveries.IgnoreQueryFilters().SingleAsync()).SentAt.Should().Be(clock.Now);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }
}
