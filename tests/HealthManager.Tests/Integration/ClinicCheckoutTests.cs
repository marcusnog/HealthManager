using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using HealthManager.Application;
using HealthManager.Domain;
using HealthManager.Infrastructure;
using HealthManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HealthManager.Tests.Integration;

public sealed class ClinicCheckoutTests
{
    private const string Password = "ChangeMe123!";
    private const string AdminEmail = "admin@clinicaaurora.com";
    private static readonly Guid SeedClinic = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OtherClinic = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly SubscriptionCheckoutRequest Choice = new("essencial", "monthly");

    [Fact]
    public async Task ProductionHasNoCheckoutAndKeepsTheExpiredTrialBlock()
    {
        var gateway = new CheckoutGateway();
        await using var factory = Factory(gateway);
        await SeedAsync(factory, ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(5)));
        using var admin = await AdminAsync(factory);
        factory.Services.GetRequiredService<IWebHostEnvironment>().EnvironmentName = "Production";

        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var current = (await admin.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current"))!;
        current.CheckoutAvailable.Should().BeFalse();
        current.CheckoutPending.Should().BeFalse();

        await factory.WithDbContextAsync(async db =>
        {
            (await db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync()).CurrentPeriodEnd = DateTimeOffset.UtcNow.AddDays(-1);
            await db.SaveChangesAsync();
        });
        (await admin.GetAsync("/subscriptions/current")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await admin.PostAsync("/subscriptions/sync", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await admin.GetFromJsonAsync<ClinicAccessResponse>("/auth/clinic-access"))!.CanManageSubscription.Should().BeFalse();
        gateway.Creations.Should().BeEmpty();
    }

    [Fact]
    public async Task DisabledSandboxKeepsTheExpiredTrialBlock()
    {
        await using var factory = new ApiTestFactory();
        await SeedAsync(factory, ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(-1)));
        using var admin = await AdminAsync(factory);
        (await admin.GetAsync("/subscriptions/current")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var access = (await admin.GetFromJsonAsync<ClinicAccessResponse>("/auth/clinic-access"))!;
        access.Blocked.Should().BeTrue();
        access.CanManageSubscription.Should().BeFalse();
    }

    [Fact]
    public async Task ExpiredTrialAdminReachesOnlyCurrentSyncAndCheckout()
    {
        var gateway = new CheckoutGateway();
        await using var factory = Factory(gateway);
        await SeedAsync(factory, ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(-1)));
        await factory.WithDbContextAsync(async db =>
        {
            var seed = await db.Users.IgnoreQueryFilters().SingleAsync(x => x.Email == AdminEmail);
            db.Users.Add(new User { ClinicId = SeedClinic, Name = "Secretary", Email = "secretary@example.com", PasswordHash = seed.PasswordHash, Role = UserRole.Secretary });
            await db.SaveChangesAsync();
        });
        using var admin = await AdminAsync(factory);
        foreach (var email in new[] { "secretary@example.com", "henrique.lima@clinicaaurora.com" })
        {
            using var staff = await factory.CreateAuthenticatedClientAsync(email, Password);
            (await staff.GetAsync("/subscriptions/current")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await staff.PostAsync("/subscriptions/sync", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await staff.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await staff.GetFromJsonAsync<ClinicAccessResponse>("/auth/clinic-access"))!.CanManageSubscription.Should().BeFalse();
        }

        (await admin.GetFromJsonAsync<ClinicAccessResponse>("/auth/clinic-access"))!.CanManageSubscription.Should().BeTrue();
        (await admin.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current"))!.CheckoutAvailable.Should().BeTrue();
        (await admin.PostAsync("/subscriptions/sync", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.PostAsync("/subscriptions/portal", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await admin.GetAsync("/patients")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("local", "trialing", true)]
    [InlineData("local", "canceled", true)]
    [InlineData("local", "active", false)]
    [InlineData("stripe", "canceled", true)]
    [InlineData("stripe", "active", false)]
    [InlineData("stripe", "past_due", false)]
    [InlineData("stripe", "unpaid", false)]
    [InlineData("stripe", "paused", false)]
    [InlineData("stripe", "incomplete", false)]
    [InlineData("stripe", "incomplete_expired", true)]
    [InlineData("stripe", "trialing", false)]
    [InlineData("malformed", "canceled", false)]
    [InlineData("none", "", false)]
    public async Task OnlyLocalTrialsAndCanceledLinksMayContract(string kind, string status, bool allowed)
    {
        var gateway = new CheckoutGateway();
        await using var factory = Factory(gateway);
        if (kind != "none")
        {
            var row = kind == "stripe" ? Canceled() : ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(5));
            row.Status = status;
            if (kind == "malformed") row.StripeSubscriptionId = "local_test_subscription_" + Guid.NewGuid();
            await SeedAsync(factory, row);
        }
        using var admin = await AdminAsync(factory);
        var response = await admin.PostAsJsonAsync("/subscriptions/checkout", Choice);
        response.StatusCode.Should().Be(allowed ? HttpStatusCode.OK : HttpStatusCode.Conflict);
        gateway.Creations.Should().HaveCount(allowed ? 1 : 0);
    }

    [Fact]
    public async Task ClinicComesOnlyFromTheTokenAndTheSenderRestrictionApplies()
    {
        var gateway = new CheckoutGateway();
        var sender = new Sender();
        await using var factory = new ApiTestFactory(subscriptionGateway: gateway, invitationSender: sender);
        await factory.SeedSecondClinicPatientAsync();
        await SeedAsync(factory, ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(5)));
        using var admin = await AdminAsync(factory);
        admin.DefaultRequestHeaders.Add("X-Clinic-Id", OtherClinic.ToString());

        sender.Allowed = false;
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        gateway.Creations.Should().BeEmpty();
        sender.Allowed = true;
        (await admin.PostAsJsonAsync("/subscriptions/checkout", new { plan = "essencial", cycle = "monthly", clinicId = OtherClinic })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await StoredCheckoutsAsync(factory)).Should().ContainSingle().Which.ClinicId.Should().Be(SeedClinic);
        (await admin.PostAsJsonAsync("/subscriptions/checkout", new { plan = "gold", cycle = "monthly" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PaidTrialConvertsTheSameRowOnceAndAuditsWithoutSensitiveData()
    {
        var gateway = new CheckoutGateway();
        await using var factory = Factory(gateway);
        var trial = ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(-1));
        await SeedAsync(factory, trial);
        var reminder = new TrialReminderDelivery
        {
            ClinicId = SeedClinic, SubscriptionId = trial.Id, UserId = Guid.NewGuid(), TrialEndsAt = trial.CurrentPeriodEnd!.Value,
            DaysBefore = 1, Sequence = 1, RequestedBy = Guid.NewGuid(), NextAttemptAt = trial.CurrentPeriodEnd!.Value
        };
        await factory.WithDbContextAsync(async db => { db.TrialReminderDeliveries.Add(reminder); await db.SaveChangesAsync(); });
        using var admin = await AdminAsync(factory);
        using var anonymous = factory.CreateClient();
        var session = await StartAsync(admin, gateway);
        gateway.Creations.Single().Customer.Should().BeNull();
        gateway.Creations.Single().Email.Should().Be(AdminEmail);
        (await admin.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current"))!.CheckoutPending.Should().BeTrue();

        gateway.Pay(session);
        (await CompletedAsync(anonymous, session)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await CompletedAsync(anonymous, session)).StatusCode.Should().Be(HttpStatusCode.OK);

        var row = await RowAsync(factory);
        row.Id.Should().Be(trial.Id);
        row.Status.Should().Be("active");
        row.StripeSubscriptionId.Should().Be("sub_1");
        row.StripeCustomerId.Should().Be("cus_1");
        var checkout = (await StoredCheckoutsAsync(factory)).Single();
        checkout.CompletedAt.Should().NotBeNull();
        checkout.ClosedAt.Should().NotBeNull();
        checkout.ReplacesSubscriptionId.Should().Be(trial.StripeSubscriptionId);
        var audits = await AuditsAsync(factory);
        audits.Select(x => x.Action).Should().BeEquivalentTo(["subscription.checkout.started", "subscription.checkout.completed"]);
        audits.Should().OnlyContain(x => x.ClinicId == SeedClinic && x.EntityId == trial.Id && x.EntityName == "ClinicSubscription");
        audits.Single(x => x.Action.EndsWith("started")).UserId.Should().NotBeNull();
        audits.Single(x => x.Action.EndsWith("completed")).UserId.Should().BeNull();
        foreach (var audit in audits)
            audit.PayloadJson.Should().Contain("\"origin\":\"trial\"").And.Contain("\"previousStatus\":\"trialing\"")
                .And.NotContain("@").And.NotContain("http").And.NotContain("sub_").And.NotContain("cus_").And.NotContain("cs_test");
        (await admin.GetAsync("/patients")).StatusCode.Should().Be(HttpStatusCode.OK);

        await factory.WithDbContextAsync(async db =>
        {
            (await new LocalTrialExpirationProcessor(db, new HttpContextAccessor()).ProcessAsync(DateTimeOffset.UtcNow.AddYears(1), default)).Should().Be(0);
            (await db.TrialReminderDeliveries.IgnoreQueryFilters().CountAsync()).Should().Be(1);
        });
        await factory.WithDbContextAsync(async db =>
        {
            // Manual rows are discarded even with mail disabled, so nothing is sent here.
            var options = new TrialReminderOptions();
            await new TrialReminderProcessor(db, new HttpContextAccessor(), TimeProvider.System, options,
                new TrialReminderMailer(options), NullLogger<TrialReminderProcessor>.Instance).ProcessAsync(default);
            (await db.TrialReminderDeliveries.IgnoreQueryFilters().SingleAsync()).SkippedAt.Should().NotBeNull();
        });
    }

    [Fact]
    public async Task CanceledClinicReusesItsCustomerAndLateEventsOfTheOldSubscriptionChangeNothing()
    {
        var gateway = new CheckoutGateway();
        await using var factory = Factory(gateway);
        var canceled = Canceled();
        await SeedAsync(factory, canceled);
        using var admin = await AdminAsync(factory);
        using var anonymous = factory.CreateClient();
        var session = await StartAsync(admin, gateway);
        gateway.Creations.Single().Customer.Should().Be("cus_old");
        gateway.Creations.Single().Email.Should().BeNull();
        gateway.Pay(session, customer: "cus_old");
        (await CompletedAsync(anonymous, session)).StatusCode.Should().Be(HttpStatusCode.OK);

        gateway.Subscriptions["sub_old"] = State("sub_old", "cus_old", "canceled");
        (await WebhookAsync(anonymous, "customer.subscription.deleted", "sub_old")).StatusCode.Should().Be(HttpStatusCode.OK);
        var row = await RowAsync(factory);
        row.Id.Should().Be(canceled.Id);
        row.Status.Should().Be("active");
        row.StripeSubscriptionId.Should().Be("sub_1");
    }

    [Fact]
    public async Task SameChoiceReusesTheSessionAndAnotherChoiceExpiresItFirst()
    {
        var gateway = new CheckoutGateway();
        await using var factory = Factory(gateway);
        await SeedAsync(factory, ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(5)));
        using var admin = await AdminAsync(factory);
        var first = await UrlAsync(admin, Choice);
        (await UrlAsync(admin, Choice)).Should().Be(first);
        gateway.Creations.Should().ContainSingle();

        (await UrlAsync(admin, new("clinica", "annual"))).Should().NotBe(first);
        gateway.Expired.Should().Equal("cs_test_1");
        var stored = await StoredCheckoutsAsync(factory);
        stored.Should().HaveCount(2);
        stored.Should().ContainSingle(x => x.ClosedAt == null).Which.Plan.Should().Be("clinica");
    }

    [Theory]
    [InlineData("expire", HttpStatusCode.BadGateway)]
    [InlineData("expire-timeout", HttpStatusCode.GatewayTimeout)]
    [InlineData("read", HttpStatusCode.BadGateway)]
    [InlineData("read-timeout", HttpStatusCode.GatewayTimeout)]
    [InlineData("read-missing", HttpStatusCode.BadGateway)]
    public async Task NoSecondSessionWhenTheOpenOneCannotBeReadOrExpired(string failure, HttpStatusCode expected)
    {
        var gateway = new CheckoutGateway();
        await using var factory = Factory(gateway);
        await SeedAsync(factory, ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(5)));
        using var admin = await AdminAsync(factory);
        await UrlAsync(admin, Choice);
        Exception error = failure.EndsWith("timeout") ? new TaskCanceledException("private-detail") : new HttpRequestException("private-detail");
        if (failure.StartsWith("expire")) gateway.ExpireError = error;
        else if (failure == "read-missing") gateway.Sessions.Clear();
        else gateway.ReadError = error;

        var response = await admin.PostAsJsonAsync("/subscriptions/checkout", new SubscriptionCheckoutRequest("clinica", "annual"));
        response.StatusCode.Should().Be(expected);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("private-detail");
        gateway.Creations.Should().ContainSingle();
        (await StoredCheckoutsAsync(factory)).Should().ContainSingle().Which.ClosedAt.Should().BeNull();
        (await RowAsync(factory)).Status.Should().Be("trialing");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PaymentMadeWhileChangingTheChoiceIsActivatedInstead(bool duringExpiration)
    {
        var gateway = new CheckoutGateway();
        await using var factory = Factory(gateway);
        await SeedAsync(factory, ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(5)));
        using var admin = await AdminAsync(factory);
        await UrlAsync(admin, Choice);
        if (duringExpiration)
            gateway.OnExpire = id => { gateway.Pay(id); throw new HttpRequestException("already complete"); };
        else gateway.Pay("cs_test_1");

        (await admin.PostAsJsonAsync("/subscriptions/checkout", new SubscriptionCheckoutRequest("clinica", "annual"))).StatusCode.Should().Be(HttpStatusCode.Conflict);
        gateway.Creations.Should().ContainSingle();
        (await RowAsync(factory)).StripeSubscriptionId.Should().Be("sub_1");
    }

    [Fact]
    public async Task CompleteButUnpaidSessionBlocksAnotherOne()
    {
        var gateway = new CheckoutGateway();
        await using var factory = Factory(gateway);
        await SeedAsync(factory, ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(5)));
        using var admin = await AdminAsync(factory);
        await UrlAsync(admin, Choice);
        gateway.Sessions["cs_test_1"] = gateway.Sessions["cs_test_1"] with { State = "complete" };
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        gateway.Creations.Should().ContainSingle();
    }

    [Theory]
    [InlineData("network", HttpStatusCode.BadGateway)]
    [InlineData("invalid", HttpStatusCode.BadGateway)]
    [InlineData("timeout", HttpStatusCode.GatewayTimeout)]
    public async Task FailedCreationCanBeRetried(string failure, HttpStatusCode expected)
    {
        var gateway = new CheckoutGateway
        {
            CreateError = failure switch
            {
                "network" => new HttpRequestException("private-detail"),
                "invalid" => new InvalidOperationException("private-detail"),
                _ => new TaskCanceledException("private-detail")
            }
        };
        await using var factory = Factory(gateway);
        await SeedAsync(factory, ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(5)));
        using var admin = await AdminAsync(factory);
        var response = await admin.PostAsJsonAsync("/subscriptions/checkout", Choice);
        response.StatusCode.Should().Be(expected);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("private-detail");
        (await StoredCheckoutsAsync(factory)).Single().ClosedAt.Should().NotBeNull();
        (await AuditsAsync(factory)).Should().BeEmpty();
        gateway.CreateError = null;
        await UrlAsync(admin, Choice);
    }

    [Fact]
    public async Task AbandonedCreationBlocksForTwoMinutesAndIsThenReplaced()
    {
        var gateway = new CheckoutGateway();
        await using var factory = Factory(gateway);
        var trial = ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(5));
        await SeedAsync(factory, trial);
        await factory.WithDbContextAsync(async db =>
        {
            db.ClinicSubscriptionCheckouts.Add(new ClinicSubscriptionCheckout
            {
                ClinicId = SeedClinic, Plan = "essencial", Cycle = "monthly",
                ReplacesSubscriptionId = trial.StripeSubscriptionId, ExpiresAt = DateTimeOffset.UtcNow.AddHours(2)
            });
            await db.SaveChangesAsync();
        });
        using var admin = await AdminAsync(factory);
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        gateway.Creations.Should().BeEmpty();
        await factory.WithDbContextAsync(async db =>
        {
            (await db.ClinicSubscriptionCheckouts.IgnoreQueryFilters().SingleAsync()).CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-3);
            await db.SaveChangesAsync();
        });
        await UrlAsync(admin, Choice);
    }

    [Fact]
    public async Task SyncRecoversALostWebhookAndClosesAnExpiredSession()
    {
        var gateway = new CheckoutGateway();
        await using var factory = Factory(gateway);
        var trial = ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(-1));
        await SeedAsync(factory, trial);
        using var admin = await AdminAsync(factory);
        await UrlAsync(admin, Choice);
        gateway.Sessions["cs_test_1"] = gateway.Sessions["cs_test_1"] with { State = "expired" };
        var expired = await SyncAsync(admin);
        expired.Status.Should().Be("trialing");
        expired.CheckoutPending.Should().BeFalse();
        (await StoredCheckoutsAsync(factory)).Single().ClosedAt.Should().NotBeNull();

        await UrlAsync(admin, Choice);
        gateway.Pay("cs_test_2");
        var synced = await SyncAsync(admin);
        synced.Status.Should().Be("active");
        synced.PortalAvailable.Should().BeTrue();
        synced.CheckoutAvailable.Should().BeFalse();
        (await RowAsync(factory)).Id.Should().Be(trial.Id);
    }

