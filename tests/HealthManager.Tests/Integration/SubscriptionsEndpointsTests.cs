using System.Net;
using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Channels;
using FluentAssertions;
using HealthManager.Application;
using HealthManager.Infrastructure.Integrations;
using HealthManager.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using HealthManager.Api;
using Xunit;

namespace HealthManager.Tests.Integration;

public sealed class SubscriptionsEndpointsTests
{
    private const string Email = "new-clinic@example.com";
    private const string Password = "ChangeMe123!";
    private static readonly SubscriptionSignupRequest Signup = new(Email, "essencial", "monthly", Guid.NewGuid());
    private static readonly Guid SeedClinic = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OtherClinic = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static SubscriptionCompleteRequest Complete(string token) => new(token, "Clínica Nova", "Ana", Password);

    [Fact]
    public async Task SandboxWithoutConfigurationIsUnavailable()
    {
        await using var factory = new ApiTestFactory();
        using var client = factory.CreateClient();
        var availability = (await client.GetFromJsonAsync<SubscriptionAvailabilityResponse>("/subscriptions/availability"))!;
        availability.Enabled.Should().BeFalse();
        availability.RegistrationByEmail.Should().BeTrue();
        (await client.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync("/subscriptions/complete", Complete("token"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync("/subscriptions/resend", new SubscriptionResendRequest(Email))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync("/subscriptions/current")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var admin = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", Password);
        (await admin.PostAsync("/subscriptions/sync", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("GET", "/subscriptions/current", true)]
    [InlineData("POST", "/subscriptions/current", false)]
    [InlineData("POST", "/subscriptions/sync", false)]
    [InlineData("POST", "/subscriptions/portal", false)]
    public void RestrictedScreenClaimsAllowOnlyTheCurrentSubscriptionRead(string method, string path, bool allowed)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim(ClaimTypes.Role, UserRole.Admin.ToString()),
                new Claim(Permissions.ClaimType, "screen.restricted")
            ], "fixture"))
        };
        http.Request.Method = method;
        http.Request.Path = path;
        var action = new ActionContext(http, new RouteData(), new ActionDescriptor { EndpointMetadata = [] });
        var filter = new AuthorizationFilterContext(action, []);
        new ScreenAccessFilter().OnAuthorization(filter);
        if (allowed) filter.Result.Should().BeNull();
        else filter.Result.Should().BeOfType<ForbidResult>();
    }

