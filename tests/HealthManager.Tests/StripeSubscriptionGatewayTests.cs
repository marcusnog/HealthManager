using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using HealthManager.Tests.Integration;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using HealthManager.Application;
using HealthManager.Infrastructure.Integrations;
using Xunit;

namespace HealthManager.Tests;

public sealed class StripeSubscriptionGatewayTests
{
    private static readonly Guid Reference = Guid.Parse("12f8944b-cff6-458b-946b-e5b86890dfde");
    private const string WebhookSecret = "whsec_fakefixture";
    private const string Price = """
        {"id":"price_fixture","object":"price","active":true,"livemode":false,
         "lookup_key":"hm_saas_test_v1_essencial_monthly","currency":"brl","unit_amount":9900,
         "type":"recurring","billing_scheme":"per_unit","product":"prod_hm_saas_test_essencial",
         "recurring":{"interval":"month","interval_count":1,"usage_type":"licensed"},
         "metadata":{"hm_catalog":"healthmanager-saas-test-v1","hm_plan":"essencial",
          "hm_cycle":"monthly","hm_lookup":"hm_saas_test_v1_essencial_monthly"}}
        """;

    private static StripeSubscriptionGateway CreateGateway(HttpMessageHandler handler, string key = "sk_test_fixture", bool sandbox = true, string origin = "http://localhost:3019") =>
        new(new HttpClient(handler), new StripeSubscriptionOptions
        {
            SecretKey = key, WebhookSecret = WebhookSecret, FrontendOrigin = origin, SandboxEnvironment = sandbox
        });

    [Fact]
    public async Task CreatesCheckoutUsingServerCatalogAndFixedReturns()
    {
        var handler = new FakeHandler(request => request.Method == HttpMethod.Get
            ? $$$"""{"object":"list","has_more":false,"data":[{{{Price}}}]}"""
            : """{"id":"cs_test_fixture","livemode":false,"url":"https://checkout.stripe.com/c/pay/cs_test_fixture"}""");
        var gateway = CreateGateway(handler);
        var expiry = DateTimeOffset.UtcNow.AddHours(2);
        var session = await gateway.CreateCheckoutAsync(Reference, "admin@example.test", "essencial", "monthly", 0, expiry, default);
        Assert.Equal(new CheckoutSession("cs_test_fixture", "https://checkout.stripe.com/c/pay/cs_test_fixture"), session);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("hm_saas_test_v1_essencial_monthly", handler.Requests[0].Url);
        var checkout = handler.Requests[1];
        Assert.Equal("https://api.stripe.com/v1/checkout/sessions", checkout.Url);
        Assert.Equal("hm-saas-signup-" + Reference.ToString("D"), checkout.Idempotency);
        Assert.Equal(StripeSubscriptionGateway.ApiVersion, checkout.Version);
        var body = WebUtility.UrlDecode(checkout.Body);
        Assert.Contains($"client_reference_id={Reference:D}", body);
        Assert.Contains($"expires_at={expiry.ToUnixTimeSeconds()}", body);
        Assert.Contains($"metadata[hm_reference]={Reference:D}", body);
        Assert.Contains("customer_email=admin@example.test", body);
        Assert.Contains("mode=subscription", body);
        Assert.Contains("line_items[0][price]=price_fixture", body);
        Assert.Contains("line_items[0][quantity]=1", body);
        Assert.Contains("payment_method_types[0]=card", body);
        Assert.Contains("success_url=http://localhost:3019/institucional?assinatura=sucesso", body);
        Assert.Contains("cancel_url=http://localhost:3019/institucional?assinatura=cancelada#planos", body);
    }

