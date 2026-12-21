using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using HealthManager.Application;
using HealthManager.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace HealthManager.Tests.Integration;

public sealed class PlatformSubscriptionsEndpointsTests
{
    private const string Route = "/platform/subscriptions";
    private const string Password = "ChangeMe123!";
    private static readonly Guid SeedClinic = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OtherClinic = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid PendingSent = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid RegisteredActive = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly Guid PendingUnsent = Guid.Parse("00000000-0000-0000-0000-000000000003");
    private static readonly Guid PendingExpired = Guid.Parse("00000000-0000-0000-0000-000000000004");
    private static readonly Guid RegisteredCanceled = Guid.Parse("00000000-0000-0000-0000-000000000005");

    [Fact]
    public async Task PlatformInventoryMergesOnlyEligibleRowsAndExposesOnlyMaskedLocalData()
    {
        await using var factory = new ApiTestFactory();
        var (tie, periodEnd) = await SeedAsync(factory);
        using var platform = await factory.CreateAuthenticatedClientAsync("platform@healthmanager.local", Password);
        platform.DefaultRequestHeaders.Add("X-Clinic-Id", OtherClinic.ToString());
        var response = await platform.GetAsync(Route);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var result = (await response.Content.ReadFromJsonAsync<PlatformSubscriptionsResponse>())!;
        result.TotalCount.Should().Be(5);
        result.Page.Should().Be(1);
        result.PageSize.Should().Be(20);
        result.Items.Select(x => x.Id).Should().Equal(PendingSent, RegisteredActive, PendingUnsent, PendingExpired, RegisteredCanceled);

        result.Items[0].Should().Be(new PlatformSubscriptionItem(PendingSent, "pending", tie, "essencial", "monthly", "active", null, "s***@e***", null, false, "sent"));
        result.Items[1].Should().Be(new PlatformSubscriptionItem(RegisteredActive, "registered", tie, "profissional", "annual", "active", "Clínica Teste Plataforma", null, periodEnd, true, null));
        result.Items[2].Status.Should().Be("unknown");
        result.Items[2].InvitationStatus.Should().Be("pending");
        result.Items[3].Status.Should().Be("past_due");
        result.Items[3].InvitationStatus.Should().Be("expired");
        result.Items[4].Stage.Should().Be("registered");
        result.Items[4].ClinicName.Should().Be("Clinica Nebula");
        result.Items[4].Status.Should().Be("canceled");
        result.Items[4].MaskedEmail.Should().BeNull();
        result.Items[4].InvitationStatus.Should().BeNull();

        var json = await response.Content.ReadAsStringAsync();
        json.Should().NotContain("@example.invalid").And.NotContain("fixture-provider").And.NotContain("fixture-digest");
        using var document = JsonDocument.Parse(json);
        foreach (var item in document.RootElement.GetProperty("items").EnumerateArray())
        {
            item.EnumerateObject().Select(x => x.Name).Should().BeEquivalentTo(new[]
            {
                "id", "stage", "recordedAt", "plan", "cycle", "status", "clinicName", "maskedEmail",
                "currentPeriodEnd", "cancelAtPeriodEnd", "invitationStatus"
            });
        }
    }

