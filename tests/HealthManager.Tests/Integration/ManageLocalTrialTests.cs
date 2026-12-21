using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using HealthManager.Application;
using HealthManager.Domain;
using HealthManager.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HealthManager.Tests.Integration;

public sealed class ManageLocalTrialTests
{
    private const string Base = "/platform/subscriptions";
    private const string Platform = "platform@healthmanager.local";
    private const string Password = "ChangeMe123!";
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2027, 1, 20, 20, 24, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task AddAsync(ApiTestFactory factory, ClinicSubscription trial)
    {
        await factory.WithDbContextAsync(async db =>
        {
            db.ClinicSubscriptions.Add(trial);
            await db.SaveChangesAsync();
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReopensFromNowExtendsFromEndAndBlocksAgain(bool workerAlreadyRan)
    {
        var clock = new Clock();
        await using var factory = new ApiTestFactory
        {
            ConfigureTestServices = services => services.AddSingleton<TimeProvider>(clock)
        };
        using var admin = await factory.CreateAuthenticatedClientAsync(Platform, Password);
        using var staff = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", Password);
        var trial = ClinicAccessTests.Trial(workerAlreadyRan ? clock.Now.AddDays(-5) : clock.Now);
        if (workerAlreadyRan)
        {
            trial.Status = "canceled";
            trial.CancelAtPeriodEnd = false;
        }
        await AddAsync(factory, trial);
        var url = $"{Base}/{trial.Id}/trial";
        (await staff.GetAsync("/dashboard/summary")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var before = (await admin.GetFromJsonAsync<PlatformSubscriptionsResponse>(Base))!.Items.Single();
        before.TrialManagement!.Action.Should().Be("reactivate");
        before.TrialManagement.Revision.Should().Be(trial.Revision);
        var request = new { action = "reactivate", days = 7, revision = trial.Revision };
        var response = await admin.PostAsJsonAsync(url, request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var restored = await response.Content.ReadFromJsonAsync<LocalTrialResult>();
        restored!.CurrentPeriodEnd.Should().Be(clock.Now.AddDays(7));
        (await staff.GetAsync("/dashboard/summary")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.PostAsJsonAsync(url, request)).StatusCode.Should().Be(HttpStatusCode.Conflict);

        var item = (await admin.GetFromJsonAsync<PlatformSubscriptionsResponse>(Base + "?status=trialing"))!.Items.Single();
        item.TrialManagement!.Action.Should().Be("extend");
        item.TrialManagement.Revision.Should().NotBe(trial.Revision);
        item.CancelAtPeriodEnd.Should().BeTrue();
        var extension = new { action = "extend", days = 30, item.TrialManagement.Revision };
        var extended = await admin.PostAsJsonAsync(url, extension);
        extended.StatusCode.Should().Be(HttpStatusCode.OK);
        (await extended.Content.ReadFromJsonAsync<LocalTrialResult>())!.CurrentPeriodEnd.Should().Be(clock.Now.AddDays(37));
        (await admin.PostAsJsonAsync(url, extension)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        clock.Now = clock.Now.AddDays(37);
        (await staff.GetAsync("/dashboard/summary")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await factory.WithDbContextAsync(async db =>
        {
            var logs = await db.AuditLogs.IgnoreQueryFilters().Where(l => l.EntityId == trial.Id).ToListAsync();
            logs.Select(l => l.Action).Should().BeEquivalentTo("trial.reactivated", "trial.extended");
            logs.Should().OnlyContain(l => l.ClinicId == trial.ClinicId && l.UserId == Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"));
            var details = JsonSerializer.Deserialize<JsonElement>(logs.Single(l => l.Action == "trial.extended").PayloadJson);
            details.GetProperty("days").GetInt32().Should().Be(30);
            details.GetProperty("newEnd").GetDateTimeOffset().Should().Be(clock.Now);
            details.GetProperty("previousEnd").GetDateTimeOffset().Should().Be(clock.Now.AddDays(-30));
            (await db.OutboxEvents.CountAsync(e => e.EventType.StartsWith("subscription"))).Should().Be(0);
            var worker = new LocalTrialExpirationProcessor(db, new HttpContextAccessor());
            (await worker.ProcessAsync(clock.Now, default)).Should().Be(1);
            var canceled = await db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync();
            canceled.Status.Should().Be("canceled");
            canceled.Plan.Should().Be(trial.Plan);
            canceled.Cycle.Should().Be(trial.Cycle);
        });
    }

    [Fact]
    public async Task RejectsUnauthorizedMalformedAndStaleRequests()
    {
        await using var factory = new ApiTestFactory();
        var trial = ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(3));
        await AddAsync(factory, trial);
        var url = $"{Base}/{trial.Id}/trial";
        var valid = new ManageLocalTrialRequest("extend", 1, trial.Revision);
        using var guest = factory.CreateClient();
        using var staff = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", Password);
        using var admin = await factory.CreateAuthenticatedClientAsync(Platform, Password);
        (await guest.PostAsJsonAsync(url, valid)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await staff.PostAsJsonAsync(url, valid)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        foreach (var invalid in new[] { valid with { Days = 0 }, valid with { Days = 366 }, valid with { Action = "activate" }, valid with { Revision = Guid.Empty } })
            (await admin.PostAsJsonAsync(url, invalid)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PostAsJsonAsync(url, new { action = "extend", days = 1, trial.Revision, clinicId = Guid.NewGuid() })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PostAsJsonAsync(url, valid with { Action = "reactivate" })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await admin.PostAsJsonAsync(url, valid with { Revision = Guid.NewGuid() })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        await factory.WithDbContextAsync(async db =>
        {
            var service = new PlatformSubscriptionsService(db, new FakeTenantProvider(trial.ClinicId), TimeProvider.System);
            await Assert.ThrowsAsync<ForbiddenAccessException>(() => service.ManageTrialAsync(trial.Id, valid, default));
            (await db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync()).Revision.Should().Be(trial.Revision);
            (await db.AuditLogs.IgnoreQueryFilters().AnyAsync(l => l.EntityId == trial.Id)).Should().BeFalse();
        });
    }

    [Fact]
    public async Task ExcludesExternalSubscriptionsMissingDatesDeletedRowsAndOtherStates()
    {
        await using var factory = new ApiTestFactory();
        using var admin = await factory.CreateAuthenticatedClientAsync(Platform, Password);
        var trial = ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(3));
        await AddAsync(factory, trial);
        foreach (var scenario in new[] { "customer", "subscription", "active", "undated", "deleted" })
        {
            await factory.WithDbContextAsync(async db =>
            {
                var row = await db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync();
                row.StripeCustomerId = scenario == "customer" ? "cus_external" : trial.StripeCustomerId;
                row.StripeSubscriptionId = scenario == "subscription" ? "sub_external" : trial.StripeSubscriptionId;
                row.Status = scenario == "active" ? "active" : "trialing";
                row.CurrentPeriodEnd = scenario == "undated" ? null : trial.CurrentPeriodEnd;
                row.DeletedAt = scenario == "deleted" ? DateTimeOffset.UtcNow : null;
                await db.SaveChangesAsync();
            });
            var inventory = await admin.GetFromJsonAsync<PlatformSubscriptionsResponse>(Base);
            inventory!.Items.Should().NotContain(x => x.TrialManagement != null);
            var result = await admin.PostAsJsonAsync($"{Base}/{trial.Id}/trial", new ManageLocalTrialRequest("extend", 7, trial.Revision));
            result.StatusCode.Should().Be(scenario is "active" or "undated" ? HttpStatusCode.Conflict : HttpStatusCode.NotFound);
        }
    }
}
