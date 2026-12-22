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
        public Action? BeforeRead { get; set; }
        public override DateTimeOffset GetUtcNow()
        {
            BeforeRead?.Invoke();
            return Now;
        }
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

    private static async Task RefreshSignalAsync(AppDbContext db, Clock clock)
    {
        var signal = await db.TrialReminderWorkerAvailabilities.FindAsync(TrialReminderWorkerAvailability.SingletonId);
        if (signal is null)
        {
            signal = new TrialReminderWorkerAvailability();
            db.TrialReminderWorkerAvailabilities.Add(signal);
        }
        signal.CheckedAt = clock.Now;
        signal.AvailableUntil = clock.Now.Add(TrialReminderWorkerAvailability.Validity);
        await db.SaveChangesAsync();
    }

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

    [Fact]
    public async Task HistoryAndResendEnforceRoleMaskTenantRevisionAndOriginalWindow()
    {
        var clock = new Clock { Now = End.AddDays(-3) };
        await using var factory = new ApiTestFactory
        {
            ConfigureTestServices = services => services.AddSingleton<TimeProvider>(clock)
        };
        var trial = ClinicAccessTests.Trial(End);
        var original = new TrialReminderDelivery
        {
            ClinicId = trial.ClinicId, SubscriptionId = trial.Id,
            UserId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
            TrialEndsAt = End, DaysBefore = 3, Attempts = 1, SentAt = clock.Now, NextAttemptAt = clock.Now
        };
        await factory.WithDbContextAsync(async db =>
        {
            db.ClinicSubscriptions.Add(trial);
            db.TrialReminderDeliveries.Add(original);
            db.TrialReminderDeliveries.Add(new TrialReminderDelivery
            {
                ClinicId = Guid.NewGuid(), SubscriptionId = trial.Id, UserId = Guid.NewGuid(),
                TrialEndsAt = End, DaysBefore = 3, NextAttemptAt = clock.Now
            });
            await db.SaveChangesAsync();
        });

        await factory.WithDbContextAsync(db => RefreshSignalAsync(db, clock));
        var route = $"/platform/subscriptions/{trial.Id}/reminders";
        var action = $"{route}/{original.Id}/resend";
        var body = new { revision = original.Revision };
        using var guest = factory.CreateClient();
        using var staff = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", "ChangeMe123!");
        using var platform = await factory.CreateAuthenticatedClientAsync("platform@healthmanager.local", "ChangeMe123!");
        (await guest.GetAsync(route)).StatusCode.Should().Be(System.Net.HttpStatusCode.Unauthorized);
        (await staff.GetAsync(route)).StatusCode.Should().Be(System.Net.HttpStatusCode.Forbidden);
        (await staff.PostAsJsonAsync(action, body)).StatusCode.Should().Be(System.Net.HttpStatusCode.Forbidden);
        var response = await platform.GetAsync(route);
        response.EnsureSuccessStatusCode();
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var history = (await response.Content.ReadFromJsonAsync<TrialReminderHistory>())!;
        var first = history.Items.Single();
        first.Status.Should().Be("sent");
        first.MaskedEmail.Should().Be("a***@c***");
        first.CanResend.Should().BeFalse();
        first.ResendAfter.Should().Be(clock.Now.AddMinutes(15));
        (await platform.GetAsync(route + "?page=0")).StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
        (await platform.PostAsJsonAsync(action, body)).StatusCode.Should().Be(System.Net.HttpStatusCode.Conflict);
        clock.Now = clock.Now.AddMinutes(15);
        await factory.WithDbContextAsync(db => RefreshSignalAsync(db, clock));
        (await platform.PostAsJsonAsync(action, new { body.revision, email = "other@example.invalid" }))
            .StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
        (await platform.PostAsJsonAsync($"{route}/{Guid.NewGuid()}/resend", body))
            .StatusCode.Should().Be(System.Net.HttpStatusCode.NotFound);
        var accepted = await platform.PostAsJsonAsync(action, body);
        accepted.StatusCode.Should().Be(System.Net.HttpStatusCode.Accepted);
        var queued = (await accepted.Content.ReadFromJsonAsync<TrialReminderQueued>())!;
        (await platform.PostAsJsonAsync(action, body)).StatusCode.Should().Be(System.Net.HttpStatusCode.Conflict);
        var updated = await platform.GetFromJsonAsync<TrialReminderHistory>(route);
        updated!.TotalCount.Should().Be(2);
        updated.Items.Single(r => r.Id == queued.Id).Status.Should().Be("queued");
        updated.Items.Should().OnlyContain(r => !r.CanResend);
        await factory.WithDbContextAsync(async db =>
        {
            var audit = await db.AuditLogs.IgnoreQueryFilters().SingleAsync(a => a.EntityId == queued.Id);
            audit.UserId.Should().Be(Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"));
            audit.PayloadJson.Should().NotContain("@");
            var row = await db.TrialReminderDeliveries.IgnoreQueryFilters().SingleAsync(d => d.Id == queued.Id);
            row.UserId.Should().Be(original.UserId);
            row.RequestedBy.Should().Be(audit.UserId);
            row.Attempts.Should().Be(0);
        });
        clock.Now = End.AddDays(-2);
        updated = await platform.GetFromJsonAsync<TrialReminderHistory>(route);
        updated!.Items.Single(r => r.Manual).Status.Should().Be("skipped");
    }

    [Fact]
    public async Task ManualFailureRequiresNewConfirmationAndCannotOutliveItsWindow()
    {
        var actor = new FakeTenantProvider(null, UserRole.PlatformAdmin);
        await using var db = TestHelpers.CreateDbContext(actor);
        var trial = await SeedAsync(db);
        var clock = new Clock();
        var box = new Mailbox();
        var worker = Processor(db, clock, box);
        var platform = new PlatformSubscriptionsService(db, actor, clock);
        Task<TrialReminderHistory> List() => platform.ListRemindersAsync(trial.Id, 1, default);
        Task<TrialReminderQueued> Resend(TrialReminderEntry e) =>
            platform.ResendReminderAsync(trial.Id, e.Id, new(e.Revision), default);

        (await worker.ProcessAsync(default)).Should().Be(1);
        clock.Now = clock.Now.AddMinutes(15);
        await RefreshSignalAsync(db, clock);
        var original = (await List()).Items.Single();
        original.CanResend.Should().BeTrue();
        await Resend(original);
        box.Fail = true;
        (await worker.ProcessAsync(default)).Should().Be(0);
        var failure = (await List()).Items.Single(d => d.Manual);
        failure.Status.Should().Be("failed");
        failure.CanResend.Should().BeFalse();
        clock.Now = clock.Now.AddMinutes(15);
        box.Fail = false;
        (await worker.ProcessAsync(default)).Should().Be(0);
        var latest = (await List()).Items.Single(d => d.CanResend);
        latest.Id.Should().Be(failure.Id);
        await Resend(latest);
        trial.CurrentPeriodEnd = End.AddDays(5);
        await db.SaveChangesAsync();
        (await worker.ProcessAsync(default)).Should().Be(0);
        var after = await List();
        after.Items.Should().OnlyContain(r => !r.CanResend);
        after.Items.Should().ContainSingle(r => r.Status == "skipped");
        box.Messages.Should().HaveCount(1);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(3)]
    [InlineData(1)]
    public async Task OriginalWindowAndCurrentAdminAreRequiredAtRequestAndExecution(int days)
    {
        var actor = new FakeTenantProvider(null, UserRole.PlatformAdmin);
        await using var db = TestHelpers.CreateDbContext(actor);
        var trial = await SeedAsync(db);
        var clock = new Clock { Now = End.AddDays(-days) };
        var box = new Mailbox();
        var worker = Processor(db, clock, box);
        var api = new PlatformSubscriptionsService(db, actor, clock);
        (await worker.ProcessAsync(default)).Should().Be(1);
        var first = (await api.ListRemindersAsync(trial.Id, 1, default)).Items.Single();
        Task<TrialReminderQueued> Request() => api.ResendReminderAsync(trial.Id, first.Id, new(first.Revision), default);
        clock.Now = clock.Now.AddMinutes(15).AddTicks(-1);
        await FluentActions.Invoking(Request).Should().ThrowAsync<DbUpdateConcurrencyException>();
        clock.Now = End.AddDays(1 - days);
        await FluentActions.Invoking(Request).Should().ThrowAsync<DbUpdateConcurrencyException>();
        clock.Now = End.AddDays(-days).AddMinutes(15);
        await RefreshSignalAsync(db, clock);
        var admin = await db.Users.SingleAsync(u => u.Email == "admin@example.invalid");
        admin.IsActive = false;
        await db.SaveChangesAsync();
        await FluentActions.Invoking(Request).Should().ThrowAsync<DbUpdateConcurrencyException>();
        admin.IsActive = true;
        await db.SaveChangesAsync();
        await Request();
        admin.Role = UserRole.Doctor;
        await db.SaveChangesAsync();
        (await api.ListRemindersAsync(trial.Id, 1, default)).Items.Single(r => r.Manual).Status.Should().Be("queued");
        (await worker.ProcessAsync(default)).Should().Be(0);
        box.Messages.Should().HaveCount(1);
        var history = await api.ListRemindersAsync(trial.Id, 1, default);
        history.Items.Single(r => r.Manual).Status.Should().Be("skipped");
        history.Items.Should().OnlyContain(r => !r.CanResend);
        admin.Role = UserRole.Admin;
        await db.SaveChangesAsync();
        (await worker.ProcessAsync(default)).Should().Be(0);
        box.Messages.Should().HaveCount(1);
        var discarded = await db.TrialReminderDeliveries.IgnoreQueryFilters().SingleAsync(d => d.Sequence > 0);
        discarded.SkippedAt.Should().Be(clock.Now);
        discarded.Attempts.Should().Be(0);
        discarded.NextAttemptAt.Should().Be(End);
        discarded.LastAttemptAt.Should().BeNull();
    }

    [Fact]
    public async Task FailedAutomaticAttemptsStayGroupedAndCannotOverlapManualRequests()
    {
        var actor = new FakeTenantProvider(null, UserRole.PlatformAdmin);
        await using var db = TestHelpers.CreateDbContext(actor);
        var trial = await SeedAsync(db);
        var clock = new Clock();
        var box = new Mailbox { Fail = true };
        var worker = Processor(db, clock, box);
        var api = new PlatformSubscriptionsService(db, actor, clock);
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            (await worker.ProcessAsync(default)).Should().Be(0);
            var entry = (await api.ListRemindersAsync(trial.Id, 1, default)).Items.Single();
            entry.Status.Should().Be(attempt == 5 ? "failed" : "retrying");
            entry.Attempts.Should().Be(attempt);
            entry.CanResend.Should().BeFalse();
            clock.Now = clock.Now.AddMinutes(15);
        }
        await RefreshSignalAsync(db, clock);
        var failed = (await api.ListRemindersAsync(trial.Id, 1, default)).Items.Single();
        failed.CanResend.Should().BeTrue();
        await api.ResendReminderAsync(trial.Id, failed.Id, new(failed.Revision), default);
        var disabled = Config();
        disabled.EmailEnabled = false;
        (await Processor(db, clock, box, disabled).ProcessAsync(default)).Should().Be(0);
        (await api.ListRemindersAsync(trial.Id, 1, default)).Items.Single(r => r.Manual).Attempts.Should().Be(0);
        box.Fail = false;
        (await worker.ProcessAsync(default)).Should().Be(1);
        var history = await api.ListRemindersAsync(trial.Id, 1, default);
        history.Items.Single(r => r.Manual).Status.Should().Be("sent");
        history.Items.Single(r => !r.Manual).Status.Should().Be("failed");
    }

    [Fact]
    public async Task ManualClaimDiscardedBeforeSmtpRemainsTerminal()
    {
        var actor = new FakeTenantProvider(null, UserRole.PlatformAdmin);
        await using var db = TestHelpers.CreateDbContext(actor);
        var trial = await SeedAsync(db);
        var clock = new Clock();
        var box = new Mailbox();
        var worker = Processor(db, clock, box);
        var api = new PlatformSubscriptionsService(db, actor, clock);
        (await worker.ProcessAsync(default)).Should().Be(1);
        clock.Now = clock.Now.AddMinutes(15);
        await RefreshSignalAsync(db, clock);
        var entry = (await api.ListRemindersAsync(trial.Id, 1, default)).Items.Single();
        var queued = await api.ResendReminderAsync(trial.Id, entry.Id, new(entry.Revision), default);
        var beforeClaim = clock.Now;
        clock.BeforeRead = () =>
        {
            if (db.ChangeTracker.Entries<TrialReminderDelivery>().Any(e =>
                e.Entity.Id == queued.Id && e.Entity.Attempts == 1 && e.State == EntityState.Unchanged))
            {
                clock.Now = End.AddDays(-6);
                clock.BeforeRead = null;
            }
        };
        (await worker.ProcessAsync(default)).Should().Be(0);
        box.Messages.Should().HaveCount(1);
        var skipped = await db.TrialReminderDeliveries.SingleAsync(d => d.Id == queued.Id);
        skipped.SkippedAt.Should().Be(End.AddDays(-6));
        skipped.Attempts.Should().Be(0);
        skipped.NextAttemptAt.Should().Be(End);
        skipped.LastAttemptAt.Should().BeNull();
        clock.Now = beforeClaim;
        (await worker.ProcessAsync(default)).Should().Be(0);
        (await api.ListRemindersAsync(trial.Id, 1, default)).Items.Single(d => d.Id == queued.Id)
            .Status.Should().Be("skipped");
    }

    [Fact]
    public async Task WorkerAvailabilityFailsClosedWithoutChangingQueueOrAudit()
    {
        var actor = new FakeTenantProvider(null, UserRole.PlatformAdmin);
        await using var db = TestHelpers.CreateDbContext(actor);
        var trial = await SeedAsync(db);
        var clock = new Clock();
        var box = new Mailbox();
        var worker = Processor(db, clock, box);
        var api = new PlatformSubscriptionsService(db, actor, clock);
        var empty = await api.ListRemindersAsync(trial.Id, 1, default);
        empty.ResendAvailable.Should().BeFalse();
        empty.Items.Should().BeEmpty();
        (await worker.ProcessAsync(default)).Should().Be(1);
        clock.Now = clock.Now.AddMinutes(15);
        var history = await api.ListRemindersAsync(trial.Id, 1, default);
        var first = history.Items.Single();
        async Task AssertUnavailable()
        {
            var result = await api.ListRemindersAsync(trial.Id, 1, default);
            result.ResendAvailable.Should().BeFalse();
            result.Items.Should().OnlyContain(d => !d.CanResend && d.ResendAfter == null);
            (await api.ListRemindersAsync(trial.Id, 2, default)).ResendAvailable.Should().BeFalse();
            await FluentActions.Invoking(() => api.ResendReminderAsync(trial.Id, first.Id, new(first.Revision), default))
                .Should().ThrowAsync<DbUpdateConcurrencyException>();
            (await db.TrialReminderDeliveries.CountAsync()).Should().Be(1);
            (await db.AuditLogs.CountAsync()).Should().Be(0);
        }
        await AssertUnavailable(); // expired signal
        var signal = await db.TrialReminderWorkerAvailabilities.SingleAsync();
        signal.CheckedAt = clock.Now.AddMinutes(1);
        signal.AvailableUntil = clock.Now.AddMinutes(5);
        await db.SaveChangesAsync();
        await AssertUnavailable(); // future clock
        signal.CheckedAt = clock.Now;
        signal.AvailableUntil = clock.Now.AddDays(1);
        await db.SaveChangesAsync();
        await AssertUnavailable(); // invalid duration
        var disabled = Config();
        disabled.EmailEnabled = false;
        (await Processor(db, clock, box, disabled).ProcessAsync(default)).Should().Be(0);
        signal.AvailableUntil.Should().BeNull();
        await AssertUnavailable(); // worker disabled
        (await worker.ProcessAsync(default)).Should().Be(0);
        var ready = await api.ListRemindersAsync(trial.Id, 1, default);
        ready.ResendAvailable.Should().BeTrue();
        ready.Items.Single().CanResend.Should().BeTrue();
        (await api.ListRemindersAsync(trial.Id, 2, default)).ResendAvailable.Should().BeTrue();
        await api.ResendReminderAsync(trial.Id, first.Id, new(first.Revision), default);
        (await db.TrialReminderDeliveries.CountAsync()).Should().Be(2);
        (await db.AuditLogs.CountAsync()).Should().Be(1);
        box.Messages.Should().HaveCount(1);
    }

    [Fact]
    public async Task DisabledWorkerDiscardsIneligibleManualRowsIndependentlyOfEligibleBatch()
    {
        var actor = new FakeTenantProvider(null, UserRole.PlatformAdmin);
        await using var db = TestHelpers.CreateDbContext(actor);
        var trial = await SeedAsync(db);
        var admin = await db.Users.SingleAsync(u => u.Email == "admin@example.invalid");
        var inactive = await db.Users.SingleAsync(u => u.Email == "inactive@example.invalid");
        var clock = new Clock();
        var box = new Mailbox();
        var queued = Enumerable.Range(1, 26).Select(sequence => new TrialReminderDelivery
        {
            ClinicId = trial.ClinicId, SubscriptionId = trial.Id, UserId = admin.Id,
            TrialEndsAt = End, DaysBefore = 7, Sequence = sequence, RequestedBy = actor.UserId,
            NextAttemptAt = clock.Now
        }).ToList();
        var obsolete = new TrialReminderDelivery
        {
            ClinicId = trial.ClinicId, SubscriptionId = trial.Id, UserId = inactive.Id,
            TrialEndsAt = End, DaysBefore = 7, Sequence = 1, RequestedBy = actor.UserId,
            NextAttemptAt = clock.Now
        };
        db.TrialReminderDeliveries.AddRange(queued);
        db.TrialReminderDeliveries.Add(obsolete);
        await db.SaveChangesAsync();
        var disabled = Config();
        disabled.EmailEnabled = false;
        var worker = Processor(db, clock, box, disabled);
        (await worker.ProcessAsync(default)).Should().Be(0);
        obsolete.SkippedAt.Should().Be(clock.Now);
        obsolete.Attempts.Should().Be(0);
        queued.Should().OnlyContain(d => d.SkippedAt == null && d.Attempts == 0);
        inactive.IsActive = true;
        await db.SaveChangesAsync();
        (await worker.ProcessAsync(default)).Should().Be(0);
        obsolete.SkippedAt.Should().Be(clock.Now);
        box.Messages.Should().BeEmpty();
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
            var actor = new FakeTenantProvider(null, UserRole.PlatformAdmin);
            await using var platformDb = new AppDbContext(options, actor);
            var platform = new PlatformSubscriptionsService(platformDb, actor, clock);
            var subscriptionId = (await db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync()).Id;
            clock.Now = clock.Now.AddMinutes(15);
            (await Processor(other, clock, box).ProcessAsync(default)).Should().Be(0);
            var entry = (await platform.ListRemindersAsync(subscriptionId, 1, default)).Items.Single();
            entry.CanResend.Should().BeTrue();
            await platform.ResendReminderAsync(subscriptionId, entry.Id, new(entry.Revision), default);
            db.ChangeTracker.Clear();
            other.ChangeTracker.Clear();
            var manual = await Task.WhenAll(Processor(db, clock, box).ProcessAsync(default),
                Processor(other, clock, box).ProcessAsync(default));
            manual.Sum().Should().Be(1);
            box.Messages.Should().HaveCount(2);
            var history = await platform.ListRemindersAsync(subscriptionId, 1, default);
            history.Items.Should().HaveCount(2).And.OnlyContain(x => x.Status == "sent" && !x.CanResend);
            history.Items.Should().ContainSingle(x => x.Manual);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }
}
