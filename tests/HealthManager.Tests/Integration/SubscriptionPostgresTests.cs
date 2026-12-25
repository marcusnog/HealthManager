using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using HealthManager.Infrastructure.Persistence;
using FluentAssertions;
using HealthManager.Application;
using HealthManager.Domain;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace HealthManager.Tests.Integration;



public sealed class SubscriptionPostgresTests
{
    private const string Email = "postgres-signup@example.invalid";
    private const string Password = "ChangeMe123!";
    private const string Plan = "profissional";
    private const string Cycle = "annual";
    private const string ClinicName = "Clínica PostgreSQL %_";

    [PostgreSqlFact]
    public async Task PaidAnnualSignupCompletesOnceAndPersistsAfterHostRestart()
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("HEALTHMANAGER_TEST_POSTGRES"))
        {
            Database = "hm_subscription_test_" + Guid.NewGuid().ToString("N"), Pooling = false
        }.ConnectionString;
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options);
        try
        {
            await CheckSignupAsync(connection);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    private static async Task CheckSignupAsync(string connection)
    {

        var gateway = new FakeGateway();
        var sender = new FakeSender();
        Guid clinicId;
        await using (var factory = new ApiTestFactory(subscriptionGateway: gateway, invitationSender: sender, postgresConnectionString: connection))
        {
            using var client = factory.CreateClient();
            await factory.WithDbContextAsync(async db =>
            {
                db.Database.IsNpgsql().Should().BeTrue();
                (await db.PendingSubscriptionSignups.CountAsync()).Should().Be(0);
                (await db.ClinicSubscriptions.IgnoreQueryFilters().CountAsync()).Should().Be(0);
            });

            var signup = new SubscriptionSignupRequest(Email, Plan, Cycle, Guid.NewGuid());
            (await client.PostAsJsonAsync("/subscriptions/signups", signup)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await WebhookAsync(client)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await WebhookAsync(client)).StatusCode.Should().Be(HttpStatusCode.OK);

            var invitation = await sender.ReceiveAsync();
            invitation.Email.Should().Be(Email);
            invitation.Plan.Should().Be(Plan);
            invitation.Cycle.Should().Be(Cycle);
            invitation.ExpiresAt.Should().BeAfter(DateTimeOffset.UtcNow.AddHours(23));

            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
            {
                while (!await factory.WithDbContextAsync(async db =>
                {
                    var pending = await db.PendingSubscriptionSignups.SingleAsync();
                    return pending.InvitationSentAt.HasValue && pending.InvitationLeaseUntil == null;
                }))
                    await Task.Delay(100, timeout.Token);
            }

            await factory.WithDbContextAsync(async db =>
            {
                var pending = await db.PendingSubscriptionSignups.SingleAsync();
                pending.PaidAt.Should().NotBeNull();
                pending.ConsumedAt.Should().BeNull();
                pending.InvitationAttempts.Should().Be(1);
                (await db.ClinicSubscriptions.IgnoreQueryFilters().CountAsync()).Should().Be(0);
                (await db.Users.IgnoreQueryFilters().AnyAsync(user => user.Email == Email)).Should().BeFalse();
            });

            var completion = new SubscriptionCompleteRequest(invitation.Token, ClinicName, "Ana", Password);
            (await client.PostAsJsonAsync("/subscriptions/complete", completion)).StatusCode.Should().Be(HttpStatusCode.NoContent);
            (await client.PostAsJsonAsync("/subscriptions/complete", completion)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

            clinicId = await factory.WithDbContextAsync(async db =>
            {
                var pending = await db.PendingSubscriptionSignups.SingleAsync();
                pending.ConsumedAt.Should().NotBeNull();
                pending.ClosedAt.Should().NotBeNull();
                pending.InvitationVersion.Should().BeNull();
                var subscription = await db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync();
                var admin = await db.Users.IgnoreQueryFilters().SingleAsync(user => user.Email == Email);
                admin.Role.Should().Be(UserRole.Admin);
                admin.ClinicId.Should().Be(subscription.ClinicId);
                return subscription.ClinicId ?? throw new InvalidOperationException("A assinatura não foi vinculada a uma clínica.");
            });
        }

        // A new application host creates independent scopes and reinitializes the same database.
        await using var restarted = new ApiTestFactory(subscriptionGateway: gateway, invitationSender: sender, postgresConnectionString: connection);
        using var authenticated = await restarted.CreateAuthenticatedClientAsync(Email, Password);
        var current = await authenticated.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current");
        current.Should().NotBeNull();
        current!.Status.Should().Be("active");
        current.Plan.Should().Be(Plan);
        current.Cycle.Should().Be(Cycle);
        current.CurrentPeriodEnd.Should().Be(gateway.PeriodEnd);
        current.CancelAtPeriodEnd.Should().BeFalse();

        gateway.CancelAtPeriodEnd = true;
        using var sync = await authenticated.PostAsync("/subscriptions/sync", null);
        sync.StatusCode.Should().Be(HttpStatusCode.OK);
        (await sync.Content.ReadFromJsonAsync<CurrentSubscriptionResponse>())!.CancelAtPeriodEnd.Should().BeTrue();
        (await authenticated.GetFromJsonAsync<CurrentSubscriptionResponse>("/subscriptions/current"))!.CancelAtPeriodEnd.Should().BeTrue();
        await restarted.WithDbContextAsync(async db =>
        {
            var subscription = await db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync();
            subscription.ClinicId.Should().Be(clinicId);
            subscription.Cycle.Should().Be(Cycle);
            subscription.CancelAtPeriodEnd.Should().BeTrue();
            (await db.Users.IgnoreQueryFilters().CountAsync(user => user.Email == Email)).Should().Be(1);
            (await db.Clinics.IgnoreQueryFilters().CountAsync()).Should().Be(2);
        });

        // Exercise the inventory over actual PostgreSQL with one row from each stage.
        var pendingId = Guid.NewGuid();
        await restarted.WithDbContextAsync(async db =>
        {
            db.PendingSubscriptionSignups.Add(new PendingSubscriptionSignup
            {
                Id = pendingId,
                AdminEmail = "pending-signup@example.invalid",
                Plan = "essencial",
                Cycle = "monthly",
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                PaidAt = DateTimeOffset.UtcNow,
                StripeCheckoutSessionId = "cs_pending_test",
                StripeCustomerId = "cus_pending_test",
                StripeSubscriptionId = "sub_pending_test",
                StripeStatus = "past_due",
                InvitationSentAt = DateTimeOffset.UtcNow,
                InvitationExpiresAt = DateTimeOffset.UtcNow.AddHours(24)
            });
            await db.SaveChangesAsync();
        });
        var pendingDates = await restarted.WithDbContextAsync(async db =>
            await db.PendingSubscriptionSignups.Where(x => x.Id == pendingId)
                .Select(x => new { x.CreatedAt, x.InvitationSentAt, x.InvitationExpiresAt, x.PaidAt }).SingleAsync());

        using var platform = await restarted.CreateAuthenticatedClientAsync("platform@healthmanager.local", Password);
        var firstPage = await platform.GetFromJsonAsync<JsonElement>("/platform/subscriptions?page=1&pageSize=1");
        firstPage.GetProperty("totalCount").GetInt32().Should().Be(2);
        firstPage.GetProperty("page").GetInt32().Should().Be(1);
        firstPage.GetProperty("pageSize").GetInt32().Should().Be(1);
        AssertSummary(firstPage, active: 1, pending: 1, paymentIssues: 1);
        var pendingItem = firstPage.GetProperty("items").EnumerateArray().ToArray().Should().ContainSingle().Subject;
        pendingItem.GetProperty("id").GetGuid().Should().Be(pendingId);
        pendingItem.GetProperty("stage").GetString().Should().Be("pending");
        pendingItem.GetProperty("status").GetString().Should().Be("past_due");
        pendingItem.GetProperty("maskedEmail").GetString().Should().NotBeNullOrEmpty().And.NotBe("pending-signup@example.invalid");
        pendingItem.GetProperty("recordedAt").GetDateTimeOffset().Should().Be(pendingDates.PaidAt!.Value);
        pendingItem.GetProperty("signupCreatedAt").GetDateTimeOffset().Should().Be(pendingDates.CreatedAt);
        pendingItem.GetProperty("invitationSentAt").GetDateTimeOffset().Should().Be(pendingDates.InvitationSentAt!.Value);
        pendingItem.GetProperty("invitationExpiresAt").GetDateTimeOffset().Should().Be(pendingDates.InvitationExpiresAt!.Value);

        var secondPage = await platform.GetFromJsonAsync<JsonElement>("/platform/subscriptions?page=2&pageSize=1");
        secondPage.GetProperty("totalCount").GetInt32().Should().Be(2);
        secondPage.GetProperty("page").GetInt32().Should().Be(2);
        AssertSummary(secondPage, active: 1, pending: 1, paymentIssues: 1);
        var registered = secondPage.GetProperty("items").EnumerateArray().ToArray().Should().ContainSingle().Subject;
        registered.GetProperty("stage").GetString().Should().Be("registered");
        registered.GetProperty("clinicName").GetString().Should().Be(ClinicName);
        registered.GetProperty("plan").GetString().Should().Be(Plan);
        registered.GetProperty("cycle").GetString().Should().Be(Cycle);
        registered.GetProperty("currentPeriodEnd").GetDateTimeOffset().Should().Be(gateway.PeriodEnd);
        registered.GetProperty("cancelAtPeriodEnd").GetBoolean().Should().BeTrue();
        registered.GetProperty("signupCreatedAt").ValueKind.Should().Be(JsonValueKind.Null);
        registered.GetProperty("invitationSentAt").ValueKind.Should().Be(JsonValueKind.Null);
        registered.GetProperty("invitationExpiresAt").ValueKind.Should().Be(JsonValueKind.Null);

        foreach (var stage in new[] { "pending", "registered" })
        {
            var filtered = await platform.GetFromJsonAsync<JsonElement>($"/platform/subscriptions?stage={stage}");
            filtered.GetProperty("totalCount").GetInt32().Should().Be(1);
            filtered.GetProperty("items").EnumerateArray().ToArray().Should().ContainSingle().Subject
                .GetProperty("stage").GetString().Should().Be(stage);
            AssertSummary(filtered, active: stage == "registered" ? 1 : 0,
                pending: stage == "pending" ? 1 : 0, paymentIssues: stage == "pending" ? 1 : 0);
        }

        // An additional paid signup in the unpaid subscription state contributes to payment issues.
        await restarted.WithDbContextAsync(async db =>
        {
            db.PendingSubscriptionSignups.Add(new PendingSubscriptionSignup
            {
                AdminEmail = "unpaid-signup@example.invalid",
                Plan = "clinica",
                Cycle = "annual",
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                PaidAt = DateTimeOffset.UtcNow,
                StripeCheckoutSessionId = "cs_unpaid_test",
                StripeCustomerId = "cus_unpaid_test",
                StripeSubscriptionId = "sub_unpaid_test",
                StripeStatus = "unpaid"
            });
            await db.SaveChangesAsync();
        });

        var emptyPage = await platform.GetFromJsonAsync<JsonElement>("/platform/subscriptions?page=4&pageSize=1");
        emptyPage.GetProperty("totalCount").GetInt32().Should().Be(3);
        emptyPage.GetProperty("items").GetArrayLength().Should().Be(0);
        AssertSummary(emptyPage, active: 1, pending: 2, paymentIssues: 2);

        var combined = await platform.GetFromJsonAsync<JsonElement>(
            "/platform/subscriptions?stage=pending&plan=essencial&status=past_due&cycle=monthly");
        combined.GetProperty("totalCount").GetInt32().Should().Be(1);
        combined.GetProperty("items").EnumerateArray().ToArray().Should().ContainSingle().Subject
            .GetProperty("id").GetGuid().Should().Be(pendingId);
        AssertSummary(combined, active: 0, pending: 1, paymentIssues: 1);

        var filteredEmptyPage = await platform.GetFromJsonAsync<JsonElement>(
            "/platform/subscriptions?status=unpaid&cycle=annual&page=2&pageSize=1");
        filteredEmptyPage.GetProperty("totalCount").GetInt32().Should().Be(1);
        filteredEmptyPage.GetProperty("items").GetArrayLength().Should().Be(0);
        AssertSummary(filteredEmptyPage, active: 0, pending: 1, paymentIssues: 1);

        var clinicNameSearch = await platform.GetFromJsonAsync<JsonElement>(
            "/platform/subscriptions?search=postgresql&stage=registered&plan=profissional&status=active&cycle=annual");
        clinicNameSearch.GetProperty("totalCount").GetInt32().Should().Be(1);
        clinicNameSearch.GetProperty("items").EnumerateArray().ToArray().Should().ContainSingle().Subject
            .GetProperty("clinicName").GetString().Should().Be(ClinicName);
        AssertSummary(clinicNameSearch, active: 1, pending: 0, paymentIssues: 0);

        var searchOnly = await platform.GetFromJsonAsync<JsonElement>("/platform/subscriptions?search=POSTGRES");
        searchOnly.GetProperty("totalCount").GetInt32().Should().Be(1);
        AssertSummary(searchOnly, active: 1, pending: 0, paymentIssues: 0);

        var literalSearch = await platform.GetFromJsonAsync<JsonElement>("/platform/subscriptions?search=%25_");
        literalSearch.GetProperty("totalCount").GetInt32().Should().Be(1);
        AssertSummary(literalSearch, active: 1, pending: 0, paymentIssues: 0);

        foreach (var (filter, total, active, pending, paymentIssues) in new[]
        {
            ("plan=profissional", 1, 1, 0, 0),
            ("cycle=annual", 2, 1, 1, 1),
            ("status=unpaid", 1, 0, 1, 1),
            ("stage=pending&plan=profissional", 0, 0, 0, 0)
        })
        {
            var result = await platform.GetFromJsonAsync<JsonElement>($"/platform/subscriptions?{filter}");
            result.GetProperty("totalCount").GetInt32().Should().Be(total);
            AssertSummary(result, active, pending, paymentIssues);
        }

        foreach (var search in new[] { "pending-signup", "postgres-signup", "%postgres", "postgre_ql" })
        {
            var result = await platform.GetFromJsonAsync<JsonElement>(
                $"/platform/subscriptions?search={Uri.EscapeDataString(search)}");
            result.GetProperty("totalCount").GetInt32().Should().Be(0);
            result.GetProperty("items").GetArrayLength().Should().Be(0);
            AssertSummary(result, active: 0, pending: 0, paymentIssues: 0);
        }
    }

    private static void AssertSummary(JsonElement response, int active, int pending, int paymentIssues)
    {
        var summary = response.GetProperty("summary");
        summary.GetProperty("activeCount").GetInt32().Should().Be(active);
        summary.GetProperty("pendingRegistrationCount").GetInt32().Should().Be(pending);
        summary.GetProperty("paymentIssueCount").GetInt32().Should().Be(paymentIssues);
    }

    private static async Task<HttpResponseMessage> WebhookAsync(HttpClient client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/stripe/subscriptions")
        {
            Content = new StringContent("checkout.session.completed", Encoding.UTF8, "application/json")
        };
        request.Headers.Add("Stripe-Signature", "valid");
        return await client.SendAsync(request);
    }

    private sealed record Invitation(string Email, string Plan, string Cycle, string Token, DateTimeOffset ExpiresAt);

    private sealed class FakeSender : ISubscriptionInvitationSender
    {
        private readonly TaskCompletionSource<Invitation> message = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task SendAsync(string recipient, string plan, string cycle, string token, DateTimeOffset expiresAt, InvitationTrial? trial, CancellationToken ct)
        {
            message.TrySetResult(new Invitation(recipient, plan, cycle, token, expiresAt));
            return Task.CompletedTask;
        }

        public Task<Invitation> ReceiveAsync() => message.Task.WaitAsync(TimeSpan.FromSeconds(60));
    }

    private sealed class FakeGateway : ISubscriptionGateway
    {
        private Guid reference;
        public bool Enabled => true;
        public bool CancelAtPeriodEnd { get; set; }
        public DateTimeOffset PeriodEnd { get; } = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddYears(1).ToUnixTimeSeconds());

        public Task<CheckoutSession> CreateCheckoutAsync(Guid signupReference, string adminEmail, string plan, string cycle, int trialDays, DateTimeOffset expiresAt, CancellationToken ct)
        {
            reference = signupReference;
            return Task.FromResult(new CheckoutSession("cs_test", "https://checkout.stripe.test/session"));
        }

        public Task<SubscriptionWebhook?> ParseWebhookAsync(string body, string signature, CancellationToken ct) =>
            Task.FromResult<SubscriptionWebhook?>(new(body, "cs_test", false));

        public Task<SubscriptionCheckout?> GetCheckoutAsync(string checkoutId, CancellationToken ct) =>
            Task.FromResult<SubscriptionCheckout?>(new(reference, Email, true, false, "cus_test", "sub_test", Plan, Cycle));

        public Task<SubscriptionState?> GetSubscriptionAsync(string subscriptionId, CancellationToken ct) =>
            Task.FromResult<SubscriptionState?>(new("sub_test", "cus_test", "active", Plan, Cycle, PeriodEnd, CancelAtPeriodEnd, false));

        public Task<string> CreatePortalAsync(string customerId, CancellationToken ct) =>
            Task.FromResult("https://billing.stripe.test/session");

        public Task<CheckoutSession> CreateClinicCheckoutAsync(Guid reference, string? customerId, string? adminEmail, string plan, string cycle, int trialDays, DateTimeOffset expiresAt, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task ExpireCheckoutAsync(string checkoutId, CancellationToken ct) => throw new NotSupportedException();
    }
}
