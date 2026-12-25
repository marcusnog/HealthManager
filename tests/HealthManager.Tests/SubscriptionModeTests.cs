using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using HealthManager.Application;
using HealthManager.Infrastructure.Integrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting.Internal;
using Xunit;

namespace HealthManager.Tests;

public sealed class SubscriptionModeTests : IDisposable
{
    private const string WebhookSecret = "whsec_fakefixture";
    private static readonly Guid Reference = Guid.Parse("7a0d2d2e-6f0b-4a53-9d55-0d6c2a5b9e11");
    private readonly DirectoryInfo keys = Directory.CreateTempSubdirectory("hm-keys-");

    public void Dispose() => keys.Delete(recursive: true);

    internal static Dictionary<string, string?> LiveSettings(string keyDirectory, bool sales = true) => new()
    {
        ["STRIPE_SUBSCRIPTIONS_LIVE_ENABLED"] = "true",
        ["STRIPE_LIVE_SECRET_KEY"] = "sk_live_fakefixture",
        ["STRIPE_LIVE_WEBHOOK_SECRET"] = WebhookSecret,
        ["STRIPE_SUBSCRIPTIONS_SALES_ENABLED"] = sales ? "true" : "",
        ["STRIPE_SUBSCRIPTIONS_FRONTEND_ORIGIN"] = "https://app.example.invalid",
        ["SUBSCRIPTION_SMTP_HOST"] = "smtp.example.invalid",
        ["SUBSCRIPTION_SMTP_PORT"] = "587",
        ["SUBSCRIPTION_SMTP_FROM"] = "billing@example.invalid",
        ["SUBSCRIPTION_SMTP_USERNAME"] = "billing@example.invalid",
        ["SUBSCRIPTION_SMTP_PASSWORD"] = "fake-smtp-password",
        ["SUBSCRIPTION_KEY_DIRECTORY"] = keyDirectory,
        ["SUBSCRIPTION_LOCAL_MAILBOX_ONLY"] = "",
        ["DATABASE_URL"] = "Host=db.invalid;Database=fake",
        ["USE_INMEMORY_DATABASE"] = "false",
        ["STRIPE_SANDBOX_SECRET_KEY"] = "",
        ["STRIPE_SUBSCRIPTIONS_WEBHOOK_SECRET"] = "",
        ["STRIPE_SUBSCRIPTIONS_STAGING_ENABLED"] = ""
    };