    [Fact]
    public async Task PlatformInventoryFiltersAndPaginatesTheCombinedSequenceWithStableOrdering()
    {
        await using var factory = new ApiTestFactory();
        await SeedAsync(factory);
        using var platform = await factory.CreateAuthenticatedClientAsync("platform@healthmanager.local", Password);

        var first = (await platform.GetFromJsonAsync<PlatformSubscriptionsResponse>(Route + "?page=1&pageSize=2"))!;
        var second = (await platform.GetFromJsonAsync<PlatformSubscriptionsResponse>(Route + "?page=2&pageSize=2"))!;
        var third = (await platform.GetFromJsonAsync<PlatformSubscriptionsResponse>(Route + "?page=3&pageSize=2"))!;
        first.TotalCount.Should().Be(5);
        second.TotalCount.Should().Be(5);
        second.Page.Should().Be(2);
        second.PageSize.Should().Be(2);
        first.Items.Select(x => x.Id).Should().Equal(PendingSent, RegisteredActive);
        second.Items.Select(x => x.Id).Should().Equal(PendingUnsent, PendingExpired);
        third.Items.Select(x => x.Id).Should().Equal(RegisteredCanceled);

        var pending = (await platform.GetFromJsonAsync<PlatformSubscriptionsResponse>(Route + "?stage=pending&page=2&pageSize=1"))!;
        pending.TotalCount.Should().Be(3);
        pending.Items.Select(x => x.Id).Should().Equal(PendingUnsent);
        var registered = (await platform.GetFromJsonAsync<PlatformSubscriptionsResponse>(Route + "?stage=registered"))!;
        registered.TotalCount.Should().Be(2);
        registered.Items.Select(x => x.Id).Should().Equal(RegisteredActive, RegisteredCanceled);
        var distant = (await platform.GetFromJsonAsync<PlatformSubscriptionsResponse>(Route + "?page=2147483647&pageSize=100"))!;
        distant.TotalCount.Should().Be(5);
        distant.Items.Should().BeEmpty();

        foreach (var query in new[] { "?stage=unknown", "?stage=Pending", "?stage=", "?stage=pending&stage=registered", "?page=0", "?page=-1", "?page=abc", "?pageSize=0", "?pageSize=101" })
            (await platform.GetAsync(Route + query)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PlatformInventoryRequiresPlatformRoleAtEndpointAndServiceWithoutChangingClinicAccess()
    {
        await using var factory = new ApiTestFactory();
        await SeedAsync(factory);
        using var anonymous = factory.CreateClient();
        using var admin = await factory.CreateAuthenticatedClientAsync("admin@clinicaaurora.com", Password);
        using var doctor = await factory.CreateAuthenticatedClientAsync("henrique.lima@clinicaaurora.com", Password);
        admin.DefaultRequestHeaders.Add("X-Clinic-Id", OtherClinic.ToString());
        (await anonymous.GetAsync(Route)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await admin.GetAsync(Route)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await doctor.GetAsync(Route)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await factory.WithDbContextAsync(async db =>
        {
            var own = await db.ClinicSubscriptions.IgnoreQueryFilters().SingleAsync(x => x.ClinicId == SeedClinic);
            own.Status = "canceled";
            await db.SaveChangesAsync();
        });
        (await admin.GetAsync("/patients")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await anonymous.GetAsync("/subscriptions/availability")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await anonymous.GetAsync("/subscriptions/current")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        foreach (var endpoint in new[] { "/subscriptions/signups", "/subscriptions/complete", "/subscriptions/resend", "/subscriptions/sync", "/subscriptions/portal", "/webhooks/stripe/subscriptions" })
            (await anonymous.PostAsync(endpoint, null)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        await factory.WithDbContextAsync(async db =>
        {
            var service = new PlatformSubscriptionsService(db, new FakeTenantProvider(SeedClinic, UserRole.Admin));
            await Assert.ThrowsAsync<ForbiddenAccessException>(() => service.ListAsync(null, 1, 20, default));
        });
    }

    private static async Task<(DateTimeOffset Tie, DateTimeOffset PeriodEnd)> SeedAsync(ApiTestFactory factory)
    {
        await factory.SeedSecondClinicPatientAsync();
        var now = DateTimeOffset.UtcNow;
        var tie = now.AddMinutes(-5);
        var periodEnd = now.AddMonths(12);
        await factory.WithDbContextAsync(async db =>
        {
            var aurora = await db.Clinics.IgnoreQueryFilters().SingleAsync(x => x.Id == SeedClinic);
            aurora.Name = "Clínica Teste Plataforma";
            aurora.Email = "admin-sensitive@example.invalid";
            var sent = NewSignup(PendingSent, "sent-sensitive@example.invalid", tie, "active");
            sent.InvitationSentAt = now.AddMinutes(-4);
            sent.InvitationExpiresAt = now.AddHours(23);
            var unsent = NewSignup(PendingUnsent, "unsent-sensitive@example.invalid", tie.AddMinutes(-1), null);
            var expired = NewSignup(PendingExpired, "expired-sensitive@example.invalid", tie.AddMinutes(-2), "past_due");
            expired.InvitationSentAt = now.AddHours(-25);
            expired.InvitationExpiresAt = now.AddHours(-1);
            var unpaid = NewSignup(Guid.NewGuid(), "unpaid-sensitive@example.invalid", null, null);
            var closed = NewSignup(Guid.NewGuid(), "closed-sensitive@example.invalid", tie, "canceled");
            closed.ClosedAt = now;
            var consumed = NewSignup(Guid.NewGuid(), "consumed-sensitive@example.invalid", tie, "active");
            consumed.ConsumedAt = now;
            var deleted = NewSignup(Guid.NewGuid(), "deleted-sensitive@example.invalid", tie, "active");
            deleted.DeletedAt = now;
            db.PendingSubscriptionSignups.AddRange(sent, unsent, expired, unpaid, closed, consumed, deleted);

            var active = NewSubscription(RegisteredActive, SeedClinic, "active");
            active.CurrentPeriodEnd = periodEnd;
            active.CancelAtPeriodEnd = true;
            var canceled = NewSubscription(RegisteredCanceled, OtherClinic, "canceled");
            var deletedLinkClinic = new Clinic { Name = "Deleted link", Slug = "deleted-link" };
            var deletedClinic = new Clinic { Name = "Deleted clinic", Slug = "deleted-clinic", DeletedAt = now };
            var legacy = new Clinic { Name = "Legacy", Slug = "legacy-no-link" };
            db.Clinics.AddRange(deletedLinkClinic, deletedClinic, legacy);
            var deletedLink = NewSubscription(Guid.NewGuid(), deletedLinkClinic.Id, "active");
            deletedLink.DeletedAt = now;
            var linkToDeletedClinic = NewSubscription(Guid.NewGuid(), deletedClinic.Id, "active");
            db.ClinicSubscriptions.AddRange(active, canceled, deletedLink, linkToDeletedClinic);
            await db.SaveChangesAsync();
            active.CreatedAt = tie;
            canceled.CreatedAt = tie.AddMinutes(-3);
            await db.SaveChangesAsync();
        });
        return (tie, periodEnd);
    }

    private static PendingSubscriptionSignup NewSignup(Guid id, string email, DateTimeOffset? paidAt, string? status) => new()
    {
        Id = id,
        AdminEmail = email,
        Plan = "essencial",
        Cycle = "monthly",
        PaidAt = paidAt,
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(24),
        StripeStatus = status,
        StripeCheckoutSessionId = $"cs_test_fixture-provider-{id:N}",
        StripeSubscriptionId = $"sub_fixture-provider-{id:N}",
        StripeCustomerId = $"cus_fixture-provider-{id:N}",
        ResumeAttemptDigest = "fixture-digest",
        InvitationVersion = Guid.NewGuid()
    };

    private static ClinicSubscription NewSubscription(Guid id, Guid clinicId, string status) => new()
    {
        Id = id,
        ClinicId = clinicId,
        Plan = "profissional",
        Cycle = "annual",
        Status = status,
        StripeSubscriptionId = $"sub_fixture-provider-{id:N}",
        StripeCustomerId = $"cus_fixture-provider-{id:N}"
    };
}
