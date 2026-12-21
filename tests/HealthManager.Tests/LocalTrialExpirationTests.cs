using FluentAssertions;
using HealthManager.Domain;
using HealthManager.Infrastructure;
using HealthManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace HealthManager.Tests;

public sealed class LocalTrialExpirationTests
{
    private static readonly DateTimeOffset End = new(2027, 1, 20, 17, 24, 0, TimeSpan.FromHours(-3));

    private static ClinicSubscription AddTrial(AppDbContext db, bool deletedClinic = false)
    {
        var clinic = new Clinic
        {
            Name = "Teste", Slug = Guid.NewGuid().ToString(),
            DeletedAt = deletedClinic ? End.UtcDateTime.AddDays(-1) : null
        };
        db.Clinics.Add(clinic);
        var trial = new ClinicSubscription
        {
            ClinicId = clinic.Id, Status = "trialing", CancelAtPeriodEnd = true,
            CurrentPeriodEnd = End.ToUniversalTime(), Plan = "profissional", Cycle = "monthly"
        };
        trial.StripeCustomerId = $"local_test_customer_{trial.Id}";
        trial.StripeSubscriptionId = $"local_test_subscription_{trial.Id}";
        db.ClinicSubscriptions.Add(trial);
        return trial;
    }

    [Fact]
    public async Task CancelsOnlyScheduledLocalTrialsAtTheBoundary()
    {
        await using var db = TestHelpers.CreateDbContext();
        await CheckExpirationAsync(db);
    }

    [Fact]
    public async Task CannotRunWithinAnHttpRequest()
    {
        await using var db = TestHelpers.CreateDbContext();
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var processor = new LocalTrialExpirationProcessor(db, http);
        await Assert.ThrowsAsync<InvalidOperationException>(() => processor.ProcessAsync(End, default));
    }

    [PostgreSqlFact]
    public async Task PostgreSql_AtomicUpdateIsSafeAcrossWorkers()
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("HEALTHMANAGER_TEST_POSTGRES"))
        {
            Database = "hm_trial_test_" + Guid.NewGuid().ToString("N"), Pooling = false
        };
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection.ConnectionString).Options;
        await using var db = new AppDbContext(options);
        try
        {
            await db.Database.MigrateAsync();
            await CheckExpirationAsync(db);

            AddTrial(db);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            await using var other = new AppDbContext(options);
            var counts = await Task.WhenAll(
                new LocalTrialExpirationProcessor(db, new HttpContextAccessor()).ProcessAsync(End, default),
                new LocalTrialExpirationProcessor(other, new HttpContextAccessor()).ProcessAsync(End, default));
            counts.Sum().Should().Be(1);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    private static async Task CheckExpirationAsync(AppDbContext db)
    {
        var processor = new LocalTrialExpirationProcessor(db, new HttpContextAccessor());
        var scheduled = AddTrial(db);
        var revision = scheduled.Revision;
        var future = AddTrial(db);
        future.CurrentPeriodEnd = End.ToUniversalTime().AddDays(1);
        AddTrial(db).CancelAtPeriodEnd = false;
        AddTrial(db).CurrentPeriodEnd = null;
        AddTrial(db).DeletedAt = End.ToUniversalTime().AddDays(-1);
        AddTrial(db, deletedClinic: true);
        AddTrial(db).Status = "active";
        AddTrial(db).Status = "canceled";
        AddTrial(db).StripeSubscriptionId = "sub_external";
        AddTrial(db).StripeCustomerId = "cus_external";
        AddTrial(db).StripeCustomerId = $"local_test_customer_{Guid.NewGuid()}";
        AddTrial(db).StripeSubscriptionId = $"local_test_subscription_{Guid.NewGuid()}";
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var all = db.ClinicSubscriptions.IgnoreQueryFilters().AsNoTracking();
        var unchanged = await all.Where(s => s.Id != scheduled.Id).ToListAsync();

        (await processor.ProcessAsync(End.AddSeconds(-1), default)).Should().Be(0);
        (await processor.ProcessAsync(End, default)).Should().Be(1);
        var canceled = await all.SingleAsync(s => s.Id == scheduled.Id);
        canceled.Status.Should().Be("canceled");
        canceled.CancelAtPeriodEnd.Should().BeFalse();
        canceled.Revision.Should().NotBe(revision);
        canceled.CurrentPeriodEnd.Should().Be(End.ToUniversalTime());
        canceled.Plan.Should().Be("profissional");
        canceled.Cycle.Should().Be("monthly");
        canceled.ClinicId.Should().Be(scheduled.ClinicId);
        if (db.Database.IsNpgsql())
            canceled.UpdatedAt.Should().Be(End.ToUniversalTime());

        (await processor.ProcessAsync(End.AddHours(1), default)).Should().Be(0);
        (await all.SingleAsync(s => s.Id == scheduled.Id)).Should().BeEquivalentTo(canceled);
        (await all.Where(s => s.Id != scheduled.Id).ToListAsync()).Should().BeEquivalentTo(unchanged);
        (await processor.ProcessAsync(End.AddDays(2), default)).Should().Be(1);
        (await all.SingleAsync(s => s.Id == future.Id)).Status.Should().Be("canceled");
        (await db.OutboxEvents.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        (await db.Clinics.IgnoreQueryFilters().AnyAsync(c => c.Status != ClinicStatus.Active)).Should().BeFalse();
    }
}