    private static StripeSubscriptionOptions Read(Dictionary<string, string?> settings, string environment = "Production") =>
        StripeSubscriptionOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
            new HostingEnvironment { EnvironmentName = environment });

    [Fact]
    public void EveryLiveConditionTogetherEnablesLive()
    {
        var options = Read(LiveSettings(keys.FullName));
        Assert.Equal(SubscriptionMode.Live, options.Mode);
        Assert.True(options.AcceptsNewContracts);
        Assert.Empty(options.PendingVariables);
        Assert.Empty(Directory.GetFiles(keys.FullName));

        var paused = Read(LiveSettings(keys.FullName, sales: false));
        Assert.Equal(SubscriptionMode.Live, paused.Mode);
        Assert.False(paused.AcceptsNewContracts);
    }

    [Theory]
    [InlineData("STRIPE_SUBSCRIPTIONS_LIVE_ENABLED", "")]
    [InlineData("STRIPE_SUBSCRIPTIONS_LIVE_ENABLED", "True")]
    [InlineData("STRIPE_SUBSCRIPTIONS_LIVE_ENABLED", "1")]
    [InlineData("STRIPE_LIVE_SECRET_KEY", "")]
    [InlineData("STRIPE_LIVE_SECRET_KEY", "sk_test_fakefixture")]
    [InlineData("STRIPE_LIVE_WEBHOOK_SECRET", "")]
    [InlineData("STRIPE_SUBSCRIPTIONS_FRONTEND_ORIGIN", "http://app.example.invalid")]
    [InlineData("STRIPE_SUBSCRIPTIONS_FRONTEND_ORIGIN", "https://localhost")]
    [InlineData("STRIPE_SUBSCRIPTIONS_FRONTEND_ORIGIN", "https://app.example.invalid/site")]
    [InlineData("SUBSCRIPTION_SMTP_HOST", "")]
    [InlineData("SUBSCRIPTION_SMTP_PORT", "465")]
    [InlineData("SUBSCRIPTION_SMTP_FROM", "")]
    [InlineData("SUBSCRIPTION_SMTP_USERNAME", "")]
    [InlineData("SUBSCRIPTION_SMTP_PASSWORD", "")]
    [InlineData("SUBSCRIPTION_LOCAL_MAILBOX_ONLY", "true")]
    [InlineData("SUBSCRIPTION_KEY_DIRECTORY", "")]
    [InlineData("SUBSCRIPTION_KEY_DIRECTORY", "relative/keys")]
    [InlineData("DATABASE_URL", "")]
    [InlineData("USE_INMEMORY_DATABASE", "true")]
    [InlineData("STRIPE_SANDBOX_SECRET_KEY", "sk_test_fakefixture")]
    [InlineData("STRIPE_SUBSCRIPTIONS_STAGING_ENABLED", "true")]
    public void AnyUnmetLiveConditionIsOffAndNamesOnlyTheVariable(string variable, string value)
    {
        var settings = LiveSettings(keys.FullName);
        settings[variable] = value;
        var options = Read(settings);
        Assert.Equal(SubscriptionMode.Off, options.Mode);
        Assert.False(options.AcceptsNewContracts);
        Assert.Equal([variable], options.PendingVariables);
    }

    [Fact]
    public void MissingKeyDirectoryIsOff()
    {
        var options = Read(LiveSettings(Path.Combine(keys.FullName, "absent")));
        Assert.Equal(SubscriptionMode.Off, options.Mode);
        Assert.Equal(["SUBSCRIPTION_KEY_DIRECTORY"], options.PendingVariables);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    [InlineData("Staging")]
    [InlineData("production")]
    [InlineData("Homolog")]
    public void LiveCredentialsNeverWorkOutsideProduction(string environment) =>
        Assert.Equal(SubscriptionMode.Off, Read(LiveSettings(keys.FullName), environment).Mode);

    [Fact]
    public void ProductionWithoutNewVariablesIsOffEvenWithTestCredentials()
    {
        var options = Read(new()
        {
            ["STRIPE_SANDBOX_SECRET_KEY"] = "sk_test_fakefixture", ["STRIPE_SUBSCRIPTIONS_WEBHOOK_SECRET"] = WebhookSecret,
            ["STRIPE_SUBSCRIPTIONS_FRONTEND_ORIGIN"] = "https://app.example.invalid",
            ["STRIPE_SUBSCRIPTIONS_STAGING_ENABLED"] = "true", ["STRIPE_LIVE_SECRET_KEY"] = "",
            ["STRIPE_SUBSCRIPTIONS_LIVE_ENABLED"] = "", ["STRIPE_SUBSCRIPTIONS_SALES_ENABLED"] = "true"
        });
        Assert.Equal(SubscriptionMode.Off, options.Mode);
        Assert.Empty(options.PendingVariables);
    }

    [Theory]
    [InlineData("STRIPE_LIVE_SECRET_KEY")]
    [InlineData("STRIPE_LIVE_WEBHOOK_SECRET")]
    [InlineData("STRIPE_LIVE_CATALOG_KEY")]
    [InlineData("STRIPE_SUBSCRIPTIONS_LIVE_ENABLED")]
    public void AnyLiveVariableTurnsTestModeOff(string variable)
    {
        var settings = new Dictionary<string, string?>
        {
            ["STRIPE_SANDBOX_SECRET_KEY"] = "sk_test_fakefixture", ["STRIPE_SUBSCRIPTIONS_WEBHOOK_SECRET"] = WebhookSecret,
            ["STRIPE_SUBSCRIPTIONS_FRONTEND_ORIGIN"] = "http://localhost:3019"
        };
        Assert.Equal(SubscriptionMode.Test, Read(settings, "Development").Mode);
        settings[variable] = "fake";
        var mixed = Read(settings, "Development");
        Assert.Equal(SubscriptionMode.Off, mixed.Mode);
        Assert.Equal([variable], mixed.PendingVariables);
    }

    private StripeSubscriptionGateway LiveGateway(FakeStripe handler) => new(new HttpClient(handler), Read(LiveSettings(keys.FullName)));

    [Fact]
    public async Task LiveGatewayMirrorsTheTestOneWithItsOwnCatalogueAndSessions()
    {
        var stripe = new FakeStripe();
        var gateway = LiveGateway(stripe);
        var session = await gateway.CreateCheckoutAsync(Reference, "admin@example.invalid", "essencial", "monthly", 0, DateTimeOffset.UtcNow.AddHours(2), default);
        Assert.Equal(new CheckoutSession("cs_live_fixture", FakeStripe.HostedUrl), session);
        Assert.Contains("hm_saas_live_v1_essencial_monthly", stripe.Requests[0].Url);
        Assert.Contains("metadata[hm_flow]=healthmanager-saas-live-v1", WebUtility.UrlDecode(stripe.Requests[1].Body));

        var checkout = await gateway.GetCheckoutAsync("cs_live_fixture", default);
        Assert.True(checkout!.Paid);
        Assert.True(checkout.Livemode);
        Assert.False(checkout.Divergent);
        Assert.True((await gateway.GetSubscriptionAsync("sub_fixture", default))!.Livemode);
        var (body, signature) = FakeStripe.Event("checkout.session.completed", "cs_live_fixture", livemode: true);
        Assert.True((await gateway.ParseWebhookAsync(body, signature, default))!.Livemode);
    }

    [Fact]
    public async Task LiveGatewayRejectsEverythingFromTheTestAccount()
    {
        var stripe = new FakeStripe();
        var gateway = LiveGateway(stripe);
        Task<CheckoutSession> Create() => gateway.CreateCheckoutAsync(Reference, "admin@example.invalid", "essencial", "monthly", 0, DateTimeOffset.UtcNow.AddHours(2), default);

        foreach (var alter in new Action<JsonObject>[]
        {
            price => price["livemode"] = false,
            price => price.Remove("livemode"),
            price => price["lookup_key"] = "hm_saas_test_v1_essencial_monthly",
            price => price["product"] = "prod_hm_saas_test_essencial",
            price => price["metadata"]!["hm_catalog"] = "healthmanager-saas-test-v1"
        })
        {
            stripe.AlterPrice = alter;
            await Assert.ThrowsAsync<InvalidOperationException>(Create);
        }
        Assert.DoesNotContain(stripe.Requests, request => request.Url.EndsWith("checkout/sessions"));
        stripe.AlterPrice = null;

        stripe.CreatedSession = """{"id":"cs_test_fixture","livemode":true,"url":"https://checkout.stripe.com/c/pay/opaque"}""";
        await Assert.ThrowsAsync<InvalidOperationException>(Create);
        stripe.CreatedSession = """{"id":"cs_live_fixture","livemode":false,"url":"https://checkout.stripe.com/c/pay/opaque"}""";
        await Assert.ThrowsAsync<InvalidOperationException>(Create);
        stripe.CreatedSession = """{"id":"cs_live_fixture","livemode":true,"url":"https://checkout.stripe.com/c/pay/cs_test_fixture"}""";
        await Assert.ThrowsAsync<InvalidOperationException>(Create);

        Assert.Null(await gateway.GetCheckoutAsync("cs_test_fixture", default));
        stripe.AlterSession = session => session["livemode"] = false;
        Assert.Null(await gateway.GetCheckoutAsync("cs_live_fixture", default));
        stripe.AlterSession = session => session["metadata"]!["hm_flow"] = "healthmanager-saas-test-v1";
        Assert.Null(await gateway.GetCheckoutAsync("cs_live_fixture", default));
        stripe.SubscriptionLivemode = false;
        Assert.Null(await gateway.GetSubscriptionAsync("sub_fixture", default));

        var (body, signature) = FakeStripe.Event("invoice.paid", "sub_fixture", livemode: false);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => gateway.ParseWebhookAsync(body, signature, default));
        var (testBody, testSignature) = FakeStripe.Event("checkout.session.completed", "cs_test_fixture", livemode: true);
        Assert.Null(await gateway.ParseWebhookAsync(testBody, testSignature, default));
    }

    [Theory]
    [InlineData("amount_total", "10000", true)]
    [InlineData("payment_status", "\"unpaid\"", false)]
    public async Task APaidSessionThatDoesNotMatchTheCatalogueIsReportedAsDivergent(string property, string value, bool divergent)
    {
        var stripe = new FakeStripe { AlterSession = session => session[property] = JsonNode.Parse(value) };
        var checkout = await LiveGateway(stripe).GetCheckoutAsync("cs_live_fixture", default);
        Assert.False(checkout!.Paid);
        Assert.Equal(divergent, checkout.Divergent);
    }

    [Fact]
    public async Task APaidSessionWithAnUnknownPriceIsStillReported()
    {
        var stripe = new FakeStripe { AlterSession = session => session["line_items"]!["data"]![0]!["price"]!["unit_amount"] = 1 };
        var checkout = await LiveGateway(stripe).GetCheckoutAsync("cs_live_fixture", default);
        Assert.True(checkout!.Divergent);
        Assert.Equal(Reference, checkout.Reference);
    }

    [Theory]
    [InlineData("missing", "active", CheckoutResolution.Missing)]
    [InlineData("expired", "active", CheckoutResolution.Expired)]
    [InlineData("open", "active", CheckoutResolution.Unresolved)]
    [InlineData("complete", "active", CheckoutResolution.Unresolved)]
    [InlineData("complete", "past_due", CheckoutResolution.Unresolved)]
    [InlineData("complete", "canceled", CheckoutResolution.Terminated)]
    [InlineData("complete", "incomplete_expired", CheckoutResolution.Terminated)]
    public async Task ResolvesAStuckSessionFromStatusAndSubscription(string session, string subscription, CheckoutResolution expected)
    {
        var stripe = new FakeStripe { SubscriptionStatus = subscription };
        if (session == "missing") stripe.MissingSession = true;
        else stripe.AlterSession = json => json["status"] = session;
        Assert.Equal(expected, await LiveGateway(stripe).ResolveStuckCheckoutAsync("cs_live_fixture", default));
    }

    internal sealed class FakeStripe : HttpMessageHandler
    {
        public const string HostedUrl = "https://checkout.stripe.com/c/pay/opaque";
        public List<(string Url, string Body)> Requests { get; } = [];
        public Action<JsonObject>? AlterPrice { get; set; }
        public Action<JsonObject>? AlterSession { get; set; }
        public string CreatedSession { get; set; } = $$"""{"id":"cs_live_fixture","livemode":true,"url":"{{HostedUrl}}"}""";
        public bool MissingSession { get; set; }
        public bool SubscriptionLivemode { get; set; } = true;
        public string SubscriptionStatus { get; set; } = "active";
        public bool Fail { get; set; }
        public Guid SessionReference { get; set; } = Reference;
        public string Email { get; set; } = "admin@example.invalid";

        private JsonObject PriceJson()
        {
            var price = JsonNode.Parse("""
                {"id":"price_fixture","object":"price","active":true,"livemode":true,
                 "lookup_key":"hm_saas_live_v1_essencial_monthly","currency":"brl","unit_amount":9900,
                 "type":"recurring","billing_scheme":"per_unit","product":"prod_hm_saas_live_essencial",
                 "recurring":{"interval":"month","interval_count":1,"usage_type":"licensed"},
                 "metadata":{"hm_catalog":"healthmanager-saas-live-v1","hm_plan":"essencial",
                  "hm_cycle":"monthly","hm_lookup":"hm_saas_live_v1_essencial_monthly"}}
                """)!.AsObject();
            AlterPrice?.Invoke(price);
            return price;
        }

        private string SessionJson()
        {
            var session = JsonNode.Parse($$$"""
                {"id":"cs_live_fixture","object":"checkout.session","livemode":true,"mode":"subscription","currency":"brl",
                 "client_reference_id":"{{{SessionReference:D}}}","payment_link":null,
                 "metadata":{"hm_flow":"healthmanager-saas-live-v1","hm_reference":"{{{SessionReference:D}}}"},
                 "customer_details":{"email":"{{{Email}}}"},"customer":"cus_fixture","subscription":"sub_fixture",
                 "payment_method_types":["card"],"status":"complete","payment_status":"paid","amount_total":9900,
                 "line_items":{"object":"list","has_more":false,"data":[{"quantity":1,"amount_total":9900,"price":{{{PriceJson().ToJsonString()}}}}]}}
                """)!.AsObject();
            AlterSession?.Invoke(session);
            return session.ToJsonString();
        }

        public static (string Body, string Signature) Event(string type, string objectId, bool livemode)
        {
            var data = type.StartsWith("invoice.") ? $$"""{"subscription":"{{objectId}}"}""" : $$"""{"id":"{{objectId}}"}""";
            var body = $$$"""{"livemode":{{{(livemode ? "true" : "false")}}},"type":"{{{type}}}","data":{"object":{{{data}}}}}""";
            var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(WebhookSecret), Encoding.UTF8.GetBytes($"{time}.{body}"));
            return (body, $"t={time},v1={Convert.ToHexString(mac).ToLowerInvariant()}");
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Requests) Requests.Add((request.RequestUri!.AbsoluteUri, body));
            if (Fail) return new(HttpStatusCode.InternalServerError);
            var path = request.RequestUri.AbsolutePath;
            if (MissingSession && path.StartsWith("/v1/checkout/sessions/")) return new(HttpStatusCode.NotFound);
            var json = path switch
            {
                "/v1/prices" => $$"""{"object":"list","has_more":false,"data":[{{PriceJson().ToJsonString()}}]}""",
                "/v1/checkout/sessions" => CreatedSession,
                _ when path.StartsWith("/v1/checkout/sessions/") => SessionJson(),
                "/v1/subscriptions/sub_fixture" => $$$"""
                    {"id":"sub_fixture","object":"subscription","customer":"cus_fixture","status":"{{{SubscriptionStatus}}}",
                     "livemode":{{{(SubscriptionLivemode ? "true" : "false")}}},"cancel_at_period_end":false,
                     "items":{"object":"list","has_more":false,"data":[
                      {"id":"si_fixture","quantity":1,"current_period_end":1972500000,"price":{{{PriceJson().ToJsonString()}}}}]}}
                    """,
                _ => throw new InvalidOperationException("Unexpected Stripe request")
            };
            return new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
