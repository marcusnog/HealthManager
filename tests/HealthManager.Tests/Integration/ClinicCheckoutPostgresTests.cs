using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using HealthManager.Application;
using HealthManager.Domain;
using HealthManager.Infrastructure;
using HealthManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Gateway = HealthManager.Tests.Integration.ClinicCheckoutTests.CheckoutGateway;

namespace HealthManager.Tests.Integration;

public sealed class ClinicCheckoutPostgresTests
{
    private static readonly Guid SeedClinic = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly SubscriptionCheckoutRequest Choice = new("essencial", "monthly");

    [PostgreSqlFact]
    public Task SimultaneousCreationsKeepASingleOpenCheckout() => RunAsync(async (factory, gateway, admin, _) =>
    {
        var responses = await Task.WhenAll(
            admin.PostAsJsonAsync("/subscriptions/checkout", Choice), admin.PostAsJsonAsync("/subscriptions/checkout", Choice));
        responses.Should().OnlyContain(x => x.StatusCode == HttpStatusCode.OK || x.StatusCode == HttpStatusCode.Conflict);
        responses.Should().Contain(x => x.StatusCode == HttpStatusCode.OK);
        gateway.Creations.Should().ContainSingle();
        await factory.WithDbContextAsync(async db =>
        {
            var open = await db.ClinicSubscriptionCheckouts.IgnoreQueryFilters().SingleAsync();
            db.ClinicSubscriptionCheckouts.Add(new ClinicSubscriptionCheckout
            {
                ClinicId = open.ClinicId, Plan = "essencial", Cycle = "monthly",
                ReplacesSubscriptionId = open.ReplacesSubscriptionId, ExpiresAt = open.ExpiresAt
            });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        });
    });

    [PostgreSqlFact]
    public Task DuplicateWebhooksActivateOnce() => RunAsync((factory, gateway, admin, anonymous) => RaceAsync(factory, gateway, admin,
        () => ClinicCheckoutTests.CompletedAsync(anonymous, "cs_test_1"),
        () => ClinicCheckoutTests.CompletedAsync(anonymous, "cs_test_1")));

    [PostgreSqlFact]
    public Task WebhookAgainstSyncActivatesOnce() => RunAsync((factory, gateway, admin, anonymous) => RaceAsync(factory, gateway, admin,
        () => ClinicCheckoutTests.CompletedAsync(anonymous, "cs_test_1"),
        () => admin.PostAsync("/subscriptions/sync", null)));

    [PostgreSqlFact]
    public Task ExtensionDuringActivationRollsEverythingBackAndTheRetryActivates() => InterruptedAsync(async db =>
    {
        var row = await db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync();
        row.CurrentPeriodEnd = DateTimeOffset.UtcNow.AddDays(10);
        row.Revision = Guid.NewGuid();
        await db.SaveChangesAsync();
    });

    [PostgreSqlFact]
    public Task ExpirationDuringActivationRollsEverythingBackAndTheRetryActivates() => InterruptedAsync(async db =>
        (await new LocalTrialExpirationProcessor(db, new WorkerContext()).ProcessAsync(DateTimeOffset.UtcNow, default)).Should().Be(1));

    // The Worker is another process; HttpContextAccessor would expose the webhook request that triggers this interruption.
    private sealed class WorkerContext : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }

    private static Task InterruptedAsync(Func<AppDbContext, Task> interrupt) => RunAsync(async (factory, gateway, admin, anonymous) =>
    {
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.OK);
        gateway.Pay("cs_test_1");
        gateway.OnSubscriptionRead = async () =>
        {
            gateway.OnSubscriptionRead = null;
            await factory.WithDbContextAsync(interrupt);
        };
        (await ClinicCheckoutTests.CompletedAsync(anonymous, "cs_test_1")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        await factory.WithDbContextAsync(async db =>
        {
            (await db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync()).StripeSubscriptionId.Should().StartWith("local_test_subscription_");
            (await db.ClinicSubscriptionCheckouts.IgnoreQueryFilters().SingleAsync()).ClosedAt.Should().BeNull();
            (await db.AuditLogs.IgnoreQueryFilters().AnyAsync(x => x.Action == "subscription.checkout.completed")).Should().BeFalse();
        });
        (await ClinicCheckoutTests.CompletedAsync(anonymous, "cs_test_1")).StatusCode.Should().Be(HttpStatusCode.OK);
        await AssertActivatedOnceAsync(factory);
    });

    // Both requests load the same revision before either one saves.
    private static async Task RaceAsync(ApiTestFactory factory, Gateway gateway, HttpClient admin,
        Func<Task<HttpResponseMessage>> first, Func<Task<HttpResponseMessage>> second)
    {
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.OK);
        gateway.Pay("cs_test_1");
        var arrived = 0;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.OnSubscriptionRead = () =>
        {
            if (Interlocked.Increment(ref arrived) == 2) both.SetResult();
            return both.Task.WaitAsync(TimeSpan.FromSeconds(30));
        };
        var responses = await Task.WhenAll(first(), second());
        responses.Select(x => x.StatusCode).Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict]);
        await AssertActivatedOnceAsync(factory);
    }

    private static Task AssertActivatedOnceAsync(ApiTestFactory factory) => factory.WithDbContextAsync(async db =>
    {
        (await db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync()).StripeSubscriptionId.Should().Be("sub_1");
        (await db.ClinicSubscriptionCheckouts.IgnoreQueryFilters().SingleAsync()).CompletedAt.Should().NotBeNull();
        (await db.AuditLogs.IgnoreQueryFilters().CountAsync(x => x.Action == "subscription.checkout.completed")).Should().Be(1);
    });

    private static async Task RunAsync(Func<ApiTestFactory, Gateway, HttpClient, HttpClient, Task> test)
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("HEALTHMANAGER_TEST_POSTGRES"))
        {
            Database = "hm_checkout_test_" + Guid.NewGuid().ToString("N"), Pooling = false
        }.ConnectionString;
        await using var cleanup = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options);
        try
        {
            var gateway = new Gateway();
            await using var factory = new ApiTestFactory(subscriptionGateway: gateway, postgresConnectionString: connection);
            using var anonymous = factory.CreateClient();
            await factory.WithDbContextAsync(async db =>
            {
                db.ClinicSubscriptions.Add(ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddMinutes(-1)));
                (await db.Clinics.IgnoreQueryFilters().AnyAsync(x => x.Id == SeedClinic)).Should().BeTrue();
                await db.SaveChangesAsync();
            });
            using var admin = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", "ChangeMe123!");
            await test(factory, gateway, admin, anonymous);
        }
        finally
        {
            await cleanup.Database.EnsureDeletedAsync();
        }
    }
}