    [Theory]
    [InlineData("sk_live_fixture", true, "http://localhost:3019")]
    [InlineData("sk_test_fixture", false, "http://localhost:3019")]
    [InlineData("sk_test_fixture", true, "https://example.test/injected")]
    [InlineData("sk_test_fixture", true, "http://example.test")]
    public async Task RejectsUnsafeConfiguration(string key, bool sandbox, string origin)
    {
        var handler = new FakeHandler(_ => throw new Exception("Unexpected HTTP request"));
        var gateway = CreateGateway(handler, key, sandbox, origin);
        Assert.False(gateway.Enabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => gateway.CreateCheckoutAsync(Reference, "admin@example.test", "essencial", "monthly", 0, DateTimeOffset.UtcNow.AddHours(2), default));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task RejectsCatalogAmountMismatchBeforeCheckoutCreation()
    {
        var handler = new FakeHandler(_ => $$$"""{"has_more":false,"data":[{{{Price.Replace("9900", "9901")}}}]}""");
        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateGateway(handler).CreateCheckoutAsync(Reference, "admin@example.test", "essencial", "monthly", 0, DateTimeOffset.UtcNow.AddHours(2), default));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("cus_fixture", null)]
    [InlineData(null, "admin@example.test")]
    public async Task ClinicCheckoutSendsExactlyOneCustomerFieldAndItsOwnFlowAndReturns(string? customer, string? email)
    {
        var handler = new FakeHandler(request => request.Method == HttpMethod.Get
            ? $$$"""{"object":"list","has_more":false,"data":[{{{Price}}}]}"""
            : """{"id":"cs_test_fixture","livemode":false,"url":"https://checkout.stripe.com/c/pay/opaque"}""");
        var session = await CreateGateway(handler).CreateClinicCheckoutAsync(Reference, customer, email, "essencial", "monthly", 0, DateTimeOffset.UtcNow.AddHours(2), default);
        Assert.Equal("cs_test_fixture", session.Id);
        Assert.Equal("https://checkout.stripe.com/c/pay/opaque", session.Url);
        var checkout = handler.Requests[1];
        Assert.Equal("hm-saas-clinic-checkout-" + Reference.ToString("D"), checkout.Idempotency);
        var body = WebUtility.UrlDecode(checkout.Body);
        Assert.Equal(customer is not null, body.Contains("customer=cus_fixture"));
        Assert.Equal(email is not null, body.Contains("customer_email=admin@example.test"));
        Assert.Contains("metadata[hm_flow]=healthmanager-saas-clinic-v1", body);
        Assert.Contains("success_url=http://localhost:3019/?checkout=retorno#assinatura", body);
        Assert.Contains("cancel_url=http://localhost:3019/#assinatura", body);
    }

    [Theory]
    [InlineData("expired", true)]
    [InlineData("complete", false)]
    public async Task ExpiresCheckoutOnlyWhenStripeConfirmsIt(string status, bool accepted)
    {
        var handler = new FakeHandler(_ => $$$"""{"id":"cs_test_fixture","livemode":false,"status":"{{{status}}}"}""");
        Task Expire() => CreateGateway(handler).ExpireCheckoutAsync("cs_test_fixture", default);
        if (accepted) await Expire();
        else await Assert.ThrowsAsync<InvalidOperationException>(Expire);
        Assert.Equal("https://api.stripe.com/v1/checkout/sessions/cs_test_fixture/expire", Assert.Single(handler.Requests).Url);
    }

    [Fact]
    public async Task ReadsFlowStateAndUrlOfAnOpenClinicCheckout()
    {
        var checkout = Checkout();
        checkout["metadata"]!["hm_flow"] = "healthmanager-saas-clinic-v1";
        checkout["status"] = "open";
        checkout["payment_status"] = "unpaid";
        checkout["url"] = "https://checkout.stripe.com/c/pay/opaque";
        var read = await CreateGateway(new FakeHandler(_ => checkout.ToJsonString())).GetCheckoutAsync("cs_test_fixture", default);
        Assert.Equal(HealthManager.Application.SubscriptionCheckout.ClinicFlow, read!.Flow);
        Assert.Equal("open", read.State);
        Assert.Equal("https://checkout.stripe.com/c/pay/opaque", read.Url);
        Assert.False(read.Paid);
    }

    private static JsonObject Checkout() => JsonNode.Parse($$$"""
        {"id":"cs_test_fixture","object":"checkout.session","livemode":false,"mode":"subscription","currency":"brl",
         "client_reference_id":"{{{Reference:D}}}","payment_link":null,"metadata":{"hm_flow":"healthmanager-saas-test-v1","hm_reference":"{{{Reference:D}}}"},
         "customer_details":{"email":"admin@example.test"},"customer":"cus_fixture","subscription":"sub_fixture",
         "payment_method_types":["card"],"status":"complete","payment_status":"paid","amount_total":9900,
         "line_items":{"object":"list","has_more":false,"data":[{"quantity":1,"amount_total":9900,"price":{{{Price}}}}]}}
        """)!.AsObject();

