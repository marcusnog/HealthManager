using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using HealthManager.Application;
using HealthManager.Domain;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HealthManager.Tests.Integration;

public sealed class ExpiredTrialsTests
{
    private const string Route = "/platform/subscriptions/expired-trials";
    private const string Password = "ChangeMe123!";
    private sealed class Clock : TimeProvider
    {
        private readonly DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task ListsExpiredLocalTrialsBySaoPauloDateAndReactivatesOnlyOnConfirmation()
    {
        var clock = new Clock();
        var now = clock.GetUtcNow();
        var offset = TimeSpan.FromHours(-3);
        var midnight = new DateTimeOffset(now.ToOffset(offset).Date, offset);
        await using var factory = new ApiTestFactory
        {
            ConfigureTestServices = services => services.AddSingleton<TimeProvider>(clock)
        };
        using var client = await factory.CreateAuthenticatedClientAsync("platform@healthmanager.local", Password);
        await factory.WithDbContextAsync(async db =>
        {
            ClinicSubscription Add(DateTimeOffset? end, string name = "Aurora", ClinicStatus status = ClinicStatus.Active)
            {
                var clinic = new Clinic { Name = name, Slug = Guid.NewGuid().ToString("N"), Status = status };
                db.Clinics.Add(clinic);
                var trial = ClinicAccessTests.Trial(end);
                trial.ClinicId = clinic.Id;
                db.ClinicSubscriptions.Add(trial);
                return trial;
            }

            Add(now, "Aurora agora");
            Add(midnight, "Aurora hoje").Status = "canceled";
            Add(midnight.AddSeconds(-1), "Outra %_");
            Add(midnight.AddDays(-29), "Aurora limite");
            Add(midnight.AddDays(-29).AddSeconds(-1), "Passado");
            Add(midnight.AddDays(-91), "Antiga");
            Add(now.AddSeconds(1));
            Add(null);
            Add(now.AddHours(-1)).Status = "active";
            Add(now.AddHours(-1)).StripeSubscriptionId = "external";
            Add(now.AddHours(-1)).StripeCustomerId = "external";
            Add(now.AddHours(-1)).DeletedAt = now;
            Add(now.AddHours(-1), status: ClinicStatus.Suspended);
            await db.SaveChangesAsync();
        });

        using var response = await client.GetAsync(Route);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await response.Content.ReadAsStringAsync()).Should().NotContain("local_test_");
        var result = (await response.Content.ReadFromJsonAsync<ExpiredTrialsResponse>())!;
        result.CheckedAt.Should().Be(now);
        result.Items.Select(t => t.ClinicName).Should().Equal("Aurora agora", "Aurora hoje", "Outra %_", "Aurora limite");
        result.Items.Should().OnlyContain(t => t.MaskedEmail == null && t.TrialManagement!.Action == "reactivate");
        foreach (var (days, count) in new[] { (7, 3), (30, 4), (90, 5), (0, 6) })
            (await client.GetFromJsonAsync<ExpiredTrialsResponse>($"{Route}?days={days}"))!.TotalCount.Should().Be(count);

        var day = midnight.AddDays(-1).ToString("yyyy-MM-dd");
        var yesterday = $"{Route}?from={day}&to={day}&search=%25_";
        (await client.GetFromJsonAsync<ExpiredTrialsResponse>(yesterday))!.Items.Single().ClinicName.Should().Be("Outra %_");
        var page = (await client.GetFromJsonAsync<ExpiredTrialsResponse>($"{Route}?search=%20AuRoRa%20&page=2&pageSize=1"))!;
        page.TotalCount.Should().Be(3);
        var item = page.Items.Single();
        item.ClinicName.Should().Be("Aurora hoje");
        var path = $"/platform/subscriptions/{item.Id}/trial";
        var request = new ManageLocalTrialRequest("reactivate", 12, item.TrialManagement!.Revision);
        using var changed = await client.PostAsJsonAsync(path, request);
        changed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await changed.Content.ReadFromJsonAsync<LocalTrialResult>())!.CurrentPeriodEnd.Should().Be(now.AddDays(12));
        (await client.PostAsJsonAsync(path, request)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var after = (await client.GetFromJsonAsync<ExpiredTrialsResponse>(Route))!;
        after.TotalCount.Should().Be(3);
        after.Items.Should().NotContain(t => t.Id == item.Id);
    }

    [Fact]
    public async Task RequiresPlatformAndValidFilters()
    {
        await using var factory = new ApiTestFactory();
        using var admin = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", Password);
        (await admin.GetAsync(Route)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var client = await factory.CreateAuthenticatedClientAsync("platform@healthmanager.local", Password);
        foreach (var query in new[] {
            "days=2", "days=7&days=30", "page=0", "pageSize=101", "search=a&search=b", "search=" + new string('a', 101),
            "from=2026-12-22", "from=2026-12-23&to=2026-12-22", "from=2026-02-30&to=2026-03-02",
            "days=30&from=2026-12-01&to=2026-12-22", "from=&to="
        })
            (await client.GetAsync($"{Route}?{query}")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
