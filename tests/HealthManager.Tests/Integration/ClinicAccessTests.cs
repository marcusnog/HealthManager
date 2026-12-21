using System.Net;
using System.Net.Http.Headers;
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

public sealed class ClinicAccessTests
{
    private static readonly Guid ClinicId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private const string Admin = "admin@clinicaaurora.com";
    private const string Password = "ChangeMe123!";

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal static ClinicSubscription Trial(DateTimeOffset? end)
    {
        var trial = new ClinicSubscription
        {
            ClinicId = ClinicId, Status = "trialing", Plan = "profissional", Cycle = "monthly",
            CurrentPeriodEnd = end, CancelAtPeriodEnd = true
        };
        trial.StripeCustomerId = $"local_test_customer_{trial.Id}";
        trial.StripeSubscriptionId = $"local_test_subscription_{trial.Id}";
        return trial;
    }

    [Fact]
    public async Task ExistingSessionIsBlockedAtDeadlineBeforeAndAfterWorkerAndCanRecover()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        await using var factory = new ApiTestFactory
        {
            ConfigureTestServices = services => services.AddSingleton<TimeProvider>(clock)
        };
        var session = await factory.LoginWithSessionAsync(Admin, Password);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        client.DefaultRequestHeaders.Add("X-Clinic-Id", Guid.NewGuid().ToString());
        var trial = Trial(clock.Now.AddMinutes(1));
        await factory.WithDbContextAsync(async db =>
        {
            db.ClinicSubscriptions.Add(trial);
            await db.SaveChangesAsync();
        });

        var response = await client.GetAsync("/auth/clinic-access");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var state = await response.Content.ReadFromJsonAsync<ClinicAccessResponse>();
        state!.Blocked.Should().BeFalse();
        state.TrialEndsAt.Should().Be(trial.CurrentPeriodEnd);
        (await client.GetAsync("/dashboard/summary")).StatusCode.Should().Be(HttpStatusCode.OK);

        clock.Now = trial.CurrentPeriodEnd!.Value;
        (await client.GetFromJsonAsync<ClinicAccessResponse>("/auth/clinic-access"))!.Blocked.Should().BeTrue();
        var denied = await client.GetAsync("/patients");
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        denied.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await denied.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().Should().Be("subscription_required");
        (await client.PostAsJsonAsync("/patients", new { })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsync("/hubs/payments/negotiate?negotiateVersion=1", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await factory.WithDbContextAsync(async db =>
        {
            var worker = new LocalTrialExpirationProcessor(db, new HttpContextAccessor());
            (await worker.ProcessAsync(clock.Now, default)).Should().Be(1);
        });
        (await client.GetAsync("/dashboard/summary")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var refresh = await client.PostAsJsonAsync("/auth/refresh", new { session.RefreshToken });
        refresh.StatusCode.Should().Be(HttpStatusCode.OK);
        var renewed = await refresh.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", renewed.GetProperty("accessToken").GetString());
        (await client.GetAsync("/dashboard/summary")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await factory.WithDbContextAsync(async db =>
        {
            (await db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync()).Status = "active";
            await db.SaveChangesAsync();
        });
        (await client.GetAsync("/dashboard/summary")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task OnlyStaffOfTheExpiredClinicIsBlockedAndLogoutRemainsAvailable()
    {
        await using var factory = new ApiTestFactory();
        await factory.SeedSecondClinicPatientAsync();
        await factory.WithDbContextAsync(async db =>
        {
            var admin = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Email == Admin);
            db.Users.Add(new User { ClinicId = ClinicId, Role = UserRole.Secretary, Email = "secretary@test.local", Name = "Secretaria", PasswordHash = admin.PasswordHash });
            db.Users.Add(new User { ClinicId = Guid.Parse("22222222-2222-2222-2222-222222222222"), Role = UserRole.Admin, Name = "Outra", Email = "other@test.local", PasswordHash = admin.PasswordHash });
            db.ClinicSubscriptions.Add(Trial(DateTimeOffset.UtcNow.AddMinutes(-1)));
            await db.SaveChangesAsync();
        });
        var patient = await factory.WithDbContextAsync(db => db.Patients.IgnoreQueryFilters()
            .Where(p => p.ClinicId == ClinicId).Select(p => new { cpf = p.Cpf, accessToken = p.PatientAccessToken }).FirstAsync());
        using var portal = factory.CreateClient();
        var login = await portal.PostAsJsonAsync("/portal/auth", patient);
        var portalToken = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString();
        portal.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", portalToken);
        (await portal.GetAsync("/portal/me")).StatusCode.Should().Be(HttpStatusCode.OK);

        using var other = await factory.CreateAuthenticatedClientAsync("other@test.local", Password);
        other.DefaultRequestHeaders.Add("X-Clinic-Id", ClinicId.ToString());
        (await other.GetAsync("/patients")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await other.GetFromJsonAsync<ClinicAccessResponse>("/auth/clinic-access"))!.TrialEndsAt.Should().BeNull();
        using var platform = await factory.CreateAuthenticatedClientAsync("platform@healthmanager.local", Password);
        (await platform.GetAsync("/platform/subscriptions")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await platform.GetAsync("/auth/clinic-access")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var client = factory.CreateClient();
        (await client.GetAsync("/auth/clinic-access")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        foreach (var email in new[] { "henrique.lima@clinicaaurora.com", "secretary@test.local" })
        {
            var staff = await factory.LoginWithSessionAsync(email, Password);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", staff.AccessToken);
            (await client.GetAsync("/dashboard/summary")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await client.GetFromJsonAsync<ClinicAccessResponse>("/auth/clinic-access"))!.Blocked.Should().BeTrue();
            (await client.PostAsJsonAsync("/auth/logout", new { staff.RefreshToken })).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }
    }

    [Fact]
    public async Task NonLocalDeletedAndUndatedSubscriptionsDoNotBlock()
    {
        await using var db = TestHelpers.CreateDbContext(new FakeTenantProvider(ClinicId));
        var service = new ClinicAccessService(db, TimeProvider.System);
        var past = DateTimeOffset.UtcNow.AddDays(-1);
        var trial = Trial(past);
        trial.CancelAtPeriodEnd = false;
        db.ClinicSubscriptions.Add(trial);
        await db.SaveChangesAsync();
        (await service.CheckAsync(ClinicId, default)).Blocked.Should().BeTrue();
        var customer = trial.StripeCustomerId;
        var subscription = trial.StripeSubscriptionId;
        foreach (var mutate in new Action[]
        {
            () => trial.StripeCustomerId = "cus_real",
            () => { trial.StripeCustomerId = customer; trial.StripeSubscriptionId = "sub_real"; },
            () => { trial.StripeSubscriptionId = subscription; trial.CurrentPeriodEnd = null; },
            () => { trial.CurrentPeriodEnd = past; trial.DeletedAt = past; }
        })
        {
            mutate();
            await db.SaveChangesAsync();
            (await service.CheckAsync(ClinicId, default)).Blocked.Should().BeFalse();
        }
    }
}