    [Fact]
    public async Task ValidatesAuthoritativeCheckout()
    {
        var gateway = CreateGateway(new FakeHandler(_ => Checkout().ToJsonString()));
        var checkout = await gateway.GetCheckoutAsync("cs_test_fixture", default);
        Assert.NotNull(checkout);
        Assert.True(checkout.Paid);
        Assert.Equal(Reference, checkout.Reference);
        Assert.Equal("admin@example.test", checkout.Email);
        Assert.Equal("cus_fixture", checkout.CustomerId);
        Assert.Equal("sub_fixture", checkout.SubscriptionId);
        Assert.Equal("essencial", checkout.Plan);
        Assert.Equal("monthly", checkout.Cycle);
    }

    [Theory]
    [InlineData("payment_link", "plink_fixture")]
    [InlineData("mode", "payment")]
    [InlineData("currency", "usd")]
    [InlineData("client_reference_id", "invalid")]
    public async Task RejectsCheckoutOutsideSignupFlow(string property, string value)
    {
        var checkout = Checkout();
        checkout[property] = value;
        var gateway = CreateGateway(new FakeHandler(_ => checkout.ToJsonString()));
        Assert.Null(await gateway.GetCheckoutAsync("cs_test_fixture", default));
    }

    [Fact]
    public async Task RefusesUnpaidCheckoutAndForeignMetadata()
    {
        var checkout = Checkout();
        checkout["payment_status"] = "unpaid";
        var gateway = CreateGateway(new FakeHandler(_ => checkout.ToJsonString()));
        Assert.False((await gateway.GetCheckoutAsync("cs_test_fixture", default))!.Paid);
        checkout["metadata"]!["hm_flow"] = "other_flow";
        Assert.Null(await gateway.GetCheckoutAsync("cs_test_fixture", default));
    }

