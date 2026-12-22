using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HealthManager.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HealthManager.Infrastructure.Integrations;

public static class StripeSubscriptionRegistration
{
    public static IServiceCollection AddStripeSubscriptions(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        services.AddSingleton(StripeSubscriptionOptions.FromConfiguration(configuration, environment));
        services.AddHttpClient<ISubscriptionGateway, StripeSubscriptionGateway>(client => client.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers();
        return services;
    }
}

public sealed class StripeSubscriptionOptions
{
    public string? SecretKey { get; init; }
    public string? WebhookSecret { get; init; }
    public string? FrontendOrigin { get; init; }
    public bool SandboxEnvironment { get; init; }

    public bool Enabled => SandboxEnvironment &&
        Regex.IsMatch(SecretKey ?? "", "^(sk|rk)_test_[A-Za-z0-9]+$") &&
        Regex.IsMatch(WebhookSecret ?? "", "^whsec_[A-Za-z0-9]+$") &&
        Uri.TryCreate(FrontendOrigin, UriKind.Absolute, out var origin) &&
        (origin.Scheme == Uri.UriSchemeHttps || (origin.Scheme == Uri.UriSchemeHttp && origin.IsLoopback)) &&
        origin.PathAndQuery == "/" && origin.UserInfo.Length == 0 && origin.Fragment.Length == 0;

    public static StripeSubscriptionOptions FromConfiguration(IConfiguration configuration, IHostEnvironment environment) => new()
    {
        SecretKey = configuration["STRIPE_SANDBOX_SECRET_KEY"],
        WebhookSecret = configuration["STRIPE_SUBSCRIPTIONS_WEBHOOK_SECRET"],
        FrontendOrigin = configuration["STRIPE_SUBSCRIPTIONS_FRONTEND_ORIGIN"],
        SandboxEnvironment = environment.IsDevelopment() || environment.IsEnvironment("Testing") ||
            (environment.IsStaging() && configuration["STRIPE_SUBSCRIPTIONS_STAGING_ENABLED"] == "true" &&
             SubscriptionInvitationOptions.FromConfiguration(configuration, environment.EnvironmentName).StagingReady)
    };
}

public sealed class StripeSubscriptionGateway(HttpClient client, StripeSubscriptionOptions options) : ISubscriptionGateway
{
    public const string ApiVersion = "2025-03-31.basil";
    private const string Catalog = "healthmanager-saas-test-v1";

    public bool Enabled => options.Enabled;

    private sealed record PriceDefinition(string Plan, string Cycle, int Amount)
    {
        public string LookupKey => $"hm_saas_test_v1_{Plan}_{Cycle}";
        public string ProductId => $"prod_hm_saas_test_{Plan}";
        public string Interval => Cycle == "monthly" ? "month" : "year";
    }

    private static readonly PriceDefinition[] Prices =
    [
        new("essencial", "monthly", 9900), new("essencial", "annual", 95040),
        new("profissional", "monthly", 19900), new("profissional", "annual", 191040),
        new("clinica", "monthly", 39900), new("clinica", "annual", 383040)
    ];

