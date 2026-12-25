using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using HealthManager.Api;
using HealthManager.Application;
using HealthManager.Domain;
using HealthManager.Infrastructure.Integrations;
using HealthManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;
using FakeStripe = HealthManager.Tests.SubscriptionModeTests.FakeStripe;

namespace HealthManager.Tests.Integration;

public sealed class SubscriptionLiveTests : IDisposable
{
    private const string Password = "ChangeMe123!";
    private const string AdminEmail = "admin@clinicaaurora.com";
    private const string Buyer = "buyer@example.invalid";
    private static readonly Guid SeedClinic = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly SubscriptionSignupRequest Signup = new(Buyer, "essencial", "monthly", Guid.NewGuid(), 9900, 7);
    private static readonly SubscriptionCheckoutRequest Choice = new("essencial", "monthly", 9900, 7);
    // A canceled link or a clinic that already contracted pays today.
    private static readonly SubscriptionCheckoutRequest ChargedToday = Choice with { ExpectedTrialDays = 0 };
    private readonly DirectoryInfo keys = Directory.CreateTempSubdirectory("hm-keys-");

    public void Dispose() => keys.Delete(recursive: true);

    // ---- Production host without the opt-in: identical to before ----

    private static Dictionary<string, string?> OffSettings() => new()
    {
        ["JWT_SECRET"] = "fake-production-jwt-secret-for-tests-only", ["SENTRY_DSN"] = "",
        // Same shape as docker-compose.vps.yml without any value set.
        ["STRIPE_SUBSCRIPTIONS_LIVE_ENABLED"] = "", ["STRIPE_LIVE_SECRET_KEY"] = "", ["STRIPE_LIVE_WEBHOOK_SECRET"] = "",
        ["STRIPE_SUBSCRIPTIONS_SALES_ENABLED"] = "", ["STRIPE_SUBSCRIPTIONS_FRONTEND_ORIGIN"] = "",
        ["SUBSCRIPTION_SMTP_HOST"] = "", ["SUBSCRIPTION_SMTP_PORT"] = "587", ["SUBSCRIPTION_SMTP_FROM"] = "",
        ["SUBSCRIPTION_SMTP_USERNAME"] = "", ["SUBSCRIPTION_SMTP_PASSWORD"] = "", ["SUBSCRIPTION_KEY_DIRECTORY"] = "",
        ["FORWARDED_HEADERS_KNOWN_NETWORKS"] = "", ["STRIPE_SANDBOX_SECRET_KEY"] = "",
        ["STRIPE_SUBSCRIPTIONS_STAGING_ENABLED"] = ""
    };

    private static ApiTestFactory OffHost(FakeStripe stripe, ISubscriptionGateway? gateway = null) => new(subscriptionGateway: gateway)
    {
        EnvironmentName = "Production", Settings = OffSettings(),
        ConfigureTestServices = gateway is not null ? null : services => UseStripe(services, stripe)
    };

    private static void UseStripe(IServiceCollection services, FakeStripe stripe) =>
        services.AddHttpClient<ISubscriptionGateway, StripeSubscriptionGateway>().ConfigurePrimaryHttpMessageHandler(() => stripe);

    private static bool RunsSubscriptionJobs(ApiTestFactory factory) => factory.Services.GetServices<IHostedService>()
        .Any(service => service is SubscriptionSignupCleanup or SubscriptionInvitationDelivery);