    [Fact]
    public async Task ProductionCurrentReadsLocalTrialOnlyForJwtClinicAdminAndNeverEnablesBilling()
    {
        var gateway = new FakeGateway();
        await using var factory = new ApiTestFactory(subscriptionGateway: gateway, invitationSender: new FakeSender());
        factory.Services.GetRequiredService<IWebHostEnvironment>().EnvironmentName = "Production";
        await SeedOtherAdminAsync(factory);
        var end = DateTimeOffset.UtcNow.AddDays(20);
        var local = ClinicAccessTests.Trial(end);
        await factory.WithDbContextAsync(async db =>
        {
            var seed = await db.Users.IgnoreQueryFilters().SingleAsync(x => x.Email == "admin@clinicaaurora.com");
            db.Users.Add(new User { ClinicId = SeedClinic, Name = "Secretary", Email = "secretary-current@example.test",
                PasswordHash = seed.PasswordHash, Role = UserRole.Secretary });
            db.ClinicSubscriptions.AddRange(local, new ClinicSubscription
            {
                ClinicId = OtherClinic, StripeSubscriptionId = "sub_other", StripeCustomerId = "cus_other",
                Status = "active", Plan = "clinica", Cycle = "annual"
            });
            await db.SaveChangesAsync();
        });

        using var anonymous = factory.CreateClient();
        using var admin = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", Password);
        using var other = await factory.CreateAuthenticatedClientAsync("other-admin@example.com", Password);
        using var doctor = await factory.CreateAuthenticatedClientAsync("henrique.lima@clinicaaurora.com", Password);
        using var platform = await factory.CreateAuthenticatedClientAsync("platform@healthmanager.local", Password);
        using var secretary = await factory.CreateAuthenticatedClientAsync("secretary-current@example.test", Password);
        (await anonymous.GetAsync("/subscriptions/current")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        foreach (var unauthorized in new[] { platform, doctor, secretary })
            (await unauthorized.GetAsync("/subscriptions/current")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var patientCredentials = await factory.WithDbContextAsync(db => db.Patients.IgnoreQueryFilters()
            .Where(p => p.ClinicId == SeedClinic)
            .Select(p => new { cpf = p.Cpf, accessToken = p.PatientAccessToken }).FirstAsync());
        using var patient = factory.CreateClient();
        var patientLogin = await patient.PostAsJsonAsync("/portal/auth", patientCredentials);
        patientLogin.StatusCode.Should().Be(HttpStatusCode.OK);
        var patientToken = (await patientLogin.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString();
        patient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", patientToken);
        (await patient.GetAsync("/subscriptions/current")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        admin.DefaultRequestHeaders.Add("X-Clinic-Id", OtherClinic.ToString());
        other.DefaultRequestHeaders.Add("X-Clinic-Id", SeedClinic.ToString());
        var response = await admin.GetAsync("/subscriptions/current");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await response.Content.ReadFromJsonAsync<CurrentSubscriptionResponse>()).Should()
            .Be(new CurrentSubscriptionResponse("trialing", "profissional", "monthly", end, true, false));
        (await other.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current")).Should()
            .Be(new CurrentSubscriptionResponse("none", null, null, null, false, false));

        (await anonymous.GetFromJsonAsync<SubscriptionAvailabilityResponse>("/subscriptions/availability"))!.Enabled.Should().BeFalse();
        (await anonymous.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await anonymous.PostAsJsonAsync("/subscriptions/complete", Complete("token"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await anonymous.PostAsJsonAsync("/subscriptions/resend", new SubscriptionResendRequest(Email))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Webhook(anonymous, "checkout.session.completed")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.PostAsync("/subscriptions/sync", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.PostAsync("/subscriptions/portal", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        gateway.References.Should().BeEmpty();
        gateway.SubscriptionReads.Should().BeEmpty();
        gateway.PortalCustomer.Should().BeNull();

        await factory.WithDbContextAsync(async db =>
        {
            var stored = await db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync(x => x.Id == local.Id);
            stored.Revision.Should().Be(local.Revision);
            stored.CurrentPeriodEnd = DateTimeOffset.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        });
        (await admin.GetAsync("/subscriptions/current")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await admin.GetAsync("/dashboard/summary")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ProductionCurrentReturnsNoneForMissingMalformedOrDeletedLocalLinks()
    {
        await using var factory = new ApiTestFactory();
        factory.Services.GetRequiredService<IWebHostEnvironment>().EnvironmentName = "Production";
        using var admin = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", Password);
        var missing = new CurrentSubscriptionResponse("none", null, null, null, false, false);
        (await admin.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current")).Should().Be(missing);

        var local = ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(5));
        var customer = local.StripeCustomerId;
        var subscription = local.StripeSubscriptionId;
        local.StripeSubscriptionId = "local_test_subscription_" + Guid.NewGuid();
        await factory.WithDbContextAsync(async db =>
        {
            db.ClinicSubscriptions.Add(local);
            await db.SaveChangesAsync();
        });
        (await admin.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current")).Should().Be(missing);

        await factory.WithDbContextAsync(async db =>
        {
            var stored = await db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync();
            stored.StripeSubscriptionId = subscription;
            stored.StripeCustomerId = "local_test_customer_" + Guid.NewGuid();
            await db.SaveChangesAsync();
        });
        (await admin.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current")).Should().Be(missing);

        await factory.WithDbContextAsync(async db =>
        {
            var stored = await db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync();
            stored.StripeCustomerId = customer;
            stored.DeletedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        });
        (await admin.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current")).Should().Be(missing);

        await factory.WithDbContextAsync(async db =>
        {
            var stored = await db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync();
            stored.DeletedAt = null;
            var clinic = await db.Clinics.IgnoreQueryFilters().SingleAsync(x => x.Id == SeedClinic);
            clinic.DeletedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        });
        (await admin.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current")).Should().Be(missing);
    }

    [Fact]
    public async Task SandboxCurrentAlsoReadsLocalTrialButSyncAndPortalNeverUseItsIdentifiers()
    {
        var gateway = new FakeGateway();
        await using var factory = new ApiTestFactory(subscriptionGateway: gateway, invitationSender: new FakeSender());
        var local = ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(15));
        await factory.WithDbContextAsync(async db =>
        {
            db.ClinicSubscriptions.Add(local);
            await db.SaveChangesAsync();
        });
        using var admin = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", Password);
        (await admin.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current")).Should()
            .Be(new CurrentSubscriptionResponse(local.Status, local.Plan, local.Cycle, local.CurrentPeriodEnd, true, false, true, Mode: "test", TrialDays: 7));
        var synced = await admin.PostAsync("/subscriptions/sync", null);
        synced.StatusCode.Should().Be(HttpStatusCode.OK);
        (await synced.Content.ReadFromJsonAsync<CurrentSubscriptionResponse>())!.Should()
            .Be(new CurrentSubscriptionResponse(local.Status, local.Plan, local.Cycle, local.CurrentPeriodEnd, true, false, true, Mode: "test", TrialDays: 7));
        (await admin.PostAsync("/subscriptions/portal", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        gateway.SubscriptionReads.Should().BeEmpty();
        gateway.PortalCustomer.Should().BeNull();
    }

    [Fact]
    public async Task ManualSyncRequiresAdminAndLimitsEachJwtClinicIndependentlyWithoutProviderForLegacyClinics()
    {
        var gateway = new FakeGateway();
        await using var factory = new ApiTestFactory(subscriptionGateway: gateway, invitationSender: new FakeSender());
        using var anonymous = factory.CreateClient();
        using var doctor = await factory.CreateAuthenticatedClientAsync("henrique.lima@clinicaaurora.com", Password);
        using var platform = await factory.CreateAuthenticatedClientAsync("platform@healthmanager.local", Password);
        (await anonymous.PostAsync("/subscriptions/sync", null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await doctor.PostAsync("/subscriptions/sync", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await platform.PostAsync("/subscriptions/sync", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        await SeedOtherAdminAsync(factory);
        using var admin = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", Password);
        admin.DefaultRequestHeaders.Add("X-Clinic-Id", OtherClinic.ToString());
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var response = await admin.PostAsync("/subscriptions/sync", null);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await response.Content.ReadFromJsonAsync<CurrentSubscriptionResponse>())!.Should().Be(new CurrentSubscriptionResponse("none", null, null, null, false, false, Mode: "test"));
        }
        (await admin.PostAsync("/subscriptions/sync", null)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        using var other = await factory.CreateAuthenticatedClientAsync("other-admin@example.com", Password);
        other.DefaultRequestHeaders.Add("X-Clinic-Id", SeedClinic.ToString());
        (await other.PostAsync("/subscriptions/sync", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        gateway.SubscriptionReads.Should().BeEmpty();
    }

    [Fact]
    public async Task ManualSyncRecoversRestrictedClinicAndPreservesScheduledCancellationAndOtherTenant()
    {
        var periodEnd = DateTimeOffset.UtcNow.AddDays(30);
        var gateway = new FakeGateway
        {
            ReadOverride = (_, _) => Task.FromResult<SubscriptionState?>(new("sub_test", "cus_test", "active", "profissional", "annual", periodEnd, true, false))
        };
        await using var factory = new ApiTestFactory(subscriptionGateway: gateway, invitationSender: new FakeSender());
        await SeedOtherAdminAsync(factory);
        await SeedSubscriptionAsync(factory, "unpaid");
        var pendingRevision = Guid.NewGuid();
        var otherRevision = Guid.NewGuid();
        await factory.WithDbContextAsync(async db =>
        {
            db.ClinicSubscriptions.Add(new ClinicSubscription
            {
                ClinicId = OtherClinic, StripeSubscriptionId = "sub_other", StripeCustomerId = "cus_other", Status = "past_due",
                Plan = "clinica", Cycle = "monthly", Revision = otherRevision
            });
            db.PendingSubscriptionSignups.Add(new PendingSubscriptionSignup
            {
                AdminEmail = "pending@example.com", Plan = "essencial", Cycle = "monthly", PaidAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(24), StripeSubscriptionId = "sub_test", StripeCustomerId = "cus_test",
                StripeStatus = "unpaid", Revision = pendingRevision
            });
            await db.SaveChangesAsync();
        });
        using var admin = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", Password);
        admin.DefaultRequestHeaders.Add("X-Clinic-Id", OtherClinic.ToString());
        (await admin.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current"))!.Status.Should().Be("unpaid");
        gateway.SubscriptionReads.Should().BeEmpty();
        (await admin.GetAsync("/patients")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var response = await admin.PostAsync("/subscriptions/sync", null);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var synced = (await response.Content.ReadFromJsonAsync<CurrentSubscriptionResponse>())!;
        synced.Should().Be(new CurrentSubscriptionResponse("active", "profissional", "annual", periodEnd, true, true, Mode: "test"));
        (await admin.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current"))!.Should().Be(synced);
        (await admin.GetAsync("/patients")).StatusCode.Should().Be(HttpStatusCode.OK);
        gateway.SubscriptionReads.Should().ContainSingle().Which.Should().Be("sub_test");
        await factory.WithDbContextAsync(async db =>
        {
            var other = await db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync(x => x.ClinicId == OtherClinic);
            other.Revision.Should().Be(otherRevision);
            other.Status.Should().Be("past_due");
            var pending = await db.PendingSubscriptionSignups.SingleAsync();
            pending.Revision.Should().Be(pendingRevision);
            pending.StripeStatus.Should().Be("unpaid");
        });
    }

    [Theory]
    [InlineData("null", HttpStatusCode.BadGateway)]
    [InlineData("exception", HttpStatusCode.BadGateway)]
    [InlineData("timeout", HttpStatusCode.GatewayTimeout)]
    [InlineData("livemode", HttpStatusCode.BadGateway)]
    [InlineData("customer", HttpStatusCode.BadGateway)]
    [InlineData("subscription", HttpStatusCode.BadGateway)]
    [InlineData("plan", HttpStatusCode.BadGateway)]
    [InlineData("cycle", HttpStatusCode.BadGateway)]
    [InlineData("status", HttpStatusCode.BadGateway)]
    public async Task ManualSyncInvalidProviderResultPreservesExistingStateAndAccess(string scenario, HttpStatusCode expected)
    {
        var valid = new SubscriptionState("sub_test", "cus_test", "active", "essencial", "monthly", DateTimeOffset.UtcNow, false, false);
        var gateway = new FakeGateway
        {
            ReadOverride = (_, _) => scenario switch
            {
                "exception" => Task.FromException<SubscriptionState?>(new HttpRequestException("private-provider-detail")),
                "timeout" => Task.FromException<SubscriptionState?>(new TaskCanceledException("private-provider-detail")),
                _ => Task.FromResult<SubscriptionState?>(scenario switch
                {
                    "null" => null,
                    "livemode" => valid with { Livemode = true },
                    "customer" => valid with { CustomerId = "cus_other" },
                    "subscription" => valid with { SubscriptionId = "sub_other" },
                    "plan" => valid with { Plan = "unknown" },
                    "cycle" => valid with { Cycle = "unknown" },
                    "status" => valid with { Status = "unknown" },
                    _ => valid
                })
            }
        };
        await using var factory = new ApiTestFactory(subscriptionGateway: gateway, invitationSender: new FakeSender());
        var revision = await SeedSubscriptionAsync(factory, "unpaid");
        using var admin = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", Password);
        var response = await admin.PostAsync("/subscriptions/sync", null);
        response.StatusCode.Should().Be(expected);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("private-provider-detail");
        (await admin.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current"))!.Status.Should().Be("unpaid");
        (await admin.GetAsync("/patients")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await factory.WithDbContextAsync(async db => (await db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync()).Revision.Should().Be(revision));
    }

    [Fact]
    public async Task ConcurrentWebhookWinsOverManualSyncUsingRevision()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SubscriptionState?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var active = new SubscriptionState("sub_test", "cus_test", "active", "essencial", "monthly", DateTimeOffset.UtcNow.AddMonths(1), false, false);
        var gateway = new FakeGateway
        {
            ReadOverride = (_, _) =>
            {
                if (Interlocked.Increment(ref calls) != 1) return Task.FromResult<SubscriptionState?>(active);
                started.SetResult();
                return release.Task;
            }
        };
        await using var factory = new ApiTestFactory(subscriptionGateway: gateway, invitationSender: new FakeSender());
        await SeedSubscriptionAsync(factory, "unpaid");
        using var admin = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", Password);
        using var anonymous = factory.CreateClient();
        var sync = admin.PostAsync("/subscriptions/sync", null);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            (await Webhook(anonymous, "customer.subscription.updated")).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally { release.TrySetResult(active with { Status = "canceled" }); }
        (await sync).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await admin.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current"))!.Status.Should().Be("active");
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("unpaid")]
    public async Task ClinicAccessReportsStripeRestrictionToAllStaffAndKeepsCurrentAvailable(string status)
    {
        await using var factory = new ApiTestFactory(subscriptionGateway: new FakeGateway(), invitationSender: new FakeSender());
        await SeedSubscriptionAsync(factory, status);
        await factory.WithDbContextAsync(async db =>
        {
            var seed = await db.Users.IgnoreQueryFilters().SingleAsync(x => x.Email == "admin@clinicaaurora.com");
            db.Users.Add(new User { ClinicId = SeedClinic, Name = "Secretary", Email = "secretary@example.com", PasswordHash = seed.PasswordHash, Role = UserRole.Secretary });
            await db.SaveChangesAsync();
        });

        foreach (var email in new[] { "admin@clinicaaurora.com", "henrique.lima@clinicaaurora.com", "secretary@example.com" })
        {
            using var staff = await factory.CreateAuthenticatedClientAsync(email, Password);
            var access = (await staff.GetFromJsonAsync<ClinicAccessResponse>("/auth/clinic-access"))!;
            access.Blocked.Should().BeTrue(email);
            access.TrialEndsAt.Should().BeNull();
            access.TrialReminderDays.Should().BeNull();
        }

        using var admin = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", Password);
        (await admin.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current"))!.Status.Should().Be(status);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    public async Task ClinicAccessDoesNotBlockRegularStripeStatus(string status)
    {
        await using var factory = new ApiTestFactory(subscriptionGateway: new FakeGateway(), invitationSender: new FakeSender());
        await SeedSubscriptionAsync(factory, status);
        using var admin = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", Password);
        (await admin.GetFromJsonAsync<ClinicAccessResponse>("/auth/clinic-access"))!.Blocked.Should().BeFalse();
    }

    [Fact]
    public async Task ClinicAccessRestrictionDoesNotReachAnotherClinic()
    {
        await using var factory = new ApiTestFactory(subscriptionGateway: new FakeGateway(), invitationSender: new FakeSender());
        await SeedOtherAdminAsync(factory);
        await SeedSubscriptionAsync(factory, "canceled");
        using var other = await factory.CreateAuthenticatedClientAsync("other-admin@example.com", Password);
        other.DefaultRequestHeaders.Add("X-Clinic-Id", SeedClinic.ToString());
        (await other.GetFromJsonAsync<ClinicAccessResponse>("/auth/clinic-access"))!.Blocked.Should().BeFalse();
    }

    [Fact]
    public async Task ClinicAccessDoesNotBlockWhenGatewayIsDisabled()
    {
        await using var factory = new ApiTestFactory();
        await SeedSubscriptionAsync(factory, "canceled");
        using var admin = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", Password);
        (await admin.GetFromJsonAsync<ClinicAccessResponse>("/auth/clinic-access"))!.Blocked.Should().BeFalse();
    }

    [Fact]
    public async Task ClinicAccessUnblocksAfterSyncToActive()
    {
        await using var factory = new ApiTestFactory(subscriptionGateway: new FakeGateway(), invitationSender: new FakeSender());
        await SeedSubscriptionAsync(factory, "unpaid");
        using var admin = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", Password);
        (await admin.GetFromJsonAsync<ClinicAccessResponse>("/auth/clinic-access"))!.Blocked.Should().BeTrue();
        (await admin.PostAsync("/subscriptions/sync", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.GetFromJsonAsync<ClinicAccessResponse>("/auth/clinic-access"))!.Blocked.Should().BeFalse();
    }

    [Theory]
    [InlineData("network", HttpStatusCode.BadGateway)]
    [InlineData("invalid", HttpStatusCode.BadGateway)]
    [InlineData("timeout", HttpStatusCode.GatewayTimeout)]
    [InlineData("canceled", HttpStatusCode.GatewayTimeout)]
    public async Task PortalProviderFailureReturnsNeutralGatewayError(string scenario, HttpStatusCode expected)
    {
        var gateway = new FakeGateway
        {
            PortalOverride = (_, _) => Task.FromException<string>(scenario switch
            {
                "network" => new HttpRequestException("private-provider-detail"),
                "invalid" => new InvalidOperationException("private-provider-detail"),
                "timeout" => new TimeoutException("private-provider-detail"),
                _ => new TaskCanceledException("private-provider-detail")
            })
        };
        await using var factory = new ApiTestFactory(subscriptionGateway: gateway, invitationSender: new FakeSender());
        await SeedSubscriptionAsync(factory, "unpaid");
        using var admin = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", Password);
        var response = await admin.PostAsync("/subscriptions/portal", null);
        response.StatusCode.Should().Be(expected);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("private-provider-detail");
    }

    [Fact]
    public async Task PortalLimitsEachClinicIndependentlyFromSyncAndKeepsMissingLinkNotFound()
    {
        var gateway = new FakeGateway();
        await using var factory = new ApiTestFactory(subscriptionGateway: gateway, invitationSender: new FakeSender());
        await SeedOtherAdminAsync(factory);
        await SeedSubscriptionAsync(factory, "unpaid");
        using var admin = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", Password);
        for (var attempt = 0; attempt < 5; attempt++)
            (await admin.PostAsync("/subscriptions/portal", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.PostAsync("/subscriptions/portal", null)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await admin.PostAsync("/subscriptions/sync", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        using var other = await factory.CreateAuthenticatedClientAsync("other-admin@example.com", Password);
        (await other.PostAsync("/subscriptions/portal", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ProductionPortalIsNotFoundWithoutCallingGateway()
    {
        var gateway = new FakeGateway();
        await using var factory = new ApiTestFactory(subscriptionGateway: gateway, invitationSender: new FakeSender());
        await SeedSubscriptionAsync(factory, "unpaid");
        using var admin = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", Password);
        factory.Services.GetRequiredService<IWebHostEnvironment>().EnvironmentName = "Production";
        (await admin.PostAsync("/subscriptions/portal", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        gateway.PortalCustomer.Should().BeNull();
    }

    private static async Task SeedOtherAdminAsync(ApiTestFactory factory)
    {
        await factory.SeedSecondClinicPatientAsync();
        await factory.WithDbContextAsync(async db =>
        {
            var seed = await db.Users.IgnoreQueryFilters().SingleAsync(x => x.Email == "admin@clinicaaurora.com");
            db.Users.Add(new User { ClinicId = OtherClinic, Name = "Other admin", Email = "other-admin@example.com", PasswordHash = seed.PasswordHash, Role = UserRole.Admin });
            await db.SaveChangesAsync();
        });
    }

    private static Task<Guid> SeedSubscriptionAsync(ApiTestFactory factory, string status) => factory.WithDbContextAsync(async db =>
    {
        var subscription = new ClinicSubscription
        {
            ClinicId = SeedClinic, StripeSubscriptionId = "sub_test", StripeCustomerId = "cus_test", Status = status, Plan = "essencial", Cycle = "monthly"
        };
        db.ClinicSubscriptions.Add(subscription);
        await db.SaveChangesAsync();
        return subscription.Revision;
    });

    [Fact]
    public async Task PaidCheckoutWithConflictingUserDoesNotAttachOrReplaceThatUser()
    {
        var gateway = new FakeGateway();
        var sender = new FakeSender();
        await using var factory = new ApiTestFactory(subscriptionGateway: gateway, invitationSender: sender);
        using var client = factory.CreateClient();
        var invitation = await PayAndReceiveAsync(client, sender);
        var existingId = Guid.NewGuid();
        await factory.WithDbContextAsync(async db =>
        {
            db.Users.Add(new User
            {
                Id = existingId, ClinicId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
                Name = "Existing user", Email = Email, PasswordHash = "existing hash", Role = UserRole.Secretary
            });
            await db.SaveChangesAsync();
        });
        for (var retry = 0; retry < 2; retry++)
        {
            var response = await client.PostAsJsonAsync("/subscriptions/complete", Complete(invitation.Token));
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await response.Content.ReadAsStringAsync()).Should().NotContain(Email);
        }
        await factory.WithDbContextAsync(async db =>
        {
            (await db.ClinicSubscriptions.IgnoreQueryFilters().CountAsync()).Should().Be(0);
            var existing = await db.Users.IgnoreQueryFilters().SingleAsync(x => x.Email == Email);
            existing.Id.Should().Be(existingId);
            existing.Role.Should().Be(UserRole.Secretary);
            existing.PasswordHash.Should().Be("existing hash");
            var pending = await db.PendingSubscriptionSignups.SingleAsync();
            pending.PaidAt.Should().NotBeNull();
            pending.ConsumedAt.Should().BeNull();
        });
    }

    [Fact]
    public async Task DelayedPaidWebhookCanInviteAfterCheckoutExpiry()
    {
        var gateway = new FakeGateway();
        var sender = new FakeSender();
        await using var factory = new ApiTestFactory(subscriptionGateway: gateway, invitationSender: sender);
        using var client = factory.CreateClient();
        (await client.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.OK);
        await factory.WithDbContextAsync(async db =>
        {
            var signup = await db.PendingSubscriptionSignups.SingleAsync();
            signup.CreatedAt = DateTimeOffset.UtcNow.AddHours(-3);
            await db.SaveChangesAsync();
        });
        (await client.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Webhook(client, "checkout.session.completed")).StatusCode.Should().Be(HttpStatusCode.OK);
        var invitation = await sender.ReceiveAsync();
        await WaitForSentAsync(factory);
        (await client.PostAsJsonAsync("/subscriptions/complete", Complete(invitation.Token))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        using var admin = await factory.CreateAuthenticatedClientAsync(Email, Password);
        (await admin.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current"))!.Status.Should().Be("active");
    }

    [Fact]
    public async Task OnlySameBrowserAttemptCanRetryCheckoutAndExpiryAllowsNewReference()
    {
        var gateway = new FakeGateway();
        await using var factory = new ApiTestFactory(subscriptionGateway: gateway, invitationSender: new FakeSender());
        using var client = factory.CreateClient();
        (await client.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.OK);
        var firstReference = gateway.Reference;
        (await client.PostAsJsonAsync("/subscriptions/signups", Signup with { AttemptId = Guid.NewGuid() })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/subscriptions/signups", Signup with { AttemptId = null })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.OK);
        gateway.References.Should().HaveCount(2).And.OnlyContain(x => x == firstReference);
        gateway.Paid = false;
        (await Webhook(client, "checkout.session.expired")).StatusCode.Should().Be(HttpStatusCode.OK);
        await factory.WithDbContextAsync(async db =>
        {
            var pending = await db.PendingSubscriptionSignups.SingleAsync();
            pending.ClosedAt.Should().NotBeNull();
            pending.ResumeAttemptDigest.Should().BeNull();
        });
        (await client.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.OK);
        gateway.Reference.Should().NotBe(firstReference);
    }

    [Fact]
    public async Task VerifiedPaymentSendsInvitationBeforeTenantAndOnlyItsCompletionCreatesClinic()
    {
        var gateway = new FakeGateway();
        var sender = new FakeSender();
        await using var factory = new ApiTestFactory(subscriptionGateway: gateway, invitationSender: sender);
        using var client = factory.CreateClient();
        (await client.GetFromJsonAsync<SubscriptionAvailabilityResponse>("/subscriptions/availability"))!.Enabled.Should().BeTrue();
        (await client.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Webhook(client, "checkout.session.completed", "invalid")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        gateway.Paid = false;
        (await Webhook(client, "checkout.session.completed")).StatusCode.Should().Be(HttpStatusCode.OK);
        gateway.Paid = true;
        gateway.CheckoutEmail = "different@example.com";
        (await Webhook(client, "checkout.session.completed")).StatusCode.Should().Be(HttpStatusCode.OK);
        gateway.CheckoutEmail = Email;
        await factory.WithDbContextAsync(async db => (await db.PendingSubscriptionSignups.SingleAsync()).PaidAt.Should().BeNull());
        (await Webhook(client, "invoice.paid")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Webhook(client, "checkout.session.completed")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Webhook(client, "checkout.session.completed")).StatusCode.Should().Be(HttpStatusCode.OK);
        var mail = await sender.ReceiveAsync();
        mail.Email.Should().Be(Email);
        mail.ExpiresAt.Should().BeAfter(DateTimeOffset.UtcNow.AddHours(23));
        await WaitForSentAsync(factory);
        await factory.WithDbContextAsync(async db =>
        {
            (await db.ClinicSubscriptions.IgnoreQueryFilters().CountAsync()).Should().Be(0);
            (await db.Users.IgnoreQueryFilters().AnyAsync(u => u.Email == Email)).Should().BeFalse();
            var pending = await db.PendingSubscriptionSignups.SingleAsync();
            pending.PaidAt.Should().NotBeNull();
            pending.ConsumedAt.Should().BeNull();
            pending.StripeCheckoutSessionId.Should().Be("cs_test");
            pending.StripeCustomerId.Should().Be("cus_test");
            pending.StripeSubscriptionId.Should().Be("sub_test");
            pending.InvitationAttempts.Should().Be(1);
            pending.ResumeAttemptDigest.Should().BeNull();
            pending.InvitationNextAttemptAt.Should().BeNull();
        });
        (await client.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        gateway.References.Should().ContainSingle();
        (await client.PostAsJsonAsync("/subscriptions/complete", Complete("invalid-token"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/subscriptions/complete", Complete(mail.Token))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PostAsJsonAsync("/subscriptions/complete", Complete(mail.Token))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await factory.WithDbContextAsync(async db =>
        {
            (await db.ClinicSubscriptions.IgnoreQueryFilters().CountAsync()).Should().Be(1);
            var pending = await db.PendingSubscriptionSignups.SingleAsync();
            pending.ConsumedAt.Should().NotBeNull();
            pending.ClosedAt.Should().NotBeNull();
            pending.InvitationVersion.Should().BeNull();
            (await db.Users.IgnoreQueryFilters().CountAsync(u => u.Email == Email && u.Role == UserRole.Admin)).Should().Be(1);
        });
        using var admin = await factory.CreateAuthenticatedClientAsync(Email, Password);
        admin.DefaultRequestHeaders.Add("X-Clinic-Id", "11111111-1111-1111-1111-111111111111");
        var current = (await admin.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current"))!;
        current.Status.Should().Be("active");
        current.Plan.Should().Be("essencial");
        (await admin.PostAsync("/subscriptions/portal", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        gateway.PortalCustomer.Should().Be("cus_test");
        gateway.Status = "past_due";
        (await Webhook(client, "invoice.payment_failed")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.GetAsync("/patients")).StatusCode.Should().Be(HttpStatusCode.OK);
        gateway.Status = "active";
        gateway.CancelAtPeriodEnd = true;
        (await Webhook(client, "customer.subscription.updated")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current"))!.CancelAtPeriodEnd.Should().BeTrue();
        gateway.Status = "canceled";
        (await Webhook(client, "customer.subscription.deleted")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Webhook(client, "invoice.paid")).StatusCode.Should().Be(HttpStatusCode.OK);
        var restricted = await admin.GetAsync("/patients");
        restricted.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await restricted.Content.ReadAsStringAsync()).Should().Contain("subscription_required");
        (await admin.PostAsync("/hubs/payments/negotiate?negotiateVersion=1", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await admin.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current"))!.Status.Should().Be("canceled");
        (await admin.PostAsync("/subscriptions/portal", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        using var legacy = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", Password);
        (await legacy.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current"))!.Status.Should().Be("none");
        (await legacy.GetAsync("/patients")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await legacy.PostAsync("/subscriptions/portal", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ResendReusesValidInvitationAndRotatesExpiredVersionWithUniformAcceptedResponse()
    {
        var gateway = new FakeGateway();
        var sender = new FakeSender();
        await using var factory = new ApiTestFactory(subscriptionGateway: gateway, invitationSender: sender);
        using var client = factory.CreateClient();
        var initial = await PayAndReceiveAsync(client, sender);
        await WaitForSentAsync(factory);
        var originalVersion = await factory.WithDbContextAsync(async db => (await db.PendingSubscriptionSignups.SingleAsync()).InvitationVersion);
        (await client.PostAsJsonAsync("/subscriptions/resend", new SubscriptionResendRequest("unknown@example.com"))).StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await client.PostAsJsonAsync("/subscriptions/resend", new SubscriptionResendRequest(Email))).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await factory.WithDbContextAsync(async db =>
        {
            var pending = await db.PendingSubscriptionSignups.SingleAsync();
            pending.InvitationNextAttemptAt.Should().BeNull();
            pending.InvitationLastRequestedAt = DateTimeOffset.UtcNow.AddMinutes(-6);
            await db.SaveChangesAsync();
        });
        (await client.PostAsJsonAsync("/subscriptions/resend", new SubscriptionResendRequest(Email))).StatusCode.Should().Be(HttpStatusCode.Accepted);
        var repeated = await sender.ReceiveAsync();
        repeated.ExpiresAt.Should().Be(initial.ExpiresAt);
        await WaitForSentAsync(factory);
        await factory.WithDbContextAsync(async db =>
        {
            var pending = await db.PendingSubscriptionSignups.SingleAsync();
            pending.InvitationVersion.Should().Be(originalVersion);
            pending.InvitationExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            pending.InvitationLastRequestedAt = DateTimeOffset.UtcNow.AddMinutes(-6);
            await db.SaveChangesAsync();
        });
        (await client.PostAsJsonAsync("/subscriptions/resend", new SubscriptionResendRequest(Email))).StatusCode.Should().Be(HttpStatusCode.Accepted);
        var renewed = await sender.ReceiveAsync();
        await WaitForSentAsync(factory);
        (await client.PostAsJsonAsync("/subscriptions/complete", Complete(initial.Token))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/subscriptions/complete", Complete(renewed.Token))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task InvitationDeliveryFailureIsRetriedAndCancellationBeforeCompletionBlocksCreation()
    {
        var gateway = new FakeGateway();
        var sender = new FakeSender { FailuresRemaining = 1 };
        await using var factory = new ApiTestFactory(subscriptionGateway: gateway, invitationSender: sender);
        using var client = factory.CreateClient();
        (await client.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Webhook(client, "checkout.session.completed")).StatusCode.Should().Be(HttpStatusCode.OK);
        await WaitUntilAsync(async () => await factory.WithDbContextAsync(async db =>
        {
            var p = await db.PendingSubscriptionSignups.SingleAsync();
            return p.InvitationAttempts == 1 && p.InvitationLeaseUntil == null;
        }));
        await factory.WithDbContextAsync(async db =>
        {
            var p = await db.PendingSubscriptionSignups.SingleAsync();
            p.InvitationSentAt.Should().BeNull();
            p.InvitationNextAttemptAt.Should().BeAfter(p.UpdatedAt);
            p.InvitationNextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();
        });
        var invitation = await sender.ReceiveAsync();
        await WaitForSentAsync(factory);
        gateway.Status = "canceled";
        (await Webhook(client, "customer.subscription.deleted")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/subscriptions/complete", Complete(invitation.Token))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await factory.WithDbContextAsync(async db =>
        {
            var p = await db.PendingSubscriptionSignups.SingleAsync();
            p.InvitationAttempts.Should().Be(2);
            p.StripeStatus.Should().Be("canceled");
            p.PaidAt.Should().NotBeNull();
            p.ClosedAt.Should().NotBeNull();
            p.InvitationVersion.Should().BeNull();
            (await db.ClinicSubscriptions.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        });
        var previousReference = gateway.Reference;
        (await client.PostAsJsonAsync("/subscriptions/signups", Signup with { AttemptId = Guid.NewGuid() })).StatusCode.Should().Be(HttpStatusCode.OK);
        gateway.Reference.Should().NotBe(previousReference);
    }

    private static async Task<Mail> PayAndReceiveAsync(HttpClient client, FakeSender sender)
    {
        (await client.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Webhook(client, "checkout.session.completed")).StatusCode.Should().Be(HttpStatusCode.OK);
        return await sender.ReceiveAsync();
    }

    private static Task WaitForSentAsync(ApiTestFactory factory) => WaitUntilAsync(async () => await factory.WithDbContextAsync(async db =>
    {
        var p = await db.PendingSubscriptionSignups.SingleAsync();
        return p.InvitationSentAt.HasValue && p.InvitationNextAttemptAt == null && p.InvitationLeaseUntil == null;
    }));

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (!await predicate()) await Task.Delay(100, timeout.Token);
    }

    private static Task<HttpResponseMessage> Webhook(HttpClient client, string type, string signature = "valid")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/stripe/subscriptions")
        {
            Content = new StringContent(type, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("Stripe-Signature", signature);
        return client.SendAsync(request);
    }

    private sealed record Mail(string Email, string Token, DateTimeOffset ExpiresAt);

    private sealed class FakeSender : ISubscriptionInvitationSender
    {
        private readonly Channel<Mail> messages = Channel.CreateUnbounded<Mail>();
        public int FailuresRemaining { get; set; }
        public Task SendAsync(string recipient, string plan, string cycle, string token, DateTimeOffset expiresAt, InvitationTrial? trial, CancellationToken ct)
        {
            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                throw new InvalidOperationException("Simulated delivery error.");
            }
            return messages.Writer.WriteAsync(new Mail(recipient, token, expiresAt), ct).AsTask();
        }
        public async Task<Mail> ReceiveAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            return await messages.Reader.ReadAsync(timeout.Token);
        }
    }

    [Fact]
    public async Task StagingRequiresOptInAndOnlyAcceptsItsSenderBeforeCreatingCheckout()
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationManager
        {
            ["SUBSCRIPTION_SMTP_FROM"] = Email, ["SUBSCRIPTION_SMTP_PORT"] = "587",
            ["SUBSCRIPTION_SMTP_HOST"] = "smtp.example.invalid", ["SUBSCRIPTION_SMTP_USERNAME"] = Email,
            ["SUBSCRIPTION_SMTP_PASSWORD"] = "fixture", ["STRIPE_SANDBOX_SECRET_KEY"] = "sk_test_fixture",
            ["STRIPE_SUBSCRIPTIONS_WEBHOOK_SECRET"] = "whsec_fixture",
            ["STRIPE_SUBSCRIPTIONS_FRONTEND_ORIGIN"] = "http://127.0.0.1:3021"
        };
        var environment = new SandboxHost { EnvironmentName = "Staging" };
        bool Enabled() => StripeSubscriptionOptions.FromConfiguration(config, environment).Enabled;
        Enabled().Should().BeFalse();
        config["STRIPE_SUBSCRIPTIONS_STAGING_ENABLED"] = "true";
        Enabled().Should().BeTrue();
        environment.EnvironmentName = "Production";
        Enabled().Should().BeFalse();
        environment.EnvironmentName = "Staging";
        var opts = SubscriptionInvitationOptions.FromConfiguration(config, "Staging");
        opts.AllowLocalPickup.Should().BeFalse();
        config["SUBSCRIPTION_SMTP_PASSWORD"] = null;
        Enabled().Should().BeFalse();
        var sender = new SubscriptionInvitationSender(opts);
        sender.AllowsRecipient(Email.ToUpperInvariant()).Should().BeTrue();
        const string other = "other@example.invalid";
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sender.SendAsync(other, "essencial", "monthly", "fixture", DateTimeOffset.UtcNow.AddHours(1), null, default));
        var gateway = new FakeGateway();
        await using var factory = new ApiTestFactory(subscriptionGateway: gateway, invitationSender: sender);
        using var client = factory.CreateClient();
        (await client.PostAsJsonAsync("/subscriptions/signups", Signup with { AdminEmail = other })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/subscriptions/resend", new SubscriptionResendRequest(other))).StatusCode.Should().Be(HttpStatusCode.Accepted);
        gateway.References.Should().BeEmpty();
        (await client.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.OK);
        gateway.References.Should().ContainSingle();
    }

    private sealed class SandboxHost : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Staging";
        public string ApplicationName { get; set; } = "HealthManager";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    private sealed class FakeGateway : ISubscriptionGateway
    {
        public bool Enabled => true;
        public Guid Reference { get; private set; }
        public List<Guid> References { get; } = [];
        public bool Paid { get; set; } = true;
        public string CheckoutEmail { get; set; } = Email;
        public string Status { get; set; } = "active";
        public bool CancelAtPeriodEnd { get; set; }
        public string? PortalCustomer { get; private set; }
        public ConcurrentQueue<string> SubscriptionReads { get; } = new();
        public Func<string, CancellationToken, Task<SubscriptionState?>>? ReadOverride { get; set; }
        public Func<string, CancellationToken, Task<string>>? PortalOverride { get; set; }
        public Task<CheckoutSession> CreateCheckoutAsync(Guid reference, string adminEmail, string plan, string cycle, int trialDays, DateTimeOffset expiresAt, CancellationToken ct)
        {
            Reference = reference;
            References.Add(reference);
            return Task.FromResult(new CheckoutSession("cs_test", "https://checkout.stripe.test/session"));
        }
        public Task<SubscriptionWebhook?> ParseWebhookAsync(string body, string signature, CancellationToken ct)
        {
            if (signature != "valid") throw new UnauthorizedAccessException();
            return Task.FromResult<SubscriptionWebhook?>(new(body, body.StartsWith("checkout") ? "cs_test" : "sub_test", false));
        }
        public Task<SubscriptionCheckout?> GetCheckoutAsync(string checkoutId, CancellationToken ct) => Task.FromResult<SubscriptionCheckout?>(new(Reference, CheckoutEmail, Paid, false, "cus_test", "sub_test", "essencial", "monthly"));
        public Task<SubscriptionState?> GetSubscriptionAsync(string subscriptionId, CancellationToken ct)
        {
            SubscriptionReads.Enqueue(subscriptionId);
            return ReadOverride?.Invoke(subscriptionId, ct) ?? Task.FromResult<SubscriptionState?>(new("sub_test", "cus_test", Status, "essencial", "monthly", DateTimeOffset.UtcNow.AddMonths(1), CancelAtPeriodEnd, false));
        }
        public Task<string> CreatePortalAsync(string customerId, CancellationToken ct)
        {
            PortalCustomer = customerId;
            return PortalOverride?.Invoke(customerId, ct) ?? Task.FromResult("https://billing.stripe.test/session");
        }
        public Task<CheckoutSession> CreateClinicCheckoutAsync(Guid reference, string? customerId, string? adminEmail, string plan, string cycle, int trialDays, DateTimeOffset expiresAt, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task ExpireCheckoutAsync(string checkoutId, CancellationToken ct) => throw new NotSupportedException();
    }
}
