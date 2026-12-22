using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using HealthManager.Application;
using HealthManager.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace HealthManager.Tests.Integration;

public sealed class TrialHistoryTests
{
    private const string Base = "/platform/subscriptions";
    private const string Route = Base + "/trial-history";
    private const string Password = "ChangeMe123!";

    [Fact]
    public async Task ShowsSuccessfulReactivationAndExtensionWithActorAndDates()
    {
        await using var factory = new ApiTestFactory();
        using var client = await factory.CreateAuthenticatedClientAsync("platform@healthmanager.local", Password);
        var oldEnd = DateTimeOffset.UtcNow.AddDays(-3);
        var trial = ClinicAccessTests.Trial(oldEnd);
        trial.Status = "canceled";
        await factory.WithDbContextAsync(async db =>
        {
            db.ClinicSubscriptions.Add(trial);
            await db.SaveChangesAsync();
        });
        var path = $"{Base}/{trial.Id}/trial";
        var history = $"{Route}?subscriptionId={trial.Id}";
        (await client.GetFromJsonAsync<TrialHistoryResponse>(history))!.Items.Should().BeEmpty();
        var reopen = new ManageLocalTrialRequest("reactivate", 12, trial.Revision);
        using var first = await client.PostAsJsonAsync(path, reopen);
        var restored = (await first.Content.ReadFromJsonAsync<LocalTrialResult>())!.CurrentPeriodEnd;
        (await client.PostAsJsonAsync(path, reopen)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var item = (await client.GetFromJsonAsync<PlatformSubscriptionsResponse>(Base))!.Items.Single();
        using var second = await client.PostAsJsonAsync(path,
            new ManageLocalTrialRequest("extend", 5, item.TrialManagement!.Revision));
        second.StatusCode.Should().Be(HttpStatusCode.OK);

        client.DefaultRequestHeaders.Add("X-Clinic-Id", Guid.NewGuid().ToString());
        using var response = await client.GetAsync(history);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var raw = await response.Content.ReadAsStringAsync();
        raw.Should().NotContain("payloadJson").And.NotContain("local_test_").And.NotContain("@");
        var result = (await response.Content.ReadFromJsonAsync<TrialHistoryResponse>())!;
        result.TotalCount.Should().Be(2);
        result.Items.Should().OnlyContain(x => x.PerformedBy == "Platform Admin");
        result.Items.Select(x => x.Action).Should().Equal("extend", "reactivate");
        result.Items[0].PreviousEnd.Should().Be(restored);
        result.Items[0].NewEnd.Should().Be(restored.AddDays(5));
        result.Items[0].Days.Should().Be(5);
        result.Items[1].Days.Should().Be(12);
        result.Items[1].PreviousEnd.Should().Be(oldEnd);
        result.Items[1].NewEnd.Should().Be(restored);
        var filtered = await client.GetFromJsonAsync<TrialHistoryResponse>(Route + "?action=reactivate&search=%20aUrOra%20");
        filtered!.Items.Single().Id.Should().Be(result.Items[1].Id);
        (await client.GetFromJsonAsync<TrialHistoryResponse>(Route + "?search=%25"))!.TotalCount.Should().Be(0);
    }

    [Fact]
    public async Task ScopesHistoryToLocalSubscriptionAndClinicAndToleratesIncompleteRecords()
    {
        await using var factory = new ApiTestFactory();
        using var client = await factory.CreateAuthenticatedClientAsync("platform@healthmanager.local", Password);
        var trial = ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(30));
        var other = ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(30));
        var external = ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(30));
        await factory.WithDbContextAsync(async db =>
        {
            var clinic = new Clinic { Name = "Outra", Slug = "outra" };
            var third = new Clinic { Name = "Externa", Slug = "externa" };
            db.Clinics.AddRange(clinic, third);
            other.ClinicId = clinic.Id;
            external.ClinicId = third.Id;
            external.StripeCustomerId = "external";
            db.ClinicSubscriptions.AddRange(trial, other, external);
            AuditLog Add(ClinicSubscription target) => db.AuditLogs.Add(new AuditLog
            {
                EntityId = target.Id, ClinicId = target.ClinicId, EntityName = nameof(ClinicSubscription),
                Action = "trial.extended", PayloadJson = "malformed-private"
            }).Entity;
            for (var i = 0; i < 11; i++) Add(trial);
            Add(other).PayloadJson = """{"days":2,"previousEnd":"invalid","newEnd":false,"extra":"private"}""";
            Add(external);
            Add(trial).ClinicId = other.ClinicId;
            Add(trial).EntityName = "OtherEntity";
            Add(trial).Action = "trial.test_seeded";
            Add(trial).DeletedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        });

        var path = $"{Route}?subscriptionId={trial.Id}";
        var page = (await client.GetFromJsonAsync<TrialHistoryResponse>(path))!;
        page.TotalCount.Should().Be(11);
        page.Items.Should().HaveCount(10).And.OnlyContain(x => x.Days == null && x.PerformedBy == null);
        var last = (await client.GetFromJsonAsync<TrialHistoryResponse>(path + "&page=2"))!.Items.Single();
        page.Items.Should().NotContain(x => x.Id == last.Id);
        var all = (await client.GetFromJsonAsync<TrialHistoryResponse>(Route))!;
        all.TotalCount.Should().Be(12);
        using var response = await client.GetAsync(Route + "?search=Outra");
        (await response.Content.ReadAsStringAsync()).Should().NotContain("private");
        var legacy = (await response.Content.ReadFromJsonAsync<TrialHistoryResponse>())!.Items.Single();
        legacy.Days.Should().Be(2);
        legacy.PreviousEnd.Should().BeNull();
        legacy.NewEnd.Should().BeNull();
        (await client.GetAsync($"{Route}?subscriptionId={external.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await factory.WithDbContextAsync(async db =>
        {
            (await db.Clinics.SingleAsync(c => c.Id == other.ClinicId)).DeletedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        });
        (await client.GetAsync($"{Route}?subscriptionId={other.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task RequiresPlatformAdminAndRejectsInvalidOrRepeatedFilters()
    {
        await using var factory = new ApiTestFactory();
        using var guest = factory.CreateClient();
        using var clinic = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", Password);
        using var platform = await factory.CreateAuthenticatedClientAsync("platform@healthmanager.local", Password);
        (await guest.GetAsync(Route)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await clinic.GetAsync(Route)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        foreach (var query in new[] { "action=other", "action=extend&action=reactivate", "page=0",
            "page=1&page=2", "subscriptionId=", "search=a&search=b", "search=" + new string('x', 101) })
            (await platform.GetAsync($"{Route}?{query}")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