    [Fact]
    public async Task ProductionWithoutOptInAnswersExactlyAsBefore()
    {
        var stripe = new FakeStripe();
        await using var factory = OffHost(stripe);
        using var anonymous = factory.CreateClient();
        using var admin = await AdminAsync(factory);
        factory.Services.GetRequiredService<IWebHostEnvironment>().EnvironmentName.Should().Be("Production");
        RunsSubscriptionJobs(factory).Should().BeFalse();

        (await anonymous.GetStringAsync("/subscriptions/availability")).Should().Be("""{"enabled":false,"registrationByEmail":true}""");
        (await admin.GetStringAsync("/subscriptions/current")).Should().Be(
            """{"status":"none","plan":null,"cycle":null,"currentPeriodEnd":null,"cancelAtPeriodEnd":false,"portalAvailable":false,"checkoutAvailable":false,"checkoutPending":false}""");
        foreach (var response in new[]
        {
            await anonymous.PostAsJsonAsync("/subscriptions/signups", Signup),
            await anonymous.PostAsJsonAsync("/subscriptions/complete", new SubscriptionCompleteRequest("token", "Clínica", "Ana", Password)),
            await anonymous.PostAsJsonAsync("/subscriptions/resend", new SubscriptionResendRequest(Buyer)),
            await SendWebhookAsync(anonymous, "invoice.paid", "sub_fixture"),
            await admin.PostAsync("/subscriptions/sync", null),
            await admin.PostAsync("/subscriptions/portal", null),
            await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)
        })
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);

        await SeedAsync(factory, StripeRow("canceled", livemode: true));
        (await admin.GetAsync("/patients")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.GetFromJsonAsync<ClinicAccessResponse>("/auth/clinic-access"))!.Blocked.Should().BeFalse();
        await factory.WithDbContextAsync(async db =>
        {
            db.ClinicSubscriptions.Remove(await db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync());
            db.ClinicSubscriptions.Add(ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddMinutes(-1)));
            await db.SaveChangesAsync();
        });
        (await admin.GetAsync("/subscriptions/current")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        stripe.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ProductionWithoutOptInDoesNotRegisterTheRestrictionMiddlewareOrJobs()
    {
        var gateway = new ModeGateway { Mode = SubscriptionMode.Test };
        await using var factory = OffHost(new FakeStripe(), gateway);
        using var admin = await AdminAsync(factory);
        await SeedAsync(factory, StripeRow("canceled", livemode: null));
        RunsSubscriptionJobs(factory).Should().BeFalse();
        (await admin.GetAsync("/patients")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task PartialLiveConfigurationStaysOffAndLogsNamesWithoutValues()
    {
        var logs = new CapturingLoggers();
        var settings = OffSettings();
        foreach (var setting in SubscriptionModeTests.LiveSettings(keys.FullName)) settings[setting.Key] = setting.Value;
        settings["SUBSCRIPTION_SMTP_PASSWORD"] = "";
        await using var factory = new ApiTestFactory
        {
            EnvironmentName = "Production", Settings = settings,
            ConfigureTestServices = services => services.AddSingleton<ILoggerProvider>(logs)
        };
        using var client = factory.CreateClient();
        (await client.GetStringAsync("/subscriptions/availability")).Should().Be("""{"enabled":false,"registrationByEmail":true}""");
        RunsSubscriptionJobs(factory).Should().BeFalse();
        logs.Errors.Should().ContainSingle(x => x.Message.Contains("SUBSCRIPTION_SMTP_PASSWORD"));
        var all = string.Join('\n', logs.All);
        all.Should().NotContain("sk_live_fakefixture").And.NotContain("whsec_fakefixture").And.NotContain("billing@example.invalid")
            .And.NotContain("db.invalid");
    }

    // ---- Production host with every live condition ----

    [Fact]
    public async Task ProductionHostWithLiveConfigurationSellsInvitesAndRestricts()
    {
        var stripe = new FakeStripe { Email = Buyer };
        var sender = new Sender();
        var settings = OffSettings();
        foreach (var setting in SubscriptionModeTests.LiveSettings(keys.FullName)) settings[setting.Key] = setting.Value;
        await using var factory = new ApiTestFactory(invitationSender: sender)
        {
            EnvironmentName = "Production", Settings = settings, ConfigureTestServices = services => UseStripe(services, stripe)
        };
        using var anonymous = factory.CreateClient();
        RunsSubscriptionJobs(factory).Should().BeTrue();
        (await anonymous.GetStringAsync("/subscriptions/availability")).Should().Be("""{"enabled":true,"registrationByEmail":true,"mode":"live","trialDays":7}""");

        (await anonymous.PostAsJsonAsync("/subscriptions/signups", Signup with { ExpectedAmountCents = null })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await anonymous.PostAsJsonAsync("/subscriptions/signups", Signup with { ExpectedAmountCents = 9800 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        stripe.Requests.Should().BeEmpty();
        (await anonymous.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.OK);
        stripe.SessionReference = await factory.WithDbContextAsync(async db => (await db.PendingSubscriptionSignups.SingleAsync()).Id);
        (await SendWebhookAsync(anonymous, "checkout.session.completed", "cs_live_fixture")).StatusCode.Should().Be(HttpStatusCode.OK);

        var token = await sender.Token.Task.WaitAsync(TimeSpan.FromSeconds(60));
        Directory.GetFiles(keys.FullName, "key-*.xml").Should().NotBeEmpty();
        (await anonymous.PostAsJsonAsync("/subscriptions/complete", new SubscriptionCompleteRequest(token, "Clínica Nova", "Ana", Password)))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        using var buyer = await factory.CreateAuthenticatedClientAsync(Buyer, Password);
        var current = (await buyer.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current"))!;
        current.Mode.Should().Be("live");
        current.PortalAvailable.Should().BeTrue();
        await factory.WithDbContextAsync(async db =>
            (await db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync()).StripeLivemode.Should().BeTrue());

        stripe.SubscriptionStatus = "canceled";
        (await SendWebhookAsync(anonymous, "customer.subscription.deleted", "sub_fixture")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await buyer.GetAsync("/patients")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var (body, signature) = FakeStripe.Event("invoice.paid", "sub_fixture", livemode: false);
        (await PostWebhookAsync(anonymous, body, signature)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task SignupProviderFailureIsABadGateway()
    {
        var gateway = new ModeGateway { SignupError = new HttpRequestException("private-detail") };
        await using var factory = Live(gateway);
        using var client = factory.CreateClient();
        var failed = await client.PostAsJsonAsync("/subscriptions/signups", Signup);
        failed.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        (await failed.Content.ReadAsStringAsync()).Should().NotContain("private-detail");
        gateway.SignupError = new TaskCanceledException("private-detail");
        (await client.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.GatewayTimeout);
    }

    // ---- Clinics, data of the other mode and the kill switch ----

    [Theory]
    [InlineData(SubscriptionMode.Live, false, false)]
    [InlineData(SubscriptionMode.Live, null, false)]
    [InlineData(SubscriptionMode.Live, true, true)]
    [InlineData(SubscriptionMode.Test, true, false)]
    [InlineData(SubscriptionMode.Test, false, true)]
    [InlineData(SubscriptionMode.Test, null, true)]
    public async Task OnlyLinksOfTheEnabledModeRestrictOpenThePortalOrContract(SubscriptionMode mode, bool? livemode, bool applies)
    {
        var gateway = new ModeGateway { Mode = mode };
        await using var factory = Live(gateway);
        using var admin = await AdminAsync(factory);
        await SeedAsync(factory, StripeRow("canceled", livemode));

        (await admin.GetAsync("/patients")).StatusCode.Should().Be(applies ? HttpStatusCode.Forbidden : HttpStatusCode.OK);
        (await admin.PostAsync("/subscriptions/portal", null)).StatusCode.Should().Be(applies ? HttpStatusCode.OK : HttpStatusCode.NotFound);
        var current = (await admin.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current"))!;
        current.Status.Should().Be(applies ? "canceled" : "none");
        current.CheckoutAvailable.Should().Be(applies);
        (await admin.PostAsJsonAsync("/subscriptions/checkout", ChargedToday)).StatusCode.Should().Be(applies ? HttpStatusCode.OK : HttpStatusCode.Conflict);
        gateway.Creations.Should().HaveCount(applies ? 1 : 0);
    }

    [Fact]
    public async Task ClinicsWithoutARowOrWithATrialKeepTheirAccessWhenLiveTurnsOn()
    {
        var gateway = new ModeGateway();
        await using var factory = Live(gateway);
        using var admin = await AdminAsync(factory);
        (await admin.GetAsync("/patients")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.Conflict);

        await SeedAsync(factory, ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(5)));
        (await admin.GetAsync("/patients")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current"))!.CheckoutAvailable.Should().BeTrue();

        await factory.WithDbContextAsync(async db =>
        {
            (await db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync()).CurrentPeriodEnd = DateTimeOffset.UtcNow.AddDays(-1);
            await db.SaveChangesAsync();
        });
        (await admin.GetAsync("/patients")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await admin.GetAsync("/subscriptions/current")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.PostAsync("/subscriptions/sync", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.PostAsync("/subscriptions/portal", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice with { ExpectedAmountCents = null })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice with { ExpectedAmountCents = 1 })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        gateway.Creations.Should().BeEmpty();
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.OK);
        gateway.Pay(gateway.Creations.Single());
        (await SendAsync(factory, "checkout.session.completed", gateway.Creations.Single())).Should().Be(HttpStatusCode.OK);
        (await RowAsync(factory)).StripeLivemode.Should().BeTrue();
        (await admin.GetAsync("/patients")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task PausedSalesStopOnlySignupAndCheckout()
    {
        var gateway = new ModeGateway();
        var sender = new Sender();
        await using var factory = Live(gateway, sender);
        using var admin = await AdminAsync(factory);
        using var anonymous = factory.CreateClient();
        await SeedAsync(factory, ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(-1)));
        (await anonymous.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.OK);
        var signupReference = gateway.SignupReference;
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.OK);
        var session = gateway.Creations.Single();

        gateway.Sales = false;
        (await anonymous.GetStringAsync("/subscriptions/availability")).Should().Be("""{"enabled":false,"registrationByEmail":true,"mode":"live"}""");
        (await anonymous.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Sessions opened before the pause are still honored.
        gateway.PaySignup("cs_live_signup", signupReference);
        (await SendAsync(factory, "checkout.session.completed", "cs_live_signup")).Should().Be(HttpStatusCode.OK);
        var token = await sender.Token.Task.WaitAsync(TimeSpan.FromSeconds(60));
        (await anonymous.PostAsJsonAsync("/subscriptions/resend", new SubscriptionResendRequest(Buyer))).StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await anonymous.PostAsJsonAsync("/subscriptions/complete", new SubscriptionCompleteRequest(token, "Clínica Nova", "Ana", Password)))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        gateway.Pay(session);
        var synced = await admin.PostAsync("/subscriptions/sync", null);
        var current = (await synced.Content.ReadFromJsonAsync<CurrentSubscriptionResponse>())!;
        current.Status.Should().Be("active");
        current.CheckoutAvailable.Should().BeFalse();
        current.Mode.Should().Be("live");
        (await admin.PostAsync("/subscriptions/portal", null)).StatusCode.Should().Be(HttpStatusCode.OK);

        gateway.Subscriptions["sub_clinic"] = gateway.Subscriptions["sub_clinic"] with { Status = "unpaid" };
        (await SendAsync(factory, "invoice.payment_failed", "sub_clinic")).Should().Be(HttpStatusCode.OK);
        (await admin.GetAsync("/patients")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    // ---- Money ----

    private async Task<(ApiTestFactory Factory, ModeGateway Gateway, CapturingLoggers Logs, PendingSubscriptionSignup Signup)> ClosedSignupAsync()
    {
        var gateway = new ModeGateway();
        var logs = new CapturingLoggers();
        var factory = Live(gateway, new Sender(), logs);
        using var client = factory.CreateClient();
        (await client.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.OK);
        var signup = await factory.WithDbContextAsync(async db =>
        {
            var pending = await db.PendingSubscriptionSignups.SingleAsync();
            pending.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            pending.ClosedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
            return pending;
        });
        gateway.PaySignup("cs_live_signup", signup.Id);
        return (factory, gateway, logs, signup);
    }

    [Fact]
    public async Task PaymentAfterTheLocalDeadlineReopensTheSignup()
    {
        var (factory, _, _, _) = await ClosedSignupAsync();
        await using var disposal = factory;
        (await SendAsync(factory, "checkout.session.completed", "cs_live_signup")).Should().Be(HttpStatusCode.OK);
        await factory.WithDbContextAsync(async db =>
        {
            var pending = await db.PendingSubscriptionSignups.SingleAsync();
            pending.ClosedAt.Should().BeNull();
            pending.PaidAt.Should().NotBeNull();
        });
        (await AuditActionsAsync(factory)).Should().BeEquivalentTo(["subscription.signup.reopened", "subscription.signup.paid"]);
    }

    [Fact]
    public async Task LatePaymentWithAnotherOpenSignupIsRecordedForManualHandlingOnce()
    {
        var (factory, _, logs, signup) = await ClosedSignupAsync();
        await using var disposal = factory;
        using var client = factory.CreateClient();
        (await client.PostAsJsonAsync("/subscriptions/signups", Signup with { AttemptId = Guid.NewGuid() })).StatusCode.Should().Be(HttpStatusCode.OK);
        for (var delivery = 0; delivery < 2; delivery++)
            (await SendAsync(factory, "checkout.session.completed", "cs_live_signup")).Should().Be(HttpStatusCode.OK);

        await factory.WithDbContextAsync(async db =>
        {
            var closed = await db.PendingSubscriptionSignups.SingleAsync(x => x.Id == signup.Id);
            closed.ClosedAt.Should().NotBeNull();
            closed.PaidAt.Should().NotBeNull();
            closed.StripeSubscriptionId.Should().Be("sub_signup");
        });
        (await AuditActionsAsync(factory)).Should().BeEquivalentTo(["subscription.signup.unlinked"]);
        AssertSafeError(logs);
    }

    [Theory]
    [InlineData("email")]
    [InlineData("plan")]
    [InlineData("reference")]
    [InlineData("divergent")]
    [InlineData("state")]
    public async Task ConfirmedPaymentThatDoesNotMatchIsAuditedOnceAndNeverSilent(string reason)
    {
        var (factory, gateway, logs, _) = await ClosedSignupAsync();
        await using var disposal = factory;
        var session = gateway.Sessions["cs_live_signup"];
        gateway.Sessions["cs_live_signup"] = reason switch
        {
            "email" => session with { Email = "other@example.invalid" },
            "plan" => session with { Plan = "clinica" },
            "reference" => session with { Reference = Guid.NewGuid() },
            "divergent" => session with { Paid = false, Divergent = true },
            _ => session
        };
        if (reason == "state") gateway.Subscriptions["sub_signup"] = gateway.Subscriptions["sub_signup"] with { CustomerId = "cus_other" };
        for (var delivery = 0; delivery < 2; delivery++)
            (await SendAsync(factory, "checkout.session.completed", "cs_live_signup")).Should().Be(HttpStatusCode.OK);
        (await AuditActionsAsync(factory)).Should().BeEquivalentTo(["subscription.signup.unlinked"]);
        AssertSafeError(logs);
    }

    private async Task<(ApiTestFactory Factory, ModeGateway Gateway, HttpClient Admin, CapturingLoggers Logs)> OpenCheckoutAsync()
    {
        var gateway = new ModeGateway();
        var logs = new CapturingLoggers();
        var factory = Live(gateway, new Sender(), logs);
        var admin = await AdminAsync(factory);
        await SeedAsync(factory, ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(5)));
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.OK);
        return (factory, gateway, admin, logs);
    }

    private static Task SetExpiryAsync(ApiTestFactory factory, DateTimeOffset expiresAt) => factory.WithDbContextAsync(async db =>
    {
        (await db.ClinicSubscriptionCheckouts.IgnoreQueryFilters().SingleAsync()).ExpiresAt = expiresAt;
        await db.SaveChangesAsync();
    });

    [Fact]
    public async Task ALostSessionIsAbandonedOnlyOneHourAfterItsExpiry()
    {
        var (factory, gateway, admin, logs) = await OpenCheckoutAsync();
        await using var disposal = factory;
        var lost = gateway.Creations.Single();
        gateway.Sessions.TryRemove(lost, out var late);
        gateway.Resolution = CheckoutResolution.Missing;

        await SetExpiryAsync(factory, DateTimeOffset.UtcNow.AddMinutes(-59));
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.BadGateway);
        (await admin.PostAsync("/subscriptions/sync", null)).StatusCode.Should().Be(HttpStatusCode.BadGateway);
        gateway.Creations.Should().ContainSingle();

        await SetExpiryAsync(factory, DateTimeOffset.UtcNow.AddMinutes(-61));
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.OK);
        gateway.Creations.Should().HaveCount(2);
        (await AuditActionsAsync(factory)).Should().Contain("subscription.checkout.abandoned");
        logs.Errors.Should().Contain(x => x.Id == 4703);

        // The abandoned session still activates if it was in fact paid.
        gateway.Sessions[lost] = late!;
        gateway.Pay(lost);
        (await SendAsync(factory, "checkout.session.completed", lost)).Should().Be(HttpStatusCode.OK);
        (await RowAsync(factory)).Status.Should().Be("active");
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("unreadable")]
    [InlineData("divergent")]
    public async Task ALockedSessionIsReleasedOnlyByATerminalSubscription(string kind)
    {
        var (factory, gateway, admin, logs) = await OpenCheckoutAsync();
        await using var disposal = factory;
        var id = gateway.Creations.Single();
        gateway.Sessions[id] = gateway.Sessions[id] with
        {
            State = "complete", Url = "",
            Reference = kind == "unreadable" ? Guid.NewGuid() : gateway.Sessions[id].Reference,
            Divergent = kind == "divergent"
        };
        await SetExpiryAsync(factory, DateTimeOffset.UtcNow.AddDays(-30));
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        gateway.Creations.Should().ContainSingle();
        logs.Errors.Should().Contain(x => x.Id == 4702);

        gateway.Resolution = CheckoutResolution.Terminated;
        (await admin.PostAsync("/subscriptions/sync", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        var actions = await AuditActionsAsync(factory);
        actions.Should().Contain("subscription.checkout.abandoned");
        actions.Count(x => x == "subscription.checkout.unlinked").Should().Be(kind == "divergent" ? 1 : 0);
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.OK);
        gateway.Creations.Should().HaveCount(2);
    }

    [Fact]
    public async Task AnUnlinkedPaidSubscriptionBlocksASecondSessionUntilItIsTerminal()
    {
        var (factory, gateway, admin, logs) = await OpenCheckoutAsync();
        await using var disposal = factory;
        var id = gateway.Creations.Single();
        gateway.Pay(id);
        gateway.Sessions[id] = gateway.Sessions[id] with { Plan = "clinica" };
        (await SendAsync(factory, "checkout.session.completed", id)).Should().Be(HttpStatusCode.OK);
        AssertSafeError(logs);

        (await admin.PostAsJsonAsync("/subscriptions/checkout", ChargedToday)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        gateway.Creations.Should().ContainSingle();
        logs.Errors.Clear();
        (await SendAsync(factory, "invoice.paid", "sub_clinic")).Should().Be(HttpStatusCode.OK);
        AssertSafeError(logs);

        gateway.Subscriptions["sub_clinic"] = gateway.Subscriptions["sub_clinic"] with { Status = "canceled" };
        (await admin.PostAsJsonAsync("/subscriptions/checkout", ChargedToday)).StatusCode.Should().Be(HttpStatusCode.OK);
        gateway.Creations.Should().HaveCount(2);
    }

    // ---- Client address ----

    [Theory]
    [InlineData("", "10.0.0.2", false)]
    [InlineData("10.0.0.0/8", "10.0.0.2", true)]
    [InlineData("10.0.0.0/8", "203.0.113.9", false)]
    [InlineData("0.0.0.0/0,garbage", "203.0.113.9", false)]
    public async Task ForwardedAddressSplitsTheRateLimitOnlyFromATrustedNetwork(string networks, string connection, bool separated)
    {
        await using var factory = new ApiTestFactory
        {
            Settings = new Dictionary<string, string?> { ["FORWARDED_HEADERS_KNOWN_NETWORKS"] = networks },
            ConfigureTestServices = services => services.AddSingleton<IStartupFilter>(new ConnectionFrom(IPAddress.Parse(connection)))
        };
        using var client = factory.CreateClient();
        async Task<HttpStatusCode> FromAsync(string address)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/subscriptions/signups") { Content = JsonContent.Create(Signup) };
            request.Headers.Add("X-Forwarded-For", address);
            return (await client.SendAsync(request)).StatusCode;
        }

        for (var attempt = 0; attempt < 5; attempt++) (await FromAsync("198.51.100.1")).Should().Be(HttpStatusCode.NotFound);
        (await FromAsync("198.51.100.1")).Should().Be(HttpStatusCode.TooManyRequests);
        (await FromAsync("198.51.100.2")).Should().Be(separated ? HttpStatusCode.NotFound : HttpStatusCode.TooManyRequests);
    }

    // ---- PostgreSQL ----

    [PostgreSqlFact]
    public async Task TheLivemodeMigrationKeepsExistingRowsAndLiveIgnoresThem()
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("HEALTHMANAGER_TEST_POSTGRES"))
        {
            Database = "hm_livemode_test_" + Guid.NewGuid().ToString("N"), Pooling = false
        }.ConnectionString;
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options);
        var clinic = new Clinic { Name = "Fixture", Slug = "fixture" };
        try
        {
            await db.GetService<IMigrator>().MigrateAsync("ClinicSubscriptionCheckouts");
            var gateway = new ModeGateway();
            await using var factory = new ApiTestFactory(subscriptionGateway: gateway, invitationSender: new Sender(), postgresConnectionString: connection);
            using var client = factory.CreateClient();
            factory.Services.GetRequiredService<IWebHostEnvironment>().EnvironmentName = "Production";
            using var admin = await AdminAsync(factory);
            await SeedAsync(factory, StripeRow("canceled", livemode: null));
            (await admin.GetAsync("/patients")).StatusCode.Should().Be(HttpStatusCode.OK);
            await factory.WithDbContextAsync(async context =>
            {
                (await context.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync()).StripeLivemode = true;
                await context.SaveChangesAsync();
            });
            (await admin.GetAsync("/patients")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    // ---- Fixtures ----

    /// <summary>Fake live gateway on a host whose environment is switched to Production after startup.</summary>
    private static ApiTestFactory Live(ModeGateway gateway, Sender? sender = null, CapturingLoggers? logs = null)
    {
        var factory = new ApiTestFactory(subscriptionGateway: gateway, invitationSender: sender ?? new Sender())
        {
            ConfigureTestServices = logs is null ? null : services => services.AddSingleton<ILoggerProvider>(logs)
        };
        if (gateway.Mode == SubscriptionMode.Live)
            factory.Services.GetRequiredService<IWebHostEnvironment>().EnvironmentName = "Production";
        return factory;
    }

    private static Task<HttpClient> AdminAsync(ApiTestFactory factory) => factory.CreateAuthenticatedClientAsync(AdminEmail, Password);

    private static ClinicSubscription StripeRow(string status, bool? livemode) => new()
    {
        ClinicId = SeedClinic, StripeCustomerId = "cus_old", StripeSubscriptionId = "sub_old",
        Status = status, Plan = "essencial", Cycle = "monthly", StripeLivemode = livemode
    };

    private static Task SeedAsync(ApiTestFactory factory, ClinicSubscription row) => factory.WithDbContextAsync(async db =>
    {
        db.ClinicSubscriptions.Add(row);
        await db.SaveChangesAsync();
    });

    private static Task<ClinicSubscription> RowAsync(ApiTestFactory factory) => factory.WithDbContextAsync(db =>
        db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync(x => x.ClinicId == SeedClinic));

    private static Task<List<string>> AuditActionsAsync(ApiTestFactory factory) => factory.WithDbContextAsync(db =>
        db.AuditLogs.IgnoreQueryFilters().Where(x => x.Action.StartsWith("subscription.") && x.Action != "subscription.checkout.started")
            .Select(x => x.Action).ToListAsync());

    private static void AssertSafeError(CapturingLoggers logs)
    {
        logs.Errors.Should().Contain(x => x.Id == 4701);
        foreach (var error in logs.Errors)
            error.Message.Should().NotContain("@").And.NotContain("sub_").And.NotContain("cus_").And.NotContain("cs_").And.NotContain("http");
    }

    private static async Task<HttpStatusCode> SendAsync(ApiTestFactory factory, string type, string objectId)
    {
        using var client = factory.CreateClient();
        return (await SendWebhookAsync(client, type, objectId)).StatusCode;
    }

    // Signed like Stripe for the real gateway; the fake one reads the same JSON and ignores the signature.
    private static Task<HttpResponseMessage> SendWebhookAsync(HttpClient client, string type, string objectId)
    {
        var (body, signature) = FakeStripe.Event(type, objectId, livemode: true);
        return PostWebhookAsync(client, body, signature);
    }

    private static Task<HttpResponseMessage> PostWebhookAsync(HttpClient client, string body, string signature)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/stripe/subscriptions")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("Stripe-Signature", signature);
        return client.SendAsync(request);
    }

    private sealed class ConnectionFrom(IPAddress address) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, following) =>
            {
                context.Connection.RemoteIpAddress = address;
                return following(context);
            });
            next(app);
        };
    }

    private sealed class CapturingLoggers : ILoggerProvider
    {
        public ConcurrentBag<string> All { get; } = [];
        public ConcurrentBag<(int Id, string Message)> Errors { get; } = [];
        public ILogger CreateLogger(string categoryName) => new Logger(this);
        public void Dispose() { }

        private sealed class Logger(CapturingLoggers owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var message = formatter(state, exception) + exception;
                owner.All.Add(message);
                if (logLevel >= LogLevel.Error) owner.Errors.Add((eventId.Id, message));
            }
        }
    }

    private sealed class Sender : ISubscriptionInvitationSender
    {
        public TaskCompletionSource<string> Token { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task SendAsync(string recipient, string plan, string cycle, string token, DateTimeOffset expiresAt, InvitationTrial? trial, CancellationToken ct)
        {
            Token.TrySetResult(token);
            return Task.CompletedTask;
        }
    }

    private sealed class ModeGateway : ISubscriptionGateway
    {
        public SubscriptionMode Mode { get; init; } = SubscriptionMode.Live;
        public bool Sales { get; set; } = true;
        public bool Enabled => true;
        public bool AcceptsNewContracts => Sales;
        private bool IsLive => Mode == SubscriptionMode.Live;
        public Exception? SignupError { get; set; }
        public CheckoutResolution Resolution { get; set; } = CheckoutResolution.Unresolved;
        public Guid SignupReference { get; private set; }
        public ConcurrentQueue<string> CreationQueue { get; } = new();
        public IReadOnlyList<string> Creations => CreationQueue.ToArray();
        public ConcurrentDictionary<string, SubscriptionCheckout> Sessions { get; } = new();
        public ConcurrentDictionary<string, SubscriptionState> Subscriptions { get; } = new();

        public Task<CheckoutSession> CreateCheckoutAsync(Guid reference, string adminEmail, string plan, string cycle, int trialDays, DateTimeOffset expiresAt, CancellationToken ct)
        {
            if (SignupError is not null) return Task.FromException<CheckoutSession>(SignupError);
            SignupReference = reference;
            return Task.FromResult(new CheckoutSession(IsLive ? "cs_live_signup" : "cs_test_signup", "https://checkout.stripe.test/signup"));
        }

        public void PaySignup(string session, Guid reference)
        {
            Sessions[session] = new(reference, Buyer, true, IsLive, "cus_signup", "sub_signup", "essencial", "monthly");
            Subscriptions["sub_signup"] = new("sub_signup", "cus_signup", "active", "essencial", "monthly", DateTimeOffset.UtcNow.AddMonths(1), false, IsLive);
        }

        public Task<CheckoutSession> CreateClinicCheckoutAsync(Guid reference, string? customerId, string? adminEmail, string plan, string cycle, int trialDays, DateTimeOffset expiresAt, CancellationToken ct)
        {
            var id = (IsLive ? "cs_live_" : "cs_test_") + (CreationQueue.Count + 1);
            CreationQueue.Enqueue(id);
            Sessions[id] = new(reference, adminEmail ?? "", false, IsLive, "", "", plan, cycle, SubscriptionCheckout.ClinicFlow, "open", "https://checkout.stripe.test/" + id, TrialDays: trialDays);
            return Task.FromResult(new CheckoutSession(id, "https://checkout.stripe.test/" + id));
        }

        public void Pay(string session)
        {
            Sessions[session] = Sessions[session] with { TrialDays = 0, Paid = true, State = "complete", CustomerId = "cus_clinic", SubscriptionId = "sub_clinic", Url = "" };
            Subscriptions["sub_clinic"] = new("sub_clinic", "cus_clinic", "active", "essencial", "monthly", DateTimeOffset.UtcNow.AddMonths(1), false, IsLive);
        }

        public Task<SubscriptionWebhook?> ParseWebhookAsync(string body, string signature, CancellationToken ct)
        {
            using var json = JsonDocument.Parse(body);
            var data = json.RootElement.GetProperty("data").GetProperty("object");
            var id = data.TryGetProperty("id", out var value) ? value.GetString()! : data.GetProperty("subscription").GetString()!;
            return Task.FromResult<SubscriptionWebhook?>(new(json.RootElement.GetProperty("type").GetString()!, id, IsLive));
        }

        public Task<SubscriptionCheckout?> GetCheckoutAsync(string checkoutId, CancellationToken ct) => Task.FromResult(Sessions.GetValueOrDefault(checkoutId));
        public Task<SubscriptionState?> GetSubscriptionAsync(string subscriptionId, CancellationToken ct) => Task.FromResult(Subscriptions.GetValueOrDefault(subscriptionId));
        public Task<CheckoutResolution> ResolveStuckCheckoutAsync(string checkoutId, CancellationToken ct) => Task.FromResult(Resolution);
        public Task<string> CreatePortalAsync(string customerId, CancellationToken ct) => Task.FromResult("https://billing.stripe.test/session");
        public Task ExpireCheckoutAsync(string checkoutId, CancellationToken ct) => Task.CompletedTask;
    }
}
