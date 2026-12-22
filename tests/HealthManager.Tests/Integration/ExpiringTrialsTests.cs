using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using HealthManager.Application;
using HealthManager.Domain;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HealthManager.Tests.Integration;

public sealed class ExpiringTrialsTests
{
    private const string Route = "/platform/subscriptions/expiring-trials";
    private const string Password = "ChangeMe123!";
    private sealed class Clock : TimeProvider
    {
        private readonly DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task ReportsOnlyCurrentLocalTrialsWithCumulativeWindowsBeforePaging()
    {
        var clock = new Clock();
        var now = clock.GetUtcNow();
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

            foreach (var days in new[] { 30, 15, 7, 3, 1 })
                Add(now.AddDays(days), $"Aurora {days}");
            Add(now.AddDays(1).AddSeconds(1), "Outra %_").CancelAtPeriodEnd = false;
            Add(now);
            Add(now.AddDays(-1));
            Add(null);
            Add(now.AddDays(30).AddSeconds(1));
            Add(now.AddHours(1)).Status = "canceled";
            Add(now.AddHours(1)).StripeCustomerId = "external";
            Add(now.AddHours(1)).StripeSubscriptionId = "external";
            Add(now.AddHours(1)).DeletedAt = now;
            Add(now.AddHours(1), status: ClinicStatus.Suspended);
            await db.SaveChangesAsync();
        });

        using var response = await client.GetAsync(Route);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await response.Content.ReadAsStringAsync()).Should().NotContain("local_test_");
        var result = (await response.Content.ReadFromJsonAsync<ExpiringTrialsResponse>())!;
        result.CheckedAt.Should().Be(now);
        result.Summary.Should().Be(new ExpiringTrialsSummary(1, 3, 4, 5, 6));
        result.Items.Select(t => t.ClinicName).Should().Equal("Aurora 1", "Outra %_", "Aurora 3", "Aurora 7", "Aurora 15", "Aurora 30");
        result.Items.Should().OnlyContain(t => t.MaskedEmail == null && t.TrialManagement!.Action == "extend");
        foreach (var (days, count) in new[] { (1, 1), (3, 3), (7, 4), (15, 5), (30, 6) })
        {
            var filtered = (await client.GetFromJsonAsync<ExpiringTrialsResponse>($"{Route}?days={days}"))!;
            filtered.TotalCount.Should().Be(count);
            filtered.Items.Should().HaveCount(count);
            filtered.Summary.Should().Be(result.Summary);
        }
        var page = (await client.GetFromJsonAsync<ExpiringTrialsResponse>($"{Route}?search=%20AuRoRa%20&days=7&page=2&pageSize=1"))!;
        page.TotalCount.Should().Be(3);
        page.Summary.Should().Be(new ExpiringTrialsSummary(1, 2, 3, 4, 5));
        page.Items.Single().ClinicName.Should().Be("Aurora 3");
        (await client.GetFromJsonAsync<ExpiringTrialsResponse>($"{Route}?search=%25_"))!.TotalCount.Should().Be(1);
        (await client.GetFromJsonAsync<ExpiringTrialsResponse>($"{Route}?search=ausente"))!.TotalCount.Should().Be(0);
    }

    [Fact]
    public async Task RequiresPlatformAndValidFilters()
    {
        await using var factory = new ApiTestFactory();
        using var admin = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", Password);
        (await admin.GetAsync(Route)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var client = await factory.CreateAuthenticatedClientAsync("platform@healthmanager.local", Password);
        foreach (var query in new[] { "days=2", "days=1&days=3", "page=0", "pageSize=101", "search=a&search=b", "search=" + new string('a', 101) })
            (await client.GetAsync($"{Route}?{query}")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
