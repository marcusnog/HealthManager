using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using HealthManager.Api;
using HealthManager.Application;
using HealthManager.Domain;
using HealthManager.Infrastructure;
using HealthManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace HealthManager.Tests.Integration;

/// <summary>Card trial (sub_ trialing). The local test (local_test_* markers) is covered elsewhere and never mixes with it.</summary>
public sealed class SubscriptionTrialTests
{
    private const string Password = "ChangeMe123!";
    private const string AdminEmail = "admin@clinicaaurora.com";
    private const string Buyer = "trial-buyer@example.invalid";
    private static readonly Guid SeedClinic = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly SubscriptionSignupRequest Signup = new(Buyer, "essencial", "monthly", Guid.NewGuid(), 9900, 7);
    private static readonly SubscriptionCheckoutRequest Choice = new("essencial", "monthly", 9900, 7);

    // ---- Entitlement and confirmation of what was displayed ----

    [Fact]
    public async Task NewSignupGetsTheTrialAndTheOfferIsPublic()
    {
        await using var host = Host();
        (await host.Anonymous.GetStringAsync("/subscriptions/availability")).Should().Be("""{"enabled":true,"registrationByEmail":true,"mode":"test","trialDays":7}""");
        (await host.Anonymous.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.OK);
        host.Gateway.SignupTrials.Should().Equal(7);
    }

    [Theory]
    [InlineData(true, 7, 0)]
    [InlineData(false, 0, 7)]
    public async Task SignupConditionDivergingInEitherDirectionWritesNothingAndCallsNothing(bool contractedBefore, int expected, int applied)
    {
        await using var host = Host();
        if (contractedBefore) await SeedPendingAsync(host, Buyer, session: "cs_test_old", closed: true);
        var response = await host.Anonymous.PostAsJsonAsync("/subscriptions/signups",
            Signup with { AdminEmail = Buyer.ToUpperInvariant(), ExpectedTrialDays = expected });
        await AssertTrialChangedAsync(response, applied);
        host.Gateway.SignupTrials.Should().BeEmpty();
        await host.Factory.WithDbContextAsync(async db =>
            (await db.PendingSubscriptionSignups.CountAsync(x => x.ClosedAt == null)).Should().Be(0));

        (await host.Anonymous.PostAsJsonAsync("/subscriptions/signups", Signup with { ExpectedTrialDays = applied })).StatusCode.Should().Be(HttpStatusCode.OK);
        host.Gateway.SignupTrials.Should().Equal(applied);
    }