    [Fact]
    public async Task ReadsSubscriptionItemPeriodAndCancellationState()
    {
        var subscription = $$$"""
            {"id":"sub_fixture","object":"subscription","customer":"cus_fixture","status":"active","livemode":false,
             "cancel_at_period_end":true,"items":{"object":"list","has_more":false,"data":[
              {"id":"si_fixture","quantity":1,"current_period_start":1770000000,"current_period_end":1772500000,"price":{{{Price}}}}]}}
            """;
        var gateway = CreateGateway(new FakeHandler(_ => subscription));
        var state = await gateway.GetSubscriptionAsync("sub_fixture", default);
        Assert.NotNull(state);
        Assert.Equal("active", state.Status);
        Assert.Equal("cus_fixture", state.CustomerId);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1772500000), state.CurrentPeriodEnd);
        Assert.True(state.CancelAtPeriodEnd);
    }

    [Fact]
    public async Task VerifiesRawWebhookWithMultipleSignaturesAndRejectsStaleOrTamperedBody()
    {
        const string body = """{"id":"evt_fixture","object":"event","livemode":false,"type":"invoice.paid","data":{"object":{"id":"in_fixture","parent":{"type":"subscription_details","subscription_details":{"subscription":"sub_fixture"}}}}}""";
        var gateway = CreateGateway(new FakeHandler(_ => throw new Exception("Unexpected HTTP request")));
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signature = Sign(body, now);
        var webhook = await gateway.ParseWebhookAsync(body, signature, default);
        Assert.NotNull(webhook);
        Assert.Equal("sub_fixture", webhook.ObjectId);
        Assert.Equal("invoice.paid", webhook.Type);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => gateway.ParseWebhookAsync(body + " ", signature, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => gateway.ParseWebhookAsync(body, Sign(body, now - 301), default));
        var live = body.Replace("false", "true");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => gateway.ParseWebhookAsync(live, Sign(live, now), default));
    }

    [Fact]
    public async Task CreatesPortalWithFixedReturnAndAuthenticatedCustomer()
    {
        var handler = new FakeHandler(_ => """{"id":"bps_fixture","object":"billing_portal.session","customer":"cus_fixture","livemode":false,"url":"https://billing.stripe.com/p/session/test_fixture"}""");
        var gateway = CreateGateway(handler);
        var url = await gateway.CreatePortalAsync("cus_fixture", default);
        Assert.Equal("https://billing.stripe.com/p/session/test_fixture", url);
        var body = WebUtility.UrlDecode(Assert.Single(handler.Requests).Body);
        Assert.Contains("customer=cus_fixture", body);
        Assert.Contains("return_url=http://localhost:3019/#assinatura", body);
    }

    [Fact]
    public async Task SignedCheckoutDeliversOneLocalMessageAndTheLinkCreatesAnAdminWhoCanLogIn()
    {
        var directory = Directory.CreateTempSubdirectory("hm-invite-");
        try
        {
            var checkout = Checkout();
            var handler = new FakeHandler(request => request.RequestUri!.AbsolutePath switch
            {
                "/v1/prices" => $$$"""{"object":"list","has_more":false,"data":[{{{Price}}}]}""",
                "/v1/checkout/sessions" => """{"id":"cs_test_fixture","livemode":false,"url":"https://checkout.stripe.com/c/pay/cs_test_fixture"}""",
                "/v1/checkout/sessions/cs_test_fixture" => checkout.ToJsonString(),
                "/v1/subscriptions/sub_fixture" => $$$"""
                    {"id":"sub_fixture","object":"subscription","customer":"cus_fixture","status":"active","livemode":false,
                     "cancel_at_period_end":false,"items":{"object":"list","has_more":false,"data":[
                      {"id":"si_fixture","quantity":1,"current_period_end":1972500000,"price":{{{Price}}}}]}}
                    """,
                _ => throw new InvalidOperationException("Unexpected Stripe request")
            });
            var sender = new SubscriptionInvitationSender(new()
            {
                FrontendOrigin = "http://localhost:3019", AllowLocalPickup = true, PickupDirectory = directory.FullName
            });
            await using var app = new ApiTestFactory(subscriptionGateway: CreateGateway(handler), invitationSender: sender);
            using var client = app.CreateClient();
            const string email = "admin@example.test";
            var start = await client.PostAsJsonAsync("/subscriptions/signups", new { adminEmail = email, plan = "essencial", cycle = "monthly" });
            start.EnsureSuccessStatusCode();
            var reference = System.Web.HttpUtility.ParseQueryString(handler.Requests.Last().Body)["client_reference_id"];
            Assert.True(Guid.TryParse(reference, out _));
            checkout["client_reference_id"] = reference;
            checkout["metadata"]!["hm_reference"] = reference;
            const string body = """{"livemode":false,"type":"checkout.session.completed","data":{"object":{"id":"cs_test_fixture"}}}""";
            async Task Notify()
            {
                using var message = new HttpRequestMessage(HttpMethod.Post, "/webhooks/stripe/subscriptions");
                message.Content = new StringContent(body, Encoding.UTF8, "application/json");
                message.Headers.Add("Stripe-Signature", Sign(body, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
                using var response = await client.SendAsync(message);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            checkout["payment_status"] = "unpaid";
            await Notify();
            Assert.False(await app.WithDbContextAsync(db => db.PendingSubscriptionSignups.AnyAsync(x => x.PaidAt != null)));
            checkout["payment_status"] = "paid";
            await Notify();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (!await app.WithDbContextAsync(db => db.PendingSubscriptionSignups.AnyAsync(x => x.InvitationSentAt != null)))
                await Task.Delay(100, timeout.Token);
            await Notify();
            Assert.False(await app.WithDbContextAsync(db => db.PendingSubscriptionSignups.AnyAsync(x => x.InvitationNextAttemptAt != null)));
            Assert.False(await app.WithDbContextAsync(db => db.Users.IgnoreQueryFilters().AnyAsync(x => x.Email == email)));
            var mail = await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(directory.FullName, "*.eml")));
            Assert.Contains($"To: {email}", mail);
            var plain = SubscriptionInvitationSenderTests.DecodePart(mail.Replace("\r\n", "\n"), "plain");
            var match = Regex.Match(plain, @"http://localhost:3019/institucional/cadastro#token=([a-zA-Z0-9_-]+)");
            Assert.True(match.Success);
            var form = new { token = match.Groups[1].Value, clinicName = "Clínica Convite", adminName = "Ana", adminPassword = Guid.NewGuid().ToString("N") };
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/subscriptions/complete", form)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/subscriptions/complete", form)).StatusCode);
            using var admin = await app.CreateAuthenticatedClientAsync(email, form.adminPassword);
            Assert.Equal("active", (await admin.GetFromJsonAsync<HealthManager.Application.CurrentSubscriptionResponse>("/subscriptions/current"))!.Status);
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/auth/clinic-access")).StatusCode);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("https://checkout.stripe.com/c/pay/opaque-token#checkout", true)]
    [InlineData("https://checkout.stripe.com/c/pay/cs_live_fixture", false)]
    [InlineData("https://checkout.stripe.com/", false)]
    [InlineData("https://checkout.stripe.com.example.org/c/pay/opaque", false)]
    public async Task CheckoutUsesOpaqueHostedUrlOnlyForTestSession(string hostedUrl, bool allowed)
    {
        var handler = new FakeHandler(request => request.Method == HttpMethod.Get
            ? $$$"""{"object":"list","has_more":false,"data":[{{{Price}}}]}"""
            : $$$"""{"id":"cs_test_fixture","livemode":false,"url":"{{{hostedUrl}}}"}""");
        var gateway = CreateGateway(handler);
        Task<CheckoutSession> Start() => gateway.CreateCheckoutAsync(Reference, "test@example.invalid", "essencial", "monthly", 0, DateTimeOffset.UtcNow.AddHours(2), default);
        if (allowed) Assert.Equal(hostedUrl, (await Start()).Url);
        else await Assert.ThrowsAsync<InvalidOperationException>(Start);
    }

    [Theory]
    [InlineData("essencial", "monthly", 9900, "R$ 99,00", "mês")]
    [InlineData("essencial", "annual", 95040, "R$ 950,40", "ano")]
    [InlineData("profissional", "monthly", 19900, "R$ 199,00", "mês")]
    [InlineData("profissional", "annual", 191040, "R$ 1.910,40", "ano")]
    [InlineData("clinica", "monthly", 39900, "R$ 399,00", "mês")]
    [InlineData("clinica", "annual", 383040, "R$ 3.830,40", "ano")]
    public async Task TrialCheckoutSendsTheTrialFieldsAndTheSameRequestOtherwise(string plan, string cycle, int amount, string money, string period)
    {
        var price = JsonNode.Parse(Price)!.AsObject();
        price["lookup_key"] = $"hm_saas_test_v1_{plan}_{cycle}";
        price["unit_amount"] = amount;
        price["product"] = $"prod_hm_saas_test_{plan}";
        price["recurring"]!["interval"] = cycle == "monthly" ? "month" : "year";
        price["metadata"]!["hm_plan"] = plan;
        price["metadata"]!["hm_cycle"] = cycle;
        price["metadata"]!["hm_lookup"] = $"hm_saas_test_v1_{plan}_{cycle}";
        var list = $$$"""{"has_more":false,"data":[{{{price.ToJsonString()}}}]}""";
        async Task<Dictionary<string, string>> Form(int trialDays)
        {
            var handler = new FakeHandler(request => request.Method == HttpMethod.Get ? list
                : """{"id":"cs_test_fixture","livemode":false,"url":"https://checkout.stripe.com/c/pay/opaque"}""");
            await CreateGateway(handler).CreateCheckoutAsync(Reference, "admin@example.test", plan, cycle, trialDays, DateTimeOffset.FromUnixTimeSeconds(1900000000), default);
            var body = System.Web.HttpUtility.ParseQueryString(handler.Requests[1].Body);
            Assert.Equal("hm-saas-signup-" + Reference.ToString("D"), handler.Requests[1].Idempotency);
            return body.AllKeys.ToDictionary(key => key!, key => body[key]!);
        }

        var immediate = await Form(0);
        var trial = await Form(7);
        var added = trial.Where(field => !immediate.ContainsKey(field.Key)).ToDictionary(field => field.Key, field => field.Value);
        Assert.Equal(new Dictionary<string, string>
        {
            ["subscription_data[trial_period_days]"] = "7",
            ["subscription_data[trial_settings][end_behavior][missing_payment_method]"] = "cancel",
            ["payment_method_collection"] = "always",
            ["metadata[hm_trial_days]"] = "7",
            ["custom_text[submit][message]"] = $"Teste gratuito de 7 dias. Ao fim do teste, {money} será cobrado neste cartão e renovado a cada {period} até o cancelamento. Cancele antes do fim do teste para não pagar."
        }, added);
        Assert.All(immediate, field => Assert.Equal(field.Value, trial[field.Key]));
        Assert.DoesNotContain(immediate.Keys, key => key.Contains("trial") || key.StartsWith("custom_text") || key == "payment_method_collection");
    }

    [Theory]
    [InlineData("7", "paid", 0, false, true, false)]
    [InlineData("7", "no_payment_required", 0, false, true, false)]
    [InlineData("7", "paid", 9900, false, false, true)]
    [InlineData("7", "unpaid", 0, false, false, false)]
    [InlineData(null, "paid", 0, false, false, true)]
    [InlineData(null, "no_payment_required", 0, false, false, true)]
    [InlineData(null, "paid", 9900, true, false, false)]
    [InlineData("31", "no_payment_required", 0, false, false, true)]
    public async Task ConfirmsATrialWithoutCallingItPaid(string? trialDays, string paymentStatus, int total, bool paid, bool started, bool divergent)
    {
        var checkout = Checkout();
        if (trialDays is not null) checkout["metadata"]!["hm_trial_days"] = trialDays;
        checkout["payment_status"] = paymentStatus;
        checkout["amount_total"] = total;
        checkout["line_items"]!["data"]![0]!["amount_total"] = total;
        var read = (await CreateGateway(new FakeHandler(_ => checkout.ToJsonString())).GetCheckoutAsync("cs_test_fixture", default))!;
        Assert.Equal((paid, started, divergent), (read.Paid, read.TrialStarted, read.Divergent));
        Assert.Equal(trialDays == "7" ? 7 : 0, read.TrialDays);
    }

    [Theory]
    [InlineData("trialing", "1770000000", "1770604800", "null", 1770604800L, false)]
    [InlineData("trialing", "1770000000", "1770604800", "1770604800", 1770604800L, true)]
    [InlineData("active", "1770000000", "1770604800", "1772000000", 1772500000L, true)]
    [InlineData("active", "null", "null", "1999999999", 1772500000L, false)]
    public async Task ReadsTrialDatesAndAScheduledCancellationDate(string status, string start, string end, string cancelAt, long periodEnd, bool cancels)
    {
        var subscription = $$$"""
            {"id":"sub_fixture","object":"subscription","customer":"cus_fixture","status":"{{{status}}}","livemode":false,
             "cancel_at_period_end":false,"cancel_at":{{{cancelAt}}},"trial_start":{{{start}}},"trial_end":{{{end}}},
             "items":{"object":"list","has_more":false,"data":[{"id":"si_fixture","quantity":1,"current_period_end":1772500000,"price":{{{Price}}}}]}}
            """;
        var state = (await CreateGateway(new FakeHandler(_ => subscription)).GetSubscriptionAsync("sub_fixture", default))!;
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(periodEnd), state.CurrentPeriodEnd);
        Assert.Equal(cancels, state.CancelAtPeriodEnd);
        Assert.Equal(end == "null" ? null : DateTimeOffset.FromUnixTimeSeconds(long.Parse(end)), state.TrialEnd);
    }

    [Fact]
    public async Task AcceptsTheTrialWillEndEvent()
    {
        const string body = """{"livemode":false,"type":"customer.subscription.trial_will_end","data":{"object":{"id":"sub_fixture"}}}""";
        var gateway = CreateGateway(new FakeHandler(_ => throw new Exception("Unexpected HTTP request")));
        var webhook = await gateway.ParseWebhookAsync(body, Sign(body, DateTimeOffset.UtcNow.ToUnixTimeSeconds()), default);
        Assert.Equal(("customer.subscription.trial_will_end", "sub_fixture"), (webhook!.Type, webhook.ObjectId));
    }

    private static string Sign(string body, long timestamp)
    {
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(WebhookSecret), Encoding.UTF8.GetBytes($"{timestamp}.{body}"));
        return $"t={timestamp},v1={new string('0', 64)},v1={Convert.ToHexString(mac).ToLowerInvariant()}";
    }

    private sealed record CapturedRequest(string Url, string Body, string Version, string? Idempotency);

    private sealed class FakeHandler(Func<HttpRequestMessage, string> response) : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("https", request.RequestUri?.Scheme);
            Assert.Equal("api.stripe.com", request.RequestUri?.Host);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Requests.Add(new(request.RequestUri!.AbsoluteUri, request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken),
                request.Headers.GetValues("Stripe-Version").Single(), request.Headers.TryGetValues("Idempotency-Key", out var values) ? values.Single() : null));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response(request), Encoding.UTF8, "application/json") };
        }
    }
}