    public async Task<string> CreateCheckoutAsync(Guid reference, string adminEmail, string plan, string cycle, DateTimeOffset expiresAt, CancellationToken ct)
    {
        EnsureEnabled();
        var definition = Prices.SingleOrDefault(candidate => candidate.Plan == plan && candidate.Cycle == cycle)
            ?? throw new InvalidOperationException("Plano ou ciclo inválido.");
        var lookup = await RequestAsync(HttpMethod.Get, $"prices?lookup_keys%5B%5D={definition.LookupKey}&active=true&limit=2", ct);
        if (!TrySingleItem(lookup, out var price) || !ValidPrice(price, definition, requireActive: true))
            throw new InvalidOperationException("O preço de teste não corresponde ao catálogo HealthManager.");

        var form = new Dictionary<string, string>
        {
            ["mode"] = "subscription",
            ["client_reference_id"] = reference.ToString("D"),
            ["expires_at"] = expiresAt.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["customer_email"] = adminEmail,
            ["metadata[hm_flow]"] = Catalog,
            ["metadata[hm_reference]"] = reference.ToString("D"),
            ["line_items[0][price]"] = String(price, "id"),
            ["line_items[0][quantity]"] = "1",
            ["payment_method_types[0]"] = "card",
            ["allow_promotion_codes"] = "false",
            ["automatic_tax[enabled]"] = "false",
            ["success_url"] = ReturnUrl("/institucional?assinatura=sucesso"),
            ["cancel_url"] = ReturnUrl("/institucional?assinatura=cancelada#planos")
        };
        var session = await RequestAsync(HttpMethod.Post, "checkout/sessions", ct, form, $"hm-saas-signup-{reference:D}");
        if (!IsFalse(session, "livemode") || !ValidId(String(session, "id"), "cs_test_"))
            throw new InvalidOperationException("Sessão Stripe de teste inválida.");
        // Stripe returns an opaque hosted URL. The session id and mode are separate response fields.
        var url = HostedUrl(session, "checkout.stripe.com");
        if (new Uri(url).AbsolutePath == "/" || Uri.UnescapeDataString(url).Contains("cs_live_", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("URL de checkout inválida para o sandbox.");
        return url;
    }

    public Task<SubscriptionWebhook?> ParseWebhookAsync(string body, string signature, CancellationToken ct)
    {
        EnsureEnabled();
        ct.ThrowIfCancellationRequested();
        if (!VerifySignature(body, signature)) throw new UnauthorizedAccessException("Assinatura Stripe inválida.");
        try
        {
            using var document = JsonDocument.Parse(body);
            var webhook = document.RootElement;
            if (!IsFalse(webhook, "livemode")) throw new UnauthorizedAccessException("Evento Stripe fora do modo de teste.");
            var type = String(webhook, "type");
            var data = Property(Property(webhook, "data"), "object");
            string objectId;
            switch (type)
            {
                case "checkout.session.completed":
                case "checkout.session.expired":
                    objectId = String(data, "id");
                    if (!ValidId(objectId, "cs_test_")) return Task.FromResult<SubscriptionWebhook?>(null);
                    break;
                case "invoice.paid":
                case "invoice.payment_failed":
                    objectId = String(Property(Property(Property(data, "parent"), "subscription_details"), "subscription"));
                    if (objectId.Length == 0) objectId = String(data, "subscription"); // Pre-Basil webhook endpoints.
                    if (!ValidId(objectId, "sub_")) return Task.FromResult<SubscriptionWebhook?>(null);
                    break;
                case "customer.subscription.updated":
                case "customer.subscription.deleted":
                    objectId = String(data, "id");
                    if (!ValidId(objectId, "sub_")) return Task.FromResult<SubscriptionWebhook?>(null);
                    break;
                default:
                    return Task.FromResult<SubscriptionWebhook?>(null);
            }
            return Task.FromResult<SubscriptionWebhook?>(new(type, objectId, false));
        }
        catch (JsonException)
        {
            throw new UnauthorizedAccessException("Evento Stripe inválido.");
        }
    }

    public async Task<SubscriptionCheckout?> GetCheckoutAsync(string checkoutId, CancellationToken ct)
    {
        EnsureEnabled();
        if (!ValidId(checkoutId, "cs_test_")) return null;
        var session = await RequestAsync(HttpMethod.Get, $"checkout/sessions/{checkoutId}?expand%5B%5D=line_items", ct);
        if (session.ValueKind == JsonValueKind.Undefined || String(session, "id") != checkoutId ||
            !IsFalse(session, "livemode") || String(session, "mode") != "subscription" || String(session, "currency") != "brl" ||
            !Guid.TryParse(String(session, "client_reference_id"), out var reference) || reference == Guid.Empty ||
            Property(session, "payment_link").ValueKind != JsonValueKind.Null ||
            String(Property(session, "metadata"), "hm_flow") != Catalog ||
            String(Property(session, "metadata"), "hm_reference") != reference.ToString("D") ||
            !TrySingleItem(Property(session, "line_items"), out var item) || Number(item, "quantity") != 1)
            return null;

        var definition = IdentifyPrice(Property(item, "price"));
        var methods = Property(session, "payment_method_types");
        if (definition is null || methods.ValueKind != JsonValueKind.Array || methods.GetArrayLength() != 1 || String(methods[0]) != "card")
            return null;

        var email = String(Property(session, "customer_details"), "email");
        var customer = String(session, "customer");
        var subscription = String(session, "subscription");
        var paid = String(session, "status") == "complete" && String(session, "payment_status") == "paid" &&
            email.Length > 0 && ValidId(customer, "cus_") && ValidId(subscription, "sub_") &&
            Number(session, "amount_total") == definition.Amount && Number(item, "amount_total") == definition.Amount;
        return new(reference, email.Length == 0 ? String(session, "customer_email") : email, paid, false, customer, subscription, definition.Plan, definition.Cycle);
    }

    public async Task<SubscriptionState?> GetSubscriptionAsync(string subscriptionId, CancellationToken ct)
    {
        EnsureEnabled();
        if (!ValidId(subscriptionId, "sub_")) return null;
        var subscription = await RequestAsync(HttpMethod.Get, $"subscriptions/{subscriptionId}", ct);
        if (String(subscription, "id") != subscriptionId || !IsFalse(subscription, "livemode") ||
            !TrySingleItem(Property(subscription, "items"), out var item) || Number(item, "quantity") != 1)
            return null;

        var definition = IdentifyPrice(Property(item, "price"));
        var customer = String(subscription, "customer");
        var status = String(subscription, "status");
        if (definition is null || !ValidId(customer, "cus_") || status.Length == 0) return null;

        var end = Property(item, "current_period_end");
        DateTimeOffset? periodEnd = end.ValueKind == JsonValueKind.Number && end.TryGetInt64(out var seconds) &&
            seconds >= 0 && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds() ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
        return new(subscriptionId, customer, status, definition.Plan, definition.Cycle, periodEnd,
            Property(subscription, "cancel_at_period_end").ValueKind == JsonValueKind.True, false);
    }

    public async Task<string> CreatePortalAsync(string customerId, CancellationToken ct)
    {
        EnsureEnabled();
        if (!ValidId(customerId, "cus_")) throw new InvalidOperationException("Cliente Stripe inválido.");
        var session = await RequestAsync(HttpMethod.Post, "billing_portal/sessions", ct, new()
        {
            ["customer"] = customerId,
            ["return_url"] = ReturnUrl("/#assinatura")
        });
        if (!IsFalse(session, "livemode") || String(session, "customer") != customerId)
            throw new InvalidOperationException("Sessão Stripe de teste inválida.");
        return HostedUrl(session, "billing.stripe.com");
    }

    private bool VerifySignature(string body, string signature)
    {
        var fields = signature.Split(',', StringSplitOptions.TrimEntries);
        var times = fields.Where(field => field.StartsWith("t=", StringComparison.Ordinal)).ToArray();
        if (times.Length != 1 || !long.TryParse(times[0].AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var timestamp)) return false;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (timestamp < now - 300 || timestamp > now + 300) return false;

        var payload = Encoding.UTF8.GetBytes($"{timestamp.ToString(CultureInfo.InvariantCulture)}.{body}");
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(options.WebhookSecret!), payload);
        foreach (var field in fields.Where(field => field.StartsWith("v1=", StringComparison.Ordinal) && field.Length == 67))
        {
            try
            {
                if (CryptographicOperations.FixedTimeEquals(expected, Convert.FromHexString(field[3..]))) return true;
            }
            catch (FormatException) { }
        }
        return false;
    }

    private async Task<JsonElement> RequestAsync(HttpMethod method, string path, CancellationToken ct, Dictionary<string, string>? form = null, string? idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(method, $"https://api.stripe.com/v1/{path}");
        request.Headers.Authorization = new("Bearer", options.SecretKey);
        request.Headers.Add("Stripe-Version", ApiVersion);
        if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (form is not null) request.Content = new FormUrlEncodedContent(form);

        try
        {
            using var response = await client.SendAsync(request, ct);
            if (method == HttpMethod.Get && response.StatusCode == HttpStatusCode.NotFound) return default;
            if (!response.IsSuccessStatusCode) throw new HttpRequestException("A API Stripe de teste recusou a operação.");
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new HttpRequestException("Resposta inválida da API Stripe de teste.");
        }
        catch (HttpRequestException)
        {
            throw new HttpRequestException("Falha de comunicação com a API Stripe de teste.");
        }
    }

    private static PriceDefinition? IdentifyPrice(JsonElement price) => Prices.SingleOrDefault(definition => ValidPrice(price, definition, requireActive: false));

    private static bool ValidPrice(JsonElement price, PriceDefinition definition, bool requireActive)
    {
        var recurring = Property(price, "recurring");
        var metadata = Property(price, "metadata");
        return String(price, "object") == "price" && ValidId(String(price, "id"), "price_") && IsFalse(price, "livemode") &&
            (!requireActive || Property(price, "active").ValueKind == JsonValueKind.True) &&
            String(price, "lookup_key") == definition.LookupKey && String(price, "currency") == "brl" && Number(price, "unit_amount") == definition.Amount &&
            String(price, "type") == "recurring" && String(price, "billing_scheme") == "per_unit" && String(price, "product") == definition.ProductId &&
            String(recurring, "interval") == definition.Interval && Number(recurring, "interval_count") == 1 && String(recurring, "usage_type") == "licensed" &&
            String(metadata, "hm_catalog") == Catalog && String(metadata, "hm_plan") == definition.Plan &&
            String(metadata, "hm_cycle") == definition.Cycle && String(metadata, "hm_lookup") == definition.LookupKey;
    }

    private string ReturnUrl(string path) => options.FrontendOrigin!.TrimEnd('/') + path;
    private void EnsureEnabled()
    {
        if (!Enabled) throw new InvalidOperationException("Assinaturas Stripe de teste indisponíveis.");
    }

    private static bool TrySingleItem(JsonElement list, out JsonElement item)
    {
        item = default;
        var data = Property(list, "data");
        if (!IsFalse(list, "has_more") || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() != 1) return false;
        item = data[0];
        return true;
    }

    private static string HostedUrl(JsonElement value, string expectedHost)
    {
        var url = String(value, "url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.Host != expectedHost ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0) throw new InvalidOperationException("URL Stripe inválida.");
        return url;
    }

    private static bool ValidId(string id, string prefix) => id.StartsWith(prefix, StringComparison.Ordinal) &&
        id.Length > prefix.Length && id[prefix.Length..].All(char.IsAsciiLetterOrDigit);

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var property) ? property : default;
    private static bool IsFalse(JsonElement element, string name) => Property(element, name).ValueKind == JsonValueKind.False;
    private static string String(JsonElement element, string name) => String(Property(element, name));
    private static string String(JsonElement element) => element.ValueKind == JsonValueKind.String ? element.GetString() ?? "" : "";
    private static int? Number(JsonElement element, string name) => Property(element, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var n) ? n : null;
}