    [Fact]
    public async Task LiveRequiresTheExpectedTrialAndIgnoresTestHistory()
    {
        await using var host = Host(SubscriptionMode.Live);
        await SeedPendingAsync(host, Buyer, session: "cs_test_old", closed: true);
        (await host.Anonymous.PostAsJsonAsync("/subscriptions/signups", Signup with { ExpectedTrialDays = null })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        host.Gateway.SignupTrials.Should().BeEmpty();
        (await host.Anonymous.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.OK);
        host.Gateway.SignupTrials.Should().Equal(7);

        await host.Factory.WithDbContextAsync(async db => { db.ClinicSubscriptions.Add(ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(5))); await db.SaveChangesAsync(); });
        using var admin = await AdminAsync(host);
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice with { ExpectedTrialDays = null })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        host.Gateway.ClinicTrials.Should().BeEmpty();
    }

    [Fact]
    public async Task SameTabRetryNeverStartsAnotherSessionWithOtherConditions()
    {
        await using var host = Host();
        (await host.Anonymous.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.OK);
        // A late confirmation of an older signup removes the entitlement between the two attempts.
        await SeedPendingAsync(host, Buyer, session: "cs_test_old", closed: true);
        await AssertTrialChangedAsync(await host.Anonymous.PostAsJsonAsync("/subscriptions/signups", Signup), 0);
        host.Gateway.SignupTrials.Should().Equal(7);
        await host.Factory.WithDbContextAsync(async db =>
            (await db.PendingSubscriptionSignups.CountAsync(x => x.ClosedAt == null)).Should().Be(1));
    }

    [Theory]
    [InlineData("trialing", 5, 7)]
    [InlineData("canceled", -5, 7)]
    public async Task LocalTestClinicGetsTheTrialOnce(string status, int days, int offered)
    {
        await using var host = Host();
        var row = ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(days));
        row.Status = status;
        await SeedRowAsync(host, row);
        using var admin = await AdminAsync(host);
        var current = (await admin.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current"))!;
        current.TrialDays.Should().Be(offered);
        current.StripeTrial.Should().BeNull();

        await AssertTrialChangedAsync(await admin.PostAsJsonAsync("/subscriptions/checkout", Choice with { ExpectedTrialDays = 0 }), 7);
        host.Gateway.ClinicTrials.Should().BeEmpty();
        await host.Factory.WithDbContextAsync(async db => (await db.ClinicSubscriptionCheckouts.IgnoreQueryFilters().CountAsync()).Should().Be(0));
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.OK);
        host.Gateway.ClinicTrials.Should().Equal(7);
    }

    [Theory]
    [InlineData("email")]
    [InlineData("checkout")]
    [InlineData("canceled-link")]
    public async Task ClinicThatAlreadyContractedPaysTodayAfterConfirming(string history)
    {
        await using var host = Host();
        var row = history == "canceled-link" ? ClinicCheckoutTests.Canceled() : ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(5));
        await SeedRowAsync(host, row);
        if (history == "email") await SeedPendingAsync(host, AdminEmail, session: null, closed: true);
        if (history == "checkout")
            await host.Factory.WithDbContextAsync(async db =>
            {
                db.ClinicSubscriptionCheckouts.Add(new ClinicSubscriptionCheckout
                {
                    ClinicId = SeedClinic, Plan = "essencial", Cycle = "monthly", ReplacesSubscriptionId = row.StripeSubscriptionId,
                    StripeCheckoutSessionId = "cs_test_old", StripeSubscriptionId = "sub_old_trial", ClosedAt = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync();
            });
        // The unlinked history must be terminal, otherwise a second contract is refused altogether.
        host.Gateway.Subscriptions["sub_old_trial"] = State("sub_old_trial", "canceled", trial: true);
        using var admin = await AdminAsync(host);
        (await admin.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current"))!.TrialDays.Should().Be(0);
        await AssertTrialChangedAsync(await admin.PostAsJsonAsync("/subscriptions/checkout", Choice), 0);
        host.Gateway.ClinicTrials.Should().BeEmpty();
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice with { ExpectedTrialDays = 0 })).StatusCode.Should().Be(HttpStatusCode.OK);
        host.Gateway.ClinicTrials.Should().Equal(0);
    }

    [Fact]
    public async Task OpenSessionWithAnotherConditionIsExpiredBeforeTheNewOne()
    {
        await using var host = Host();
        await SeedRowAsync(host, ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(5)));
        using var admin = await AdminAsync(host);
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.OK);
        host.Gateway.ClinicTrials.Should().Equal(7);
        await SeedPendingAsync(host, AdminEmail, session: null, closed: true);
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice with { ExpectedTrialDays = 0 })).StatusCode.Should().Be(HttpStatusCode.OK);
        host.Gateway.Expired.Should().Equal("cs_test_1");
        host.Gateway.ClinicTrials.Should().Equal(7, 0);
    }

    // ---- Signup: trial started, invitation and completion ----

    [Fact]
    public async Task StartedTrialInvitesOnboardsAndIsNeverMistakenForALocalTest()
    {
        await using var host = Host();
        await StartSignupTrialAsync(host);
        var mail = await host.Sender.ReceiveAsync();
        mail.Trial.Should().Be(new InvitationTrial(host.Gateway.Subscriptions["sub_signup"].TrialEnd!.Value, 9900, false));
        await WaitForSentAsync(host);
        (await WebhookAsync(host, "checkout.session.completed", "cs_test_signup")).StatusCode.Should().Be(HttpStatusCode.OK);
        await host.Factory.WithDbContextAsync(async db =>
        {
            var pending = await db.PendingSubscriptionSignups.SingleAsync();
            pending.PaidAt.Should().NotBeNull();
            pending.StripeStatus.Should().Be("trialing");
            pending.InvitationNextAttemptAt.Should().BeNull();
            (await db.AuditLogs.IgnoreQueryFilters().Where(x => x.Action.StartsWith("subscription.signup.")).Select(x => x.Action).ToListAsync())
                .Should().Equal("subscription.signup.trial_started");
        });
        using var platform = await host.Factory.CreateAuthenticatedClientAsync("platform@healthmanager.local", Password);
        await AssertInventoryTrialAsync(platform, "pending");

        (await host.Anonymous.PostAsJsonAsync("/subscriptions/complete", new SubscriptionCompleteRequest(mail.Token, "Clínica Teste", "Ana", Password)))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        using var buyer = await host.Factory.CreateAuthenticatedClientAsync(Buyer, Password);
        var current = (await buyer.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current"))!;
        current.Status.Should().Be("trialing");
        current.StripeTrial.Should().BeTrue();
        current.TrialDays.Should().BeNull();
        current.PortalAvailable.Should().BeTrue();
        current.CurrentPeriodEnd.Should().Be(host.Gateway.Subscriptions["sub_signup"].TrialEnd);
        (await buyer.GetAsync("/patients")).StatusCode.Should().Be(HttpStatusCode.OK);
        await AssertInventoryTrialAsync(platform, "registered");

        var expiring = await platform.GetFromJsonAsync<JsonElement>("/platform/subscriptions/expiring-trials");
        expiring.GetProperty("totalCount").GetInt32().Should().Be(0);
        var id = await host.Factory.WithDbContextAsync(async db => (await db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync()));
        (await platform.PostAsJsonAsync($"/platform/subscriptions/{id.Id}/trial", new { action = "extend", days = 5, revision = id.Revision }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        await host.Factory.WithDbContextAsync(async db =>
            (await new LocalTrialExpirationProcessor(db, new HttpContextAccessor()).ProcessAsync(DateTimeOffset.UtcNow.AddYears(1), default)).Should().Be(0));
    }

    [Theory]
    [InlineData("trialing", true)]
    [InlineData("active", true)]
    [InlineData("past_due", true)]
    [InlineData("unpaid", false)]
    [InlineData("canceled", false)]
    [InlineData("paused", false)]
    public async Task CompletionAndResendFollowTheStatus(string status, bool onboards)
    {
        await using var host = Host();
        await StartSignupTrialAsync(host);
        var mail = await host.Sender.ReceiveAsync();
        await WaitForSentAsync(host);
        host.Gateway.Subscriptions["sub_signup"] = host.Gateway.Subscriptions["sub_signup"] with { Status = status };
        (await WebhookAsync(host, "customer.subscription.updated", "sub_signup")).StatusCode.Should().Be(HttpStatusCode.OK);
        await host.Factory.WithDbContextAsync(async db =>
        {
            (await db.PendingSubscriptionSignups.SingleAsync()).InvitationLastRequestedAt = DateTimeOffset.UtcNow.AddMinutes(-6);
            await db.SaveChangesAsync();
        });
        (await host.Anonymous.PostAsJsonAsync("/subscriptions/resend", new SubscriptionResendRequest(Buyer))).StatusCode.Should().Be(HttpStatusCode.Accepted);
        if (onboards)
        {
            var repeated = await host.Sender.ReceiveAsync();
            (repeated.Trial is not null).Should().Be(status == "trialing");
        }
        (await host.Anonymous.PostAsJsonAsync("/subscriptions/complete", new SubscriptionCompleteRequest(mail.Token, "Clínica Teste", "Ana", Password)))
            .StatusCode.Should().Be(onboards ? HttpStatusCode.NoContent : HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    public async Task LateConfirmationOfAnEndedTrialStillLinksAndInvites(string status)
    {
        await using var host = Host();
        await StartSignupTrialAsync(host, status);
        var mail = await host.Sender.ReceiveAsync();
        mail.Trial.Should().BeNull();
        await host.Factory.WithDbContextAsync(async db =>
            (await db.PendingSubscriptionSignups.SingleAsync()).StripeStatus.Should().Be(status));
    }

    [Fact]
    public async Task LateConfirmationOfACanceledTrialIsRecordedAndUsesUpTheTrial()
    {
        await using var host = Host();
        await StartSignupTrialAsync(host, "canceled");
        await host.Factory.WithDbContextAsync(async db =>
        {
            var pending = await db.PendingSubscriptionSignups.SingleAsync();
            pending.PaidAt.Should().NotBeNull();
            pending.ClosedAt.Should().NotBeNull();
            pending.InvitationNextAttemptAt.Should().BeNull();
        });
        await AssertTrialChangedAsync(await host.Anonymous.PostAsJsonAsync("/subscriptions/signups", Signup with { AttemptId = Guid.NewGuid() }), 0);
    }

    [Theory]
    [InlineData("length")]
    [InlineData("missing-dates")]
    [InlineData("untrialed-session")]
    public async Task IncoherentTrialIsRecordedAsUnlinkedWithoutFailingTheWebhook(string reason)
    {
        await using var host = Host();
        (await host.Anonymous.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.OK);
        host.Gateway.ConfirmSignupTrial("trialing");
        var state = host.Gateway.Subscriptions["sub_signup"];
        if (reason == "length") host.Gateway.Subscriptions["sub_signup"] = state with { TrialEnd = state.TrialStart!.Value.AddDays(30) };
        if (reason == "missing-dates") host.Gateway.Subscriptions["sub_signup"] = state with { TrialStart = null, TrialEnd = null };
        if (reason == "untrialed-session")
            host.Gateway.Sessions["cs_test_signup"] = host.Gateway.Sessions["cs_test_signup"] with { TrialDays = 0, TrialStarted = false, Paid = true };
        for (var delivery = 0; delivery < 2; delivery++)
            (await WebhookAsync(host, "checkout.session.completed", "cs_test_signup")).StatusCode.Should().Be(HttpStatusCode.OK);
        await host.Factory.WithDbContextAsync(async db =>
        {
            (await db.PendingSubscriptionSignups.SingleAsync()).PaidAt.Should().BeNull();
            (await db.AuditLogs.IgnoreQueryFilters().CountAsync(x => x.Action == "subscription.signup.unlinked")).Should().Be(1);
        });
        host.Logs.Errors.Should().Contain(4701);
    }

    [Fact]
    public async Task CompleteSignupSessionWithoutConfirmationIsNeverSilent()
    {
        await using var host = Host();
        (await host.Anonymous.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.OK);
        host.Gateway.ConfirmSignupTrial("trialing");
        host.Gateway.Sessions["cs_test_signup"] = host.Gateway.Sessions["cs_test_signup"] with { TrialStarted = false };
        (await WebhookAsync(host, "checkout.session.completed", "cs_test_signup")).StatusCode.Should().Be(HttpStatusCode.OK);
        host.Logs.Errors.Should().Equal(4702);
    }

    // ---- Reminder before the first charge ----

    [Fact]
    public async Task TrialWillEndSendsTheInvitationAgainExactlyOnce()
    {
        await using var host = Host();
        await StartSignupTrialAsync(host);
        await host.Sender.ReceiveAsync();
        await WaitForSentAsync(host);
        await AgeInvitationAsync(host, daysLeft: 3);
        for (var delivery = 0; delivery < 2; delivery++)
            (await WebhookAsync(host, "customer.subscription.trial_will_end", "sub_signup")).StatusCode.Should().Be(HttpStatusCode.OK);
        var reminder = await host.Sender.ReceiveAsync();
        reminder.Trial!.Cancels.Should().BeFalse();
        await WaitForSentAsync(host);
        (await WebhookAsync(host, "customer.subscription.trial_will_end", "sub_signup")).StatusCode.Should().Be(HttpStatusCode.OK);
        await AssertNothingQueuedAsync(host);
    }

    [Fact]
    public async Task CanceledTrialIsNeverRemindedAndAResendSaysNothingWillBeCharged()
    {
        await using var host = Host();
        await StartSignupTrialAsync(host);
        await host.Sender.ReceiveAsync();
        await WaitForSentAsync(host);
        await AgeInvitationAsync(host, daysLeft: 3);
        host.Gateway.Subscriptions["sub_signup"] = host.Gateway.Subscriptions["sub_signup"] with { CancelAtPeriodEnd = true };
        (await WebhookAsync(host, "customer.subscription.trial_will_end", "sub_signup")).StatusCode.Should().Be(HttpStatusCode.OK);
        await AssertNothingQueuedAsync(host);
        (await host.Anonymous.PostAsJsonAsync("/subscriptions/resend", new SubscriptionResendRequest(Buyer))).StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await host.Sender.ReceiveAsync()).Trial!.Cancels.Should().BeTrue();
    }

    [Fact]
    public async Task InvitationWaitsForTheProviderToConfirmTheTrial()
    {
        await using var host = Host();
        (await host.Anonymous.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.OK);
        host.Gateway.ConfirmSignupTrial("trialing");
        // The first read links the signup, the second is the delivery and fails.
        var reads = 0;
        host.Gateway.OnRead = _ => { if (Interlocked.Increment(ref reads) == 3) throw new HttpRequestException("unavailable"); };
        (await WebhookAsync(host, "checkout.session.completed", "cs_test_signup")).StatusCode.Should().Be(HttpStatusCode.OK);
        await UntilAsync(() => host.Factory.WithDbContextAsync(async db =>
        {
            var pending = await db.PendingSubscriptionSignups.SingleAsync();
            return pending.InvitationAttempts == 1 && pending.InvitationLeaseUntil == null && pending.InvitationSentAt == null && pending.InvitationNextAttemptAt != null;
        }));
        host.Sender.Count.Should().Be(0);
    }

    // ---- Clinic checkout ----

    [Theory]
    [InlineData("trialing")]
    [InlineData("active")]
    [InlineData("past_due")]
    public async Task ClinicTrialLinksTheRowEvenWhenTheDeliveryIsLate(string status)
    {
        await using var host = Host();
        await SeedRowAsync(host, ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(-1)));
        using var admin = await AdminAsync(host);
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.OK);
        host.Gateway.ConfirmClinicTrial("cs_test_1", status);
        for (var delivery = 0; delivery < 2; delivery++)
            (await WebhookAsync(host, "checkout.session.completed", "cs_test_1")).StatusCode.Should().Be(HttpStatusCode.OK);
        var row = await RowAsync(host);
        row.Status.Should().Be(status);
        row.StripeSubscriptionId.Should().Be("sub_1");
        var current = (await admin.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current"))!;
        current.StripeTrial.Should().Be(status == "trialing" ? true : null);
        await host.Factory.WithDbContextAsync(async db =>
        {
            var audits = await db.AuditLogs.IgnoreQueryFilters().Where(x => x.Action.StartsWith("subscription.checkout.")).ToListAsync();
            audits.Select(x => x.Action).Should().BeEquivalentTo(["subscription.checkout.started", "subscription.checkout.completed"]);
            audits.Should().OnlyContain(x => x.PayloadJson.Contains("\"stripeTrial\":true") && x.PayloadJson.Contains("\"origin\":\"trial\""));
        });
    }

    [Theory]
    [InlineData("length")]
    [InlineData("paused")]
    [InlineData("untrialed-session")]
    public async Task ClinicTrialThatCanNeverSettleIsUnlinkedInsteadOfRetried(string reason)
    {
        await using var host = Host();
        var local = ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(5));
        await SeedRowAsync(host, local);
        using var admin = await AdminAsync(host);
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.OK);
        host.Gateway.ConfirmClinicTrial("cs_test_1", reason == "paused" ? "paused" : "trialing");
        var state = host.Gateway.Subscriptions["sub_1"];
        if (reason == "length") host.Gateway.Subscriptions["sub_1"] = state with { TrialEnd = state.TrialStart!.Value.AddDays(30) };
        if (reason == "untrialed-session")
            host.Gateway.Sessions["cs_test_1"] = host.Gateway.Sessions["cs_test_1"] with { TrialDays = 0, TrialStarted = false, Paid = true };
        for (var delivery = 0; delivery < 2; delivery++)
            (await WebhookAsync(host, "checkout.session.completed", "cs_test_1")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await RowAsync(host)).StripeSubscriptionId.Should().Be(local.StripeSubscriptionId);
        host.Logs.Errors.Should().Contain(4701);
    }

    [Fact]
    public async Task ConfirmedTrialSessionFoundWhileChangingTheChoiceIsActivatedInstead()
    {
        await using var host = Host();
        await SeedRowAsync(host, ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(5)));
        using var admin = await AdminAsync(host);
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice)).StatusCode.Should().Be(HttpStatusCode.OK);
        host.Gateway.ConfirmClinicTrial("cs_test_1", "trialing");
        (await admin.PostAsJsonAsync("/subscriptions/checkout", Choice with { Plan = "clinica", ExpectedAmountCents = 39900 }))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
        host.Gateway.ClinicTrials.Should().ContainSingle();
        (await RowAsync(host)).Status.Should().Be("trialing");
    }

    // ---- Access and lost webhooks ----

    [Theory]
    [InlineData("trialing", false)]
    [InlineData("active", false)]
    [InlineData("past_due", false)]
    [InlineData("incomplete", false)]
    [InlineData("incomplete_expired", true)]
    [InlineData("paused", true)]
    [InlineData("unpaid", true)]
    [InlineData("canceled", true)]
    public async Task AccessFollowsTheStripeStatus(string status, bool blocked)
    {
        await using var host = Host();
        await SeedRowAsync(host, StripeRow(status));
        using var admin = await AdminAsync(host);
        (await admin.GetAsync("/patients")).StatusCode.Should().Be(blocked ? HttpStatusCode.Forbidden : HttpStatusCode.OK);
        (await admin.GetFromJsonAsync<ClinicAccessResponse>("/auth/clinic-access"))!.Blocked.Should().Be(blocked);
    }

    [Fact]
    public async Task JobRecoversATrialThatEndedWithoutAWebhook()
    {
        await using var host = Host();
        var row = StripeRow("trialing");
        row.CurrentPeriodEnd = DateTimeOffset.UtcNow.AddHours(-3);
        await SeedRowAsync(host, row);
        host.Gateway.Subscriptions["sub_old"] = State("sub_old", "canceled", trial: true) with { CustomerId = "cus_old" };
        await ReconcileAsync(host);
        (await RowAsync(host)).Status.Should().Be("canceled");
        using var admin = await AdminAsync(host);
        (await admin.GetAsync("/patients")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task JobRotatesFailingItemsSoTheyNeverStarveTheOthers()
    {
        await using var host = Host();
        // 30 rows that always fail are older than the only one that can be reconciled.
        for (var index = 0; index < 30; index++)
            await SeedPendingAsync(host, $"failing{index}@example.invalid", $"cs_test_{index}", subscription: $"sub_fail{index}");
        await SeedPendingAsync(host, Buyer, "cs_test_ok", subscription: "sub_ok");
        host.Gateway.Subscriptions["sub_ok"] = State("sub_ok", "active", trial: true) with { CustomerId = "cus_sub_ok" };
        var reads = new ConcurrentQueue<string>();
        host.Gateway.OnRead = id => { reads.Enqueue(id); if (id.StartsWith("sub_fail")) throw new HttpRequestException("unavailable"); };

        await ReconcileAsync(host);
        reads.Should().HaveCount(25).And.NotContain("sub_ok");
        await ReconcileAsync(host);
        reads.Should().Contain("sub_ok");
        await host.Factory.WithDbContextAsync(async db =>
            (await db.PendingSubscriptionSignups.SingleAsync(x => x.AdminEmail == Buyer)).StripeStatus.Should().Be("active"));
    }

    [Fact]
    public async Task JobReadsNothingBeforeTheTrialShouldHaveEnded()
    {
        await using var host = Host();
        var row = StripeRow("trialing");
        row.CurrentPeriodEnd = DateTimeOffset.UtcNow.AddHours(-1);
        await SeedRowAsync(host, row);
        await SeedPendingAsync(host, Buyer, "cs_test_new", subscription: "sub_new", paidDaysAgo: 6);
        var reads = 0;
        host.Gateway.OnRead = _ => Interlocked.Increment(ref reads);
        await ReconcileAsync(host);
        reads.Should().Be(0);
    }

    // ---- Lost signup webhooks ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JobConfirmsASignupWhoseWebhookWasLostEvenAfterTheDeadlineClosedIt(bool closed)
    {
        await using var host = Host();
        await LoseSignupWebhookAsync(host, TimeSpan.FromHours(closed ? 30 : 1), closed);
        host.Gateway.ConfirmSignupTrial("trialing");

        await RecoverAsync(host);
        (await host.Sender.ReceiveAsync()).Trial.Should().NotBeNull();
        await WaitForSentAsync(host);
        await host.Factory.WithDbContextAsync(async db =>
        {
            var signup = await db.PendingSubscriptionSignups.SingleAsync();
            signup.PaidAt.Should().NotBeNull();
            signup.ClosedAt.Should().BeNull();
            signup.StripeSubscriptionId.Should().Be("sub_signup");
            signup.StripeStatus.Should().Be("trialing");
        });

        // The late delivery and another run change nothing and send nothing again.
        (await WebhookAsync(host, "checkout.session.completed", "cs_test_signup")).StatusCode.Should().Be(HttpStatusCode.OK);
        await RecoverAsync(host);
        await AssertNothingQueuedAsync(host);
        host.Sender.Count.Should().Be(1);
        host.Logs.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task JobLeavesAnOpenSessionAloneAndClosesAnExpiredOneOnce()
    {
        await using var host = Host();
        await LoseSignupWebhookAsync(host, TimeSpan.FromHours(1));
        host.Gateway.ConfirmSignupTrial("trialing");
        var open = host.Gateway.Sessions["cs_test_signup"] with { TrialStarted = false, State = "open", CustomerId = "", SubscriptionId = "" };
        host.Gateway.Sessions["cs_test_signup"] = open;
        await RecoverAsync(host);
        await host.Factory.WithDbContextAsync(async db =>
        {
            var signup = await db.PendingSubscriptionSignups.SingleAsync();
            signup.ClosedAt.Should().BeNull();
            signup.StripeCheckoutSessionId.Should().Be("cs_test_signup");
        });

        host.Gateway.Sessions["cs_test_signup"] = open with { State = "expired" };
        await RecoverAsync(host);
        await RecoverAsync(host);
        host.Gateway.CheckoutReads.Should().HaveCount(2);
        await host.Factory.WithDbContextAsync(async db =>
        {
            var signup = await db.PendingSubscriptionSignups.SingleAsync();
            signup.ClosedAt.Should().NotBeNull();
            signup.PaidAt.Should().BeNull();
            signup.StripeCheckoutSessionId.Should().BeNull();
        });
        // The e-mail is free again and keeps its entitlement.
        (await host.Anonymous.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.OK);
        host.Sender.Count.Should().Be(0);
    }

    [Theory]
    [InlineData("recent")]
    [InlineData("old")]
    [InlineData("other-mode")]
    [InlineData("confirmed")]
    public async Task JobReadsOnlyUnconfirmedSignupsOfItsWindowAndMode(string reason)
    {
        await using var host = Host();
        await LoseSignupWebhookAsync(host, reason switch { "recent" => TimeSpan.FromMinutes(5), "old" => TimeSpan.FromDays(8), _ => TimeSpan.FromHours(1) });
        await host.Factory.WithDbContextAsync(async db =>
        {
            var signup = await db.PendingSubscriptionSignups.SingleAsync();
            if (reason == "other-mode") signup.StripeCheckoutSessionId = "cs_live_signup";
            if (reason == "confirmed") signup.PaidAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        });
        await RecoverAsync(host);
        host.Gateway.CheckoutReads.Should().BeEmpty();
    }

    [Fact]
    public async Task JobReportsAnUnlinkableSignupOnce()
    {
        await using var host = Host();
        await LoseSignupWebhookAsync(host, TimeSpan.FromHours(1));
        host.Gateway.ConfirmSignupTrial("trialing");
        host.Gateway.Sessions["cs_test_signup"] = host.Gateway.Sessions["cs_test_signup"] with { Divergent = true, TrialStarted = false };
        await RecoverAsync(host);
        await RecoverAsync(host);
        host.Gateway.CheckoutReads.Should().ContainSingle();
        host.Logs.Errors.Should().Equal(4701);
        host.Sender.Count.Should().Be(0);
    }

    [Fact]
    public async Task JobRotatesFailingSignupsSoTheyNeverStarveTheOthers()
    {
        await using var host = Host();
        await LoseSignupWebhookAsync(host, TimeSpan.FromHours(1));
        host.Gateway.ConfirmSignupTrial("trialing");
        await host.Factory.WithDbContextAsync(async db =>
        {
            for (var index = 0; index < 30; index++)
                db.PendingSubscriptionSignups.Add(new PendingSubscriptionSignup
                {
                    AdminEmail = $"failing{index}@example.invalid", Plan = "essencial", Cycle = "monthly",
                    StripeCheckoutSessionId = $"cs_test_fail{index}", ExpiresAt = DateTimeOffset.UtcNow.AddHours(24)
                });
            await db.SaveChangesAsync();
            foreach (var row in await db.PendingSubscriptionSignups.Where(x => x.AdminEmail != Buyer).ToListAsync())
                row.CreatedAt = DateTimeOffset.UtcNow.AddHours(-1);
            await db.SaveChangesAsync();
            // The recoverable one is the last of the queue.
            (await db.PendingSubscriptionSignups.SingleAsync(x => x.AdminEmail == Buyer)).ExpiresAt = DateTimeOffset.UtcNow.AddHours(23);
            await Task.Delay(20);
            await db.SaveChangesAsync();
        });
        host.Gateway.OnCheckoutRead = id => { if (id.StartsWith("cs_test_fail")) throw new HttpRequestException("unavailable"); };

        await RecoverAsync(host);
        host.Gateway.CheckoutReads.Should().HaveCount(25).And.NotContain("cs_test_signup");
        await RecoverAsync(host);
        host.Gateway.CheckoutReads.Should().Contain("cs_test_signup");
        await host.Factory.WithDbContextAsync(async db =>
            (await db.PendingSubscriptionSignups.SingleAsync(x => x.AdminEmail == Buyer)).PaidAt.Should().NotBeNull());
    }

    // ---- PostgreSQL: entitlement, job and inventory translate to SQL ----

    [PostgreSqlFact]
    public async Task TrialQueriesRunOnPostgreSql()
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("HEALTHMANAGER_TEST_POSTGRES"))
        {
            Database = "hm_trial_test_" + Guid.NewGuid().ToString("N"), Pooling = false
        }.ConnectionString;
        await using var cleanup = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options);
        try
        {
            foreach (var mode in new[] { SubscriptionMode.Test, SubscriptionMode.Live })
            {
                await using var host = Host(mode, connection);
                if (mode == SubscriptionMode.Test)
                {
                    await SeedRowAsync(host, ClinicAccessTests.Trial(DateTimeOffset.UtcNow.AddDays(5)));
                    await SeedPendingAsync(host, "ended@example.invalid", "cs_test_ended", subscription: "sub_ended");
                }
                using var admin = await AdminAsync(host);
                (await admin.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current"))!.TrialDays.Should().Be(7);
                (await host.Anonymous.PostAsJsonAsync("/subscriptions/signups", Signup with { AdminEmail = $"{mode}@example.invalid" }))
                    .StatusCode.Should().Be(HttpStatusCode.OK);
                host.Gateway.OnRead = _ => throw new HttpRequestException("unavailable");
                await ReconcileAsync(host);
                await host.Factory.WithDbContextAsync(db => db.PendingSubscriptionSignups.Where(x => x.PaidAt == null)
                    .ExecuteUpdateAsync(x => x.SetProperty(row => row.CreatedAt, DateTimeOffset.UtcNow.AddHours(-1))));
                await RecoverAsync(host);
                host.Gateway.CheckoutReads.Should().Equal(mode == SubscriptionMode.Live ? "cs_live_signup" : "cs_test_signup");
                using var platform = await host.Factory.CreateAuthenticatedClientAsync("platform@healthmanager.local", Password);
                var inventory = await platform.GetFromJsonAsync<JsonElement>("/platform/subscriptions");
                inventory.GetProperty("items").EnumerateArray()
                    .Count(x => x.TryGetProperty("stripeTrial", out var value) && value.GetBoolean()).Should().Be(1);
            }
        }
        finally
        {
            await cleanup.Database.EnsureDeletedAsync();
        }
    }

    // ---- Fixtures ----

    private sealed record TrialHost(ApiTestFactory Factory, Gateway Gateway, Sender Sender, Logs Logs, HttpClient Anonymous) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Factory.DisposeAsync();
    }

    private static TrialHost Host(SubscriptionMode mode = SubscriptionMode.Test, string? postgres = null)
    {
        var gateway = new Gateway { Mode = mode };
        var sender = new Sender();
        var logs = new Logs();
        var factory = new ApiTestFactory(subscriptionGateway: gateway, invitationSender: sender, postgresConnectionString: postgres)
        {
            ConfigureTestServices = services =>
            {
                services.AddSingleton<ILoggerProvider>(logs);
                // Its first run, at startup, would race with the tests that call the job themselves.
                services.Remove(services.Single(x => x.ImplementationType == typeof(SubscriptionSignupCleanup)));
            }
        };
        var anonymous = factory.CreateClient();
        if (mode == SubscriptionMode.Live) factory.Services.GetRequiredService<IWebHostEnvironment>().EnvironmentName = "Production";
        return new(factory, gateway, sender, logs, anonymous);
    }

    private static Task<HttpClient> AdminAsync(TrialHost host) => host.Factory.CreateAuthenticatedClientAsync(AdminEmail, Password);

    private static ClinicSubscription StripeRow(string status) => new()
    {
        ClinicId = SeedClinic, StripeCustomerId = "cus_old", StripeSubscriptionId = "sub_old",
        Status = status, Plan = "essencial", Cycle = "monthly"
    };

    private static SubscriptionState State(string id, string status, bool trial)
    {
        var start = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        DateTimeOffset? end = trial ? start.AddDays(7) : null;
        return new(id, "cus_" + id, status, "essencial", "monthly", end ?? start.AddMonths(1), false, false, trial ? start : null, end);
    }

    private static Task SeedRowAsync(TrialHost host, ClinicSubscription row) => host.Factory.WithDbContextAsync(async db =>
    {
        db.ClinicSubscriptions.Add(row);
        await db.SaveChangesAsync();
    });

    private static Task<ClinicSubscription> RowAsync(TrialHost host) => host.Factory.WithDbContextAsync(db =>
        db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync(x => x.ClinicId == SeedClinic));

    private static Task SeedPendingAsync(TrialHost host, string email, string? session, bool closed = false, string? subscription = null, int paidDaysAgo = 8) =>
        host.Factory.WithDbContextAsync(async db =>
        {
            db.PendingSubscriptionSignups.Add(new PendingSubscriptionSignup
            {
                AdminEmail = email, Plan = "essencial", Cycle = "monthly", StripeCheckoutSessionId = session,
                StripeSubscriptionId = subscription, StripeCustomerId = subscription is null ? null : "cus_" + subscription,
                StripeStatus = subscription is null ? "canceled" : "trialing",
                PaidAt = DateTimeOffset.UtcNow.AddDays(-paidDaysAgo), ExpiresAt = DateTimeOffset.UtcNow.AddDays(-paidDaysAgo).AddHours(24),
                ClosedAt = closed ? DateTimeOffset.UtcNow : null
            });
            await db.SaveChangesAsync();
        });

    private static async Task ReconcileAsync(TrialHost host)
    {
        await using var scope = host.Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SubscriptionService>().ReconcileEndedTrialsAsync(default);
    }

    private static async Task RecoverAsync(TrialHost host)
    {
        await using var scope = host.Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SubscriptionService>().RecoverSignupsAsync(default);
    }

    // The buyer opened the checkout some time ago and no webhook has arrived since.
    private static async Task LoseSignupWebhookAsync(TrialHost host, TimeSpan age, bool closed = false)
    {
        (await host.Anonymous.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.OK);
        await host.Factory.WithDbContextAsync(async db =>
        {
            var signup = await db.PendingSubscriptionSignups.SingleAsync();
            signup.StripeCheckoutSessionId.Should().Be("cs_test_signup");
            signup.CreatedAt = DateTimeOffset.UtcNow - age;
            signup.ExpiresAt = signup.CreatedAt.AddHours(24);
            await db.SaveChangesAsync();
        });
        if (!closed) return;
        await using var scope = host.Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SubscriptionService>().CleanupExpiredAsync(default);
        await host.Factory.WithDbContextAsync(async db => (await db.PendingSubscriptionSignups.SingleAsync()).ClosedAt.Should().NotBeNull());
    }

    private static async Task StartSignupTrialAsync(TrialHost host, string status = "trialing")
    {
        (await host.Anonymous.PostAsJsonAsync("/subscriptions/signups", Signup)).StatusCode.Should().Be(HttpStatusCode.OK);
        host.Gateway.ConfirmSignupTrial(status);
        (await WebhookAsync(host, "checkout.session.completed", "cs_test_signup")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static Task<HttpResponseMessage> WebhookAsync(TrialHost host, string type, string objectId) =>
        ClinicCheckoutTests.WebhookAsync(host.Anonymous, type, objectId);

    // As if the invitation had gone out when the trial started and the end were now close.
    private static Task AgeInvitationAsync(TrialHost host, int daysLeft) => host.Factory.WithDbContextAsync(async db =>
    {
        var state = host.Gateway.Subscriptions["sub_signup"];
        var end = DateTimeOffset.UtcNow.AddDays(daysLeft);
        host.Gateway.Subscriptions["sub_signup"] = state with { TrialStart = end.AddDays(-7), TrialEnd = end };
        var pending = await db.PendingSubscriptionSignups.SingleAsync();
        pending.InvitationSentAt = end.AddDays(-7);
        pending.InvitationLastRequestedAt = end.AddDays(-7);
        await db.SaveChangesAsync();
    });

    private static Task WaitForSentAsync(TrialHost host) => UntilAsync(() => host.Factory.WithDbContextAsync(async db =>
    {
        var pending = await db.PendingSubscriptionSignups.SingleAsync();
        return pending.InvitationSentAt.HasValue && pending.InvitationNextAttemptAt == null && pending.InvitationLeaseUntil == null;
    }));

    private static Task AssertNothingQueuedAsync(TrialHost host) => host.Factory.WithDbContextAsync(async db =>
        (await db.PendingSubscriptionSignups.SingleAsync()).InvitationNextAttemptAt.Should().BeNull());

    private static async Task UntilAsync(Func<Task<bool>> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (!await predicate()) await Task.Delay(100, timeout.Token);
    }

    private static async Task AssertTrialChangedAsync(HttpResponseMessage response, int applied)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("status").GetInt32().Should().Be(409);
        body.GetProperty("code").GetString().Should().Be("trial_changed");
        body.GetProperty("trialDays").GetInt32().Should().Be(applied);
        body.GetProperty("detail").GetString().Should().Be("As condições desta contratação mudaram. Confira o valor cobrado hoje antes de continuar.");
    }

    private static async Task AssertInventoryTrialAsync(HttpClient platform, string stage)
    {
        var inventory = await platform.GetFromJsonAsync<JsonElement>($"/platform/subscriptions?stage={stage}");
        var item = inventory.GetProperty("items").EnumerateArray().Single();
        item.GetProperty("stripeTrial").GetBoolean().Should().BeTrue();
        item.TryGetProperty("trialManagement", out _).Should().BeFalse();
    }

    private sealed record Mail(string Token, InvitationTrial? Trial);

    private sealed class Sender : ISubscriptionInvitationSender
    {
        private readonly System.Threading.Channels.Channel<Mail> messages = System.Threading.Channels.Channel.CreateUnbounded<Mail>();
        private int count;
        public int Count => count;
        public Task SendAsync(string recipient, string plan, string cycle, string token, DateTimeOffset expiresAt, InvitationTrial? trial, CancellationToken ct)
        {
            Interlocked.Increment(ref count);
            return messages.Writer.WriteAsync(new Mail(token, trial), ct).AsTask();
        }
        public async Task<Mail> ReceiveAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            return await messages.Reader.ReadAsync(timeout.Token);
        }
    }

    private sealed class Logs : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<int> Errors { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error && eventId.Id is >= 4700 and < 4800) Errors.Enqueue(eventId.Id);
        }
    }

    private sealed class Gateway : ISubscriptionGateway
    {
        public SubscriptionMode Mode { get; init; } = SubscriptionMode.Test;
        private bool IsLive => Mode == SubscriptionMode.Live;
        public bool Enabled => true;
        public ConcurrentQueue<int> SignupTrials { get; } = new();
        public ConcurrentQueue<int> ClinicTrials { get; } = new();
        public ConcurrentQueue<string> Expired { get; } = new();
        public ConcurrentDictionary<string, SubscriptionCheckout> Sessions { get; } = new();
        public ConcurrentDictionary<string, SubscriptionState> Subscriptions { get; } = new();
        public Action<string>? OnRead { get; set; }
        public ConcurrentQueue<string> CheckoutReads { get; } = new();
        public Action<string>? OnCheckoutRead { get; set; }
        private (Guid Reference, string Email, string Plan, string Cycle, int TrialDays) signup;

        public Task<CheckoutSession> CreateCheckoutAsync(Guid reference, string adminEmail, string plan, string cycle, int trialDays, DateTimeOffset expiresAt, CancellationToken ct)
        {
            SignupTrials.Enqueue(trialDays);
            signup = (reference, adminEmail, plan, cycle, trialDays);
            return Task.FromResult(new CheckoutSession(IsLive ? "cs_live_signup" : "cs_test_signup", "https://checkout.stripe.test/signup"));
        }

        public void ConfirmSignupTrial(string status)
        {
            Sessions["cs_test_signup"] = new(signup.Reference, signup.Email, false, IsLive, "cus_sub_signup", "sub_signup", signup.Plan, signup.Cycle,
                State: "complete", TrialDays: signup.TrialDays, TrialStarted: true);
            Subscriptions["sub_signup"] = SubscriptionTrialTests.State("sub_signup", status, trial: true);
        }

        public Task<CheckoutSession> CreateClinicCheckoutAsync(Guid reference, string? customerId, string? adminEmail, string plan, string cycle, int trialDays, DateTimeOffset expiresAt, CancellationToken ct)
        {
            ClinicTrials.Enqueue(trialDays);
            var id = "cs_test_" + ClinicTrials.Count;
            var url = "https://checkout.stripe.test/" + id;
            Sessions[id] = new(reference, adminEmail ?? "", false, IsLive, "", "", plan, cycle, SubscriptionCheckout.ClinicFlow, "open", url, TrialDays: trialDays);
            return Task.FromResult(new CheckoutSession(id, url));
        }

        public void ConfirmClinicTrial(string session, string status)
        {
            var subscription = "sub_" + session[(session.LastIndexOf('_') + 1)..];
            Sessions[session] = Sessions[session] with { TrialStarted = true, State = "complete", CustomerId = "cus_" + subscription, SubscriptionId = subscription, Url = "" };
            Subscriptions[subscription] = SubscriptionTrialTests.State(subscription, status, trial: true);
        }

        public Task ExpireCheckoutAsync(string checkoutId, CancellationToken ct)
        {
            Expired.Enqueue(checkoutId);
            Sessions[checkoutId] = Sessions[checkoutId] with { State = "expired", Url = "" };
            return Task.CompletedTask;
        }

        public Task<SubscriptionWebhook?> ParseWebhookAsync(string body, string signature, CancellationToken ct)
        {
            var parts = body.Split('|');
            return Task.FromResult<SubscriptionWebhook?>(new(parts[0], parts[1], IsLive));
        }

        public Task<SubscriptionCheckout?> GetCheckoutAsync(string checkoutId, CancellationToken ct)
        {
            CheckoutReads.Enqueue(checkoutId);
            OnCheckoutRead?.Invoke(checkoutId);
            return Task.FromResult(Sessions.GetValueOrDefault(checkoutId));
        }

        public Task<SubscriptionState?> GetSubscriptionAsync(string subscriptionId, CancellationToken ct)
        {
            OnRead?.Invoke(subscriptionId);
            return Task.FromResult(Subscriptions.GetValueOrDefault(subscriptionId));
        }

        public Task<string> CreatePortalAsync(string customerId, CancellationToken ct) => Task.FromResult("https://billing.stripe.test/session");
    }
}