    [Fact]
    public async Task ExpiredEventClosesOnlyTheStoredSession()
    {
        var gateway = new CheckoutGateway();
        await using var factory = Factory(gateway);
        await SeedAsync(factory, ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(5)));
        using var admin = await AdminAsync(factory);
        using var anonymous = factory.CreateClient();
        var session = await StartAsync(admin, gateway);
        gateway.Sessions[session] = gateway.Sessions[session] with { State = "expired" };
        gateway.Sessions["cs_test_other"] = gateway.Sessions[session];
        (await WebhookAsync(anonymous, "checkout.session.expired", "cs_test_other")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await StoredCheckoutsAsync(factory)).Single().ClosedAt.Should().BeNull();
        (await WebhookAsync(anonymous, "checkout.session.expired", session)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await StoredCheckoutsAsync(factory)).Single().ClosedAt.Should().NotBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LatePaymentIsActivatedWhileTheLinkIsStillValid(bool closedLocally)
    {
        var gateway = new CheckoutGateway();
        await using var factory = Factory(gateway);
        await SeedAsync(factory, ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(-1)));
        using var admin = await AdminAsync(factory);
        using var anonymous = factory.CreateClient();
        var session = await StartAsync(admin, gateway);
        await factory.WithDbContextAsync(async db =>
        {
            var stored = await db.ClinicSubscriptionCheckouts.IgnoreQueryFilters().SingleAsync();
            stored.ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1);
            if (closedLocally) stored.ClosedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        });
        gateway.Pay(session);
        (await CompletedAsync(anonymous, session)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await RowAsync(factory)).Status.Should().Be("active");
        (await StoredCheckoutsAsync(factory)).Single().CompletedAt.Should().NotBeNull();
    }

    [Theory]
    [InlineData("terminal", false)]
    [InlineData("terminal", true)]
    [InlineData("replaced", false)]
    [InlineData("replaced", true)]
    [InlineData("plan", false)]
    [InlineData("session", false)]
    [InlineData("customer", false)]
    [InlineData("subscription-customer", false)]
    [InlineData("other-clinic-subscription", false)]
    [InlineData("other-clinic-subscription", true)]
    [InlineData("other-clinic-customer", false)]
    public async Task PaymentThatCannotBeLinkedIsRecordedOnceAndMovesNothing(string reason, bool closedLocally)
    {
        var gateway = new CheckoutGateway();
        await using var factory = Factory(gateway);
        var original = reason == "customer" ? Canceled() : ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(-1));
        await SeedAsync(factory, original);
        await factory.SeedSecondClinicPatientAsync();
        using var admin = await AdminAsync(factory);
        using var anonymous = factory.CreateClient();
        var session = await StartAsync(admin, gateway);
        gateway.Pay(session, customer: reason == "customer" ? "cus_foreign" : "cus_1");
        var paidSession = session;
        switch (reason)
        {
            case "terminal":
                gateway.Subscriptions["sub_1"] = State("sub_1", "cus_1", "canceled");
                break;
            case "plan":
                gateway.Sessions[session] = gateway.Sessions[session] with { Plan = "clinica" };
                break;
            case "session":
                gateway.Sessions[paidSession = "cs_test_other"] = gateway.Sessions[session];
                break;
            case "subscription-customer":
                gateway.Subscriptions["sub_1"] = State("sub_1", "cus_foreign", "active");
                break;
        }
        await factory.WithDbContextAsync(async db =>
        {
            if (reason == "replaced")
                (await db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync()).StripeSubscriptionId = "sub_current";
            if (reason.StartsWith("other-clinic"))
                db.ClinicSubscriptions.Add(new ClinicSubscription
                {
                    ClinicId = OtherClinic, Status = "active", Plan = "essencial", Cycle = "monthly",
                    StripeSubscriptionId = reason.EndsWith("subscription") ? "sub_1" : "sub_foreign",
                    StripeCustomerId = reason.EndsWith("customer") ? "cus_1" : "cus_foreign"
                });
            if (closedLocally)
                (await db.ClinicSubscriptionCheckouts.IgnoreQueryFilters().SingleAsync()).ClosedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        });
        var before = await RowsAsync(factory);

        (await CompletedAsync(anonymous, paidSession)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await CompletedAsync(anonymous, paidSession)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await RowsAsync(factory)).Should().BeEquivalentTo(before);
        var checkout = (await StoredCheckoutsAsync(factory)).Single();
        checkout.CompletedAt.Should().BeNull();
        checkout.ClosedAt.Should().NotBeNull();
        checkout.StripeSubscriptionId.Should().Be("sub_1");
        (await AuditsAsync(factory)).Should().ContainSingle(x => x.Action == "subscription.checkout.unlinked").Which.UserId.Should().BeNull();
    }

    [Fact]
    public async Task UnsettledSubscriptionStateKeepsTheExpiredTrialBlocked()
    {
        var gateway = new CheckoutGateway();
        await using var factory = Factory(gateway);
        await SeedAsync(factory, ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(-1)));
        using var admin = await AdminAsync(factory);
        await UrlAsync(admin, Choice);
        gateway.Pay("cs_test_1");
        gateway.Subscriptions["sub_1"] = State("sub_1", "cus_1", "incomplete");
        (await admin.PostAsync("/subscriptions/sync", null)).StatusCode.Should().Be(HttpStatusCode.BadGateway);
        (await RowAsync(factory)).Status.Should().Be("trialing");
        (await StoredCheckoutsAsync(factory)).Single().ClosedAt.Should().BeNull();
        (await admin.GetAsync("/patients")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task CheckoutIsLimitedPerClinic()
    {
        var gateway = new CheckoutGateway();
        await using var factory = Factory(gateway);
        await SeedAsync(factory, ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(5)));
        using var admin = await AdminAsync(factory);
        for (var attempt = 0; attempt < 5; attempt++) await UrlAsync(admin, Choice);
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    private static ApiTestFactory Factory(CheckoutGateway gateway) => new(subscriptionGateway: gateway, invitationSender: new Sender());

    private static Task<HttpClient> AdminAsync(ApiTestFactory factory) => factory.CreateAuthenticatedClientAsync(AdminEmail, Password);

    internal static ClinicSubscription Canceled() => new()
    {
        ClinicId = SeedClinic, StripeCustomerId = "cus_old", StripeSubscriptionId = "sub_old",
        Status = "canceled", Plan = "essencial", Cycle = "monthly"
    };

    internal static SubscriptionState State(string id, string customer, string status, string plan = "essencial", string cycle = "monthly") =>
        new(id, customer, status, plan, cycle, DateTimeOffset.UtcNow.AddMonths(1), false, false);

    private static Task SeedAsync(ApiTestFactory factory, ClinicSubscription row) => factory.WithDbContextAsync(async db =>
    {
        db.ClinicSubscriptions.Add(row);
        await db.SaveChangesAsync();
    });

    private static Task<ClinicSubscription> RowAsync(ApiTestFactory factory) => factory.WithDbContextAsync(db =>
        db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync(x => x.ClinicId == SeedClinic));

    private static Task<List<ClinicSubscription>> RowsAsync(ApiTestFactory factory) => factory.WithDbContextAsync(db =>
        db.ClinicSubscriptions.IgnoreQueryFilters().AsNoTracking().ToListAsync());

    private static Task<List<ClinicSubscriptionCheckout>> StoredCheckoutsAsync(ApiTestFactory factory) => factory.WithDbContextAsync(db =>
        db.ClinicSubscriptionCheckouts.IgnoreQueryFilters().AsNoTracking().ToListAsync());

    private static Task<List<AuditLog>> AuditsAsync(ApiTestFactory factory) => factory.WithDbContextAsync(db =>
        db.AuditLogs.IgnoreQueryFilters().AsNoTracking().Where(x => x.Action.StartsWith("subscription.checkout.")).ToListAsync());

    private static async Task<string> UrlAsync(HttpClient admin, SubscriptionCheckoutRequest choice)
    {
        var response = await admin.PostAsJsonAsync("/subscriptions/checkout", choice);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        return (await response.Content.ReadFromJsonAsync<SubscriptionCheckoutResponse>())!.CheckoutUrl;
    }

    private static async Task<string> StartAsync(HttpClient admin, CheckoutGateway gateway)
    {
        await UrlAsync(admin, Choice);
        return $"cs_test_{gateway.Creations.Count}";
    }

    private static async Task<CurrentSubscriptionResponse> SyncAsync(HttpClient admin)
    {
        var response = await admin.PostAsync("/subscriptions/sync", null);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<CurrentSubscriptionResponse>())!;
    }

    internal static Task<HttpResponseMessage> CompletedAsync(HttpClient client, string session) =>
        WebhookAsync(client, "checkout.session.completed", session);

    internal static Task<HttpResponseMessage> WebhookAsync(HttpClient client, string type, string objectId)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/stripe/subscriptions")
        {
            Content = new StringContent($"{type}|{objectId}", Encoding.UTF8, "application/json")
        };
        request.Headers.Add("Stripe-Signature", "valid");
        return client.SendAsync(request);
    }

    private sealed class Sender : ISubscriptionInvitationSender
    {
        public bool Allowed { get; set; } = true;
        public bool AllowsRecipient(string email) => Allowed;
        public Task SendAsync(string recipient, string plan, string cycle, string token, DateTimeOffset expiresAt, InvitationTrial? trial, CancellationToken ct) => Task.CompletedTask;
    }

    internal sealed class CheckoutGateway : ISubscriptionGateway
    {
        public bool Enabled => true;
        public ConcurrentQueue<(Guid Reference, string? Customer, string? Email)> Creations { get; } = new();
        public ConcurrentDictionary<string, SubscriptionCheckout> Sessions { get; } = new();
        public ConcurrentDictionary<string, SubscriptionState> Subscriptions { get; } = new();
        public ConcurrentQueue<string> Expired { get; } = new();
        public Exception? CreateError { get; set; }
        public Exception? ReadError { get; set; }
        public Exception? ExpireError { get; set; }
        public Action<string>? OnExpire { get; set; }
        public Func<Task>? OnSubscriptionRead { get; set; }

        public void Pay(string session, string customer = "cus_1")
        {
            var number = session[(session.LastIndexOf('_') + 1)..];
            // An immediate charge: the trial conversion has its own tests in SubscriptionTrialTests.
            var paid = Sessions[session] with { TrialDays = 0, Paid = true, State = "complete", CustomerId = customer, SubscriptionId = "sub_" + number, Url = "" };
            Sessions[session] = paid;
            Subscriptions[paid.SubscriptionId] = State(paid.SubscriptionId, customer, "active", paid.Plan, paid.Cycle);
        }

        public Task<ClinicCheckoutSession> CreateClinicCheckoutAsync(Guid reference, string? customerId, string? adminEmail, string plan, string cycle, int trialDays, DateTimeOffset expiresAt, CancellationToken ct)
        {
            if (CreateError is not null) return Task.FromException<ClinicCheckoutSession>(CreateError);
            Creations.Enqueue((reference, customerId, adminEmail));
            var id = $"cs_test_{Creations.Count}";
            var url = "https://checkout.stripe.test/" + id;
            Sessions[id] = new(reference, adminEmail ?? "", false, false, "", "", plan, cycle, SubscriptionCheckout.ClinicFlow, "open", url, TrialDays: trialDays);
            return Task.FromResult(new ClinicCheckoutSession(id, url));
        }

        public Task ExpireCheckoutAsync(string checkoutId, CancellationToken ct)
        {
            OnExpire?.Invoke(checkoutId);
            if (ExpireError is not null) return Task.FromException(ExpireError);
            Expired.Enqueue(checkoutId);
            Sessions[checkoutId] = Sessions[checkoutId] with { State = "expired", Url = "" };
            return Task.CompletedTask;
        }

        // Like the real gateway, a session it does not know is reported as missing.
        public Task<CheckoutResolution> ResolveStuckCheckoutAsync(string checkoutId, CancellationToken ct) =>
            Task.FromResult(Sessions.ContainsKey(checkoutId) ? CheckoutResolution.Unresolved : CheckoutResolution.Missing);

        public Task<SubscriptionCheckout?> GetCheckoutAsync(string checkoutId, CancellationToken ct) => ReadError is not null
            ? Task.FromException<SubscriptionCheckout?>(ReadError)
            : Task.FromResult(Sessions.GetValueOrDefault(checkoutId));

        public async Task<SubscriptionState?> GetSubscriptionAsync(string subscriptionId, CancellationToken ct)
        {
            if (OnSubscriptionRead is not null) await OnSubscriptionRead();
            return Subscriptions.GetValueOrDefault(subscriptionId);
        }

        public Task<SubscriptionWebhook?> ParseWebhookAsync(string body, string signature, CancellationToken ct)
        {
            var parts = body.Split('|');
            return Task.FromResult<SubscriptionWebhook?>(new(parts[0], parts[1], false));
        }

        public Task<string> CreateCheckoutAsync(Guid reference, string adminEmail, string plan, string cycle, int trialDays, DateTimeOffset expiresAt, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<string> CreatePortalAsync(string customerId, CancellationToken ct) => Task.FromResult("https://billing.stripe.test/session");
    }
}
