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
    /// <summary>Every live condition that is not the shape of a credential or of the origin holds.</summary>
    public bool LiveEnvironment { get; init; }
    public bool SalesEnabled { get; init; }
    /// <summary>Names (never values) of the variables that keep a requested configuration off.</summary>
    public IReadOnlyList<string> PendingVariables { get; init; } = [];

    public SubscriptionMode Mode =>
        SandboxEnvironment && IsSecretKey(SecretKey, "test") && IsWebhookSecret(WebhookSecret) && IsOrigin(FrontendOrigin, allowLocalHttp: true) ? SubscriptionMode.Test :
        LiveEnvironment && IsSecretKey(SecretKey, "live") && IsWebhookSecret(WebhookSecret) && IsOrigin(FrontendOrigin, allowLocalHttp: false) ? SubscriptionMode.Live :
        SubscriptionMode.Off;

    public bool Enabled => Mode != SubscriptionMode.Off;
    public bool AcceptsNewContracts => Mode == SubscriptionMode.Test || Mode == SubscriptionMode.Live && SalesEnabled;

    private static bool IsSecretKey(string? key, string mode) => Regex.IsMatch(key ?? "", $@"^(sk|rk)_{mode}_[A-Za-z0-9]+\z");
    private static bool IsWebhookSecret(string? secret) => Regex.IsMatch(secret ?? "", @"^whsec_[A-Za-z0-9]+\z");
    private static bool IsOrigin(string? value, bool allowLocalHttp) =>
        Uri.TryCreate(value, UriKind.Absolute, out var origin) &&
        (allowLocalHttp
            ? origin.Scheme == Uri.UriSchemeHttps || (origin.Scheme == Uri.UriSchemeHttp && origin.IsLoopback)
            : origin.Scheme == Uri.UriSchemeHttps && !origin.IsLoopback) &&
        origin.PathAndQuery == "/" && origin.UserInfo.Length == 0 && origin.Fragment.Length == 0;

    public static StripeSubscriptionOptions FromConfiguration(IConfiguration configuration, IHostEnvironment environment)
    {
        var liveVariables = configuration.AsEnumerable()
            .Where(pair => !string.IsNullOrEmpty(pair.Value) &&
                (pair.Key.StartsWith("STRIPE_LIVE_", StringComparison.OrdinalIgnoreCase) ||
                 pair.Key.Equals("STRIPE_SUBSCRIPTIONS_LIVE_ENABLED", StringComparison.OrdinalIgnoreCase)))
            .Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray();

        if (string.Equals(environment.EnvironmentName, Environments.Production, StringComparison.Ordinal))
            return liveVariables.Length == 0 ? new() : Live(configuration);

        var test = new StripeSubscriptionOptions
        {
            SecretKey = configuration["STRIPE_SANDBOX_SECRET_KEY"],
            WebhookSecret = configuration["STRIPE_SUBSCRIPTIONS_WEBHOOK_SECRET"],
            FrontendOrigin = configuration["STRIPE_SUBSCRIPTIONS_FRONTEND_ORIGIN"],
            // Live credentials anywhere else mean a mixed environment: stay off.
            SandboxEnvironment = liveVariables.Length == 0 && (environment.IsDevelopment() || environment.IsEnvironment("Testing") ||
                (environment.IsStaging() && configuration["STRIPE_SUBSCRIPTIONS_STAGING_ENABLED"] == "true" &&
                 SubscriptionInvitationOptions.FromConfiguration(configuration, environment.EnvironmentName).StagingReady)),
            PendingVariables = liveVariables
        };
        return test;
    }

    private static StripeSubscriptionOptions Live(IConfiguration configuration)
    {
        var pending = new List<string>();
        void Require(bool condition, string name) { if (!condition) pending.Add(name); }

        var key = configuration["STRIPE_LIVE_SECRET_KEY"];
        var webhook = configuration["STRIPE_LIVE_WEBHOOK_SECRET"];
        var origin = configuration["STRIPE_SUBSCRIPTIONS_FRONTEND_ORIGIN"];
        Require(configuration["STRIPE_SUBSCRIPTIONS_LIVE_ENABLED"] == "true", "STRIPE_SUBSCRIPTIONS_LIVE_ENABLED");
        Require(IsSecretKey(key, "live"), "STRIPE_LIVE_SECRET_KEY");
        Require(IsWebhookSecret(webhook), "STRIPE_LIVE_WEBHOOK_SECRET");
        Require(IsOrigin(origin, allowLocalHttp: false), "STRIPE_SUBSCRIPTIONS_FRONTEND_ORIGIN");
        var localMailbox = bool.TryParse(configuration["SUBSCRIPTION_LOCAL_MAILBOX_ONLY"], out var local) && local;
        Require(!localMailbox, "SUBSCRIPTION_LOCAL_MAILBOX_ONLY");
        if (!localMailbox)
            pending.AddRange(SubscriptionInvitationOptions.FromConfiguration(configuration, Environments.Production).InvalidSmtpVariables());
        Require(IsWritableDirectory(configuration["SUBSCRIPTION_KEY_DIRECTORY"]), "SUBSCRIPTION_KEY_DIRECTORY");
        Require(!string.IsNullOrWhiteSpace(configuration["DATABASE_URL"]), "DATABASE_URL");
        Require(!(bool.TryParse(configuration["USE_INMEMORY_DATABASE"], out var inMemory) && inMemory), "USE_INMEMORY_DATABASE");
        Require(string.IsNullOrEmpty(configuration["STRIPE_SANDBOX_SECRET_KEY"]), "STRIPE_SANDBOX_SECRET_KEY");
        Require(string.IsNullOrEmpty(configuration["STRIPE_SUBSCRIPTIONS_STAGING_ENABLED"]), "STRIPE_SUBSCRIPTIONS_STAGING_ENABLED");

        return pending.Count > 0 ? new() { PendingVariables = pending } : new()
        {
            SecretKey = key, WebhookSecret = webhook, FrontendOrigin = origin, LiveEnvironment = true,
            SalesEnabled = configuration["STRIPE_SUBSCRIPTIONS_SALES_ENABLED"] == "true"
        };
    }

    private static bool IsWritableDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !Directory.Exists(path)) return false;
        try
        {
            using var probe = new FileStream(Path.Combine(path, ".probe-" + Guid.NewGuid().ToString("N")),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

public sealed class StripeSubscriptionGateway(HttpClient client, StripeSubscriptionOptions options) : ISubscriptionGateway
{
    public const string ApiVersion = "2025-03-31.basil";
    private const string ClinicFlow = "healthmanager-saas-clinic-v1";

    // Everything that differs between test and live. Credentials and data never cross.
    private sealed record Account(bool Livemode, string SessionPrefix, string Catalog, string LookupPrefix, string ProductPrefix);
    private static readonly Account TestAccount = new(false, "cs_test_", "healthmanager-saas-test-v1", "hm_saas_test_v1_", "prod_hm_saas_test_");
    private static readonly Account LiveAccount = new(true, "cs_live_", "healthmanager-saas-live-v1", "hm_saas_live_v1_", "prod_hm_saas_live_");
    private Account Current => options.Mode == SubscriptionMode.Live ? LiveAccount : TestAccount;

    public bool Enabled => options.Enabled;
    public SubscriptionMode Mode => options.Mode;
    public bool AcceptsNewContracts => options.AcceptsNewContracts;

    private sealed record PriceDefinition(Account Account, string Plan, string Cycle, int Amount)
    {
        public string LookupKey => $"{Account.LookupPrefix}{Plan}_{Cycle}";
        public string ProductId => $"{Account.ProductPrefix}{Plan}";
        public string Interval => Cycle == "monthly" ? "month" : "year";
    }

    private IEnumerable<PriceDefinition> Prices =>
        SubscriptionCatalog.Prices.Select(price => new PriceDefinition(Current, price.Plan, price.Cycle, price.AmountCents));

    public async Task<string> CreateCheckoutAsync(Guid reference, string adminEmail, string plan, string cycle, int trialDays, DateTimeOffset expiresAt, CancellationToken ct) =>
        (await CreateSessionAsync(reference, Current.Catalog, "customer_email", adminEmail, plan, cycle, trialDays, expiresAt,
            "/institucional?assinatura=sucesso", "/institucional?assinatura=cancelada#planos", $"hm-saas-signup-{reference:D}", ct)).Url;

    public async Task<CheckoutResolution> ResolveStuckCheckoutAsync(string checkoutId, CancellationToken ct)
    {
        EnsureEnabled();
        if (!ValidId(checkoutId, Current.SessionPrefix)) return CheckoutResolution.Unresolved;
        var session = await RequestAsync(HttpMethod.Get, $"checkout/sessions/{checkoutId}", ct);
        if (session.ValueKind == JsonValueKind.Undefined) return CheckoutResolution.Missing;
        if (String(session, "id") != checkoutId || !HasMode(session)) return CheckoutResolution.Unresolved;
        var status = String(session, "status");
        if (status == "expired") return CheckoutResolution.Expired;
        var subscriptionId = String(session, "subscription");
        if (status != "complete" || !ValidId(subscriptionId, "sub_")) return CheckoutResolution.Unresolved;
        var subscription = await RequestAsync(HttpMethod.Get, $"subscriptions/{subscriptionId}", ct);
        return String(subscription, "id") == subscriptionId && HasMode(subscription) &&
            String(subscription, "status") is "canceled" or "incomplete_expired"
            ? CheckoutResolution.Terminated : CheckoutResolution.Unresolved;
    }

    public Task<ClinicCheckoutSession> CreateClinicCheckoutAsync(Guid reference, string? customerId, string? adminEmail, string plan, string cycle, int trialDays, DateTimeOffset expiresAt, CancellationToken ct)
    {
        EnsureEnabled();
        if (customerId is not null && !ValidId(customerId, "cus_")) throw new InvalidOperationException("Cliente Stripe inválido.");
        return CreateSessionAsync(reference, ClinicFlow, customerId is null ? "customer_email" : "customer", customerId ?? adminEmail!, plan, cycle, trialDays, expiresAt,
            "/?checkout=retorno#assinatura", "/#assinatura", $"hm-saas-clinic-checkout-{reference:D}", ct);
    }

    public async Task ExpireCheckoutAsync(string checkoutId, CancellationToken ct)
    {
        EnsureEnabled();
        if (!ValidId(checkoutId, Current.SessionPrefix)) throw new InvalidOperationException("Sessão Stripe inválida.");
        var session = await RequestAsync(HttpMethod.Post, $"checkout/sessions/{checkoutId}/expire", ct, []);
        if (String(session, "id") != checkoutId || !HasMode(session) || String(session, "status") != "expired")
            throw new InvalidOperationException("Sessão Stripe inválida.");
    }

    private async Task<ClinicCheckoutSession> CreateSessionAsync(Guid reference, string flow, string customerField, string customerValue,
        string plan, string cycle, int trialDays, DateTimeOffset expiresAt, string successPath, string cancelPath, string idempotencyKey, CancellationToken ct)
    {
        EnsureEnabled();
        var definition = Prices.SingleOrDefault(candidate => candidate.Plan == plan && candidate.Cycle == cycle)
            ?? throw new InvalidOperationException("Plano ou ciclo inválido.");
        var lookup = await RequestAsync(HttpMethod.Get, $"prices?lookup_keys%5B%5D={definition.LookupKey}&active=true&limit=2", ct);
        if (!TrySingleItem(lookup, out var price) || !ValidPrice(price, definition, requireActive: true))
            throw new InvalidOperationException("O preço não corresponde ao catálogo HealthManager.");

        var form = new Dictionary<string, string>
        {
            ["mode"] = "subscription",
            ["client_reference_id"] = reference.ToString("D"),
            ["expires_at"] = expiresAt.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
            [customerField] = customerValue,
            ["metadata[hm_flow]"] = flow,
            ["metadata[hm_reference]"] = reference.ToString("D"),
            ["line_items[0][price]"] = String(price, "id"),
            ["line_items[0][quantity]"] = "1",
            ["payment_method_types[0]"] = "card",
            ["allow_promotion_codes"] = "false",
            ["automatic_tax[enabled]"] = "false",
            ["success_url"] = ReturnUrl(successPath),
            ["cancel_url"] = ReturnUrl(cancelPath)
        };
        if (trialDays > 0)
        {
            var days = trialDays.ToString(CultureInfo.InvariantCulture);
            form["subscription_data[trial_period_days]"] = days;
            form["subscription_data[trial_settings][end_behavior][missing_payment_method]"] = "cancel";
            form["payment_method_collection"] = "always";
            form["metadata[hm_trial_days]"] = days;
            // No date: a retry with the same idempotency key must send the same text.
            form["custom_text[submit][message]"] = $"Teste gratuito de {days} dias. Ao fim do teste, {SubscriptionCatalog.Money(definition.Amount)} será cobrado neste cartão " +
                $"e renovado a cada {(cycle == "monthly" ? "mês" : "ano")} até o cancelamento. Cancele antes do fim do teste para não pagar.";
        }
        var session = await RequestAsync(HttpMethod.Post, "checkout/sessions", ct, form, idempotencyKey);
        if (!HasMode(session) || !ValidId(String(session, "id"), Current.SessionPrefix))
            throw new InvalidOperationException("Sessão Stripe inválida.");
        return new(String(session, "id"), CheckoutUrl(session));
    }

    // Stripe returns an opaque hosted URL. The session id and mode are separate response fields.
    private string CheckoutUrl(JsonElement session)
    {
        var url = HostedUrl(session, "checkout.stripe.com");
        var otherPrefix = (Current.Livemode ? TestAccount : LiveAccount).SessionPrefix;
        if (new Uri(url).AbsolutePath == "/" || Uri.UnescapeDataString(url).Contains(otherPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("URL de checkout inválida.");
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
            if (!HasMode(webhook)) throw new UnauthorizedAccessException("Evento Stripe fora do modo configurado.");
            var type = String(webhook, "type");
            var data = Property(Property(webhook, "data"), "object");
            string objectId;
            switch (type)
            {
                case "checkout.session.completed":
                case "checkout.session.expired":
                    objectId = String(data, "id");
                    if (!ValidId(objectId, Current.SessionPrefix)) return Task.FromResult<SubscriptionWebhook?>(null);
                    break;
                case "invoice.paid":
                case "invoice.payment_failed":
                    objectId = String(Property(Property(Property(data, "parent"), "subscription_details"), "subscription"));
                    if (objectId.Length == 0) objectId = String(data, "subscription"); // Pre-Basil webhook endpoints.
                    if (!ValidId(objectId, "sub_")) return Task.FromResult<SubscriptionWebhook?>(null);
                    break;
                case "customer.subscription.updated":
                case "customer.subscription.deleted":
                case "customer.subscription.trial_will_end":
                    objectId = String(data, "id");
                    if (!ValidId(objectId, "sub_")) return Task.FromResult<SubscriptionWebhook?>(null);
                    break;
                default:
                    return Task.FromResult<SubscriptionWebhook?>(null);
            }
            return Task.FromResult<SubscriptionWebhook?>(new(type, objectId, Current.Livemode));
        }
        catch (JsonException)
        {
            throw new UnauthorizedAccessException("Evento Stripe inválido.");
        }
    }

    public async Task<SubscriptionCheckout?> GetCheckoutAsync(string checkoutId, CancellationToken ct)
    {
        EnsureEnabled();
        if (!ValidId(checkoutId, Current.SessionPrefix)) return null;
        var session = await RequestAsync(HttpMethod.Get, $"checkout/sessions/{checkoutId}?expand%5B%5D=line_items", ct);
        if (session.ValueKind == JsonValueKind.Undefined || String(session, "id") != checkoutId ||
            !HasMode(session) || String(session, "mode") != "subscription" || String(session, "currency") != "brl" ||
            !Guid.TryParse(String(session, "client_reference_id"), out var reference) || reference == Guid.Empty ||
            Property(session, "payment_link").ValueKind != JsonValueKind.Null ||
            (String(Property(session, "metadata"), "hm_flow") is var flow && flow != Current.Catalog && flow != ClinicFlow) ||
            String(Property(session, "metadata"), "hm_reference") != reference.ToString("D"))
            return null;

        var status = String(session, "status");
        var email = String(Property(session, "customer_details"), "email");
        var customer = String(session, "customer");
        var subscription = String(session, "subscription");
        var paymentStatus = String(session, "payment_status");
        var concluded = status == "complete" && paymentStatus is "paid" or "no_payment_required";
        var trialDays = int.TryParse(String(Property(session, "metadata"), "hm_trial_days"), NumberStyles.None, CultureInfo.InvariantCulture, out var days) &&
            days is >= 1 and <= 30 ? days : 0;
        var checkoutFlow = flow == ClinicFlow ? SubscriptionCheckout.ClinicFlow : SubscriptionCheckout.SignupFlow;
        // A conclusion that does not match the catalogue is reported, never dropped.
        SubscriptionCheckout? Unreadable() => concluded
            ? new(reference, email, false, Current.Livemode, customer, subscription, "", "", checkoutFlow, status, "", Divergent: true, TrialDays: trialDays)
            : null;

        if (!TrySingleItem(Property(session, "line_items"), out var item) || Number(item, "quantity") != 1) return Unreadable();
        var definition = IdentifyPrice(Property(item, "price"));
        var methods = Property(session, "payment_method_types");
        if (definition is null || methods.ValueKind != JsonValueKind.Array || methods.GetArrayLength() != 1 || String(methods[0]) != "card")
            return Unreadable();

        var complete = concluded && email.Length > 0 && ValidId(customer, "cus_") && ValidId(subscription, "sub_");
        var paid = trialDays == 0 && complete && paymentStatus == "paid" &&
            Number(session, "amount_total") == definition.Amount && Number(item, "amount_total") == definition.Amount;
        var trialStarted = trialDays > 0 && complete && Number(session, "amount_total") == 0;
        return new(reference, email.Length == 0 ? String(session, "customer_email") : email, paid, Current.Livemode, customer, subscription, definition.Plan, definition.Cycle,
            checkoutFlow, status, status == "open" ? CheckoutUrl(session) : "", concluded && !paid && !trialStarted, trialDays, trialStarted);
    }

    public async Task<SubscriptionState?> GetSubscriptionAsync(string subscriptionId, CancellationToken ct)
    {
        EnsureEnabled();
        if (!ValidId(subscriptionId, "sub_")) return null;
        var subscription = await RequestAsync(HttpMethod.Get, $"subscriptions/{subscriptionId}", ct);
        if (String(subscription, "id") != subscriptionId || !HasMode(subscription) ||
            !TrySingleItem(Property(subscription, "items"), out var item) || Number(item, "quantity") != 1)
            return null;

        var definition = IdentifyPrice(Property(item, "price"));
        var customer = String(subscription, "customer");
        var status = String(subscription, "status");
        if (definition is null || !ValidId(customer, "cus_") || status.Length == 0) return null;

        var trialStart = Time(subscription, "trial_start");
        var trialEnd = Time(subscription, "trial_end");
        var periodEnd = status == "trialing" && trialEnd is not null ? trialEnd : Time(item, "current_period_end");
        // A cancellation may also be scheduled as a date; up to the period end it means no further charge.
        var cancels = Property(subscription, "cancel_at_period_end").ValueKind == JsonValueKind.True ||
            Time(subscription, "cancel_at") <= periodEnd;
        return new(subscriptionId, customer, status, definition.Plan, definition.Cycle, periodEnd, cancels, Current.Livemode, trialStart, trialEnd);
    }

    private static DateTimeOffset? Time(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var seconds) &&
        seconds >= 0 && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds() ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;

    public async Task<string> CreatePortalAsync(string customerId, CancellationToken ct)
    {
        EnsureEnabled();
        if (!ValidId(customerId, "cus_")) throw new InvalidOperationException("Cliente Stripe inválido.");
        var session = await RequestAsync(HttpMethod.Post, "billing_portal/sessions", ct, new()
        {
            ["customer"] = customerId,
            ["return_url"] = ReturnUrl("/#assinatura")
        });
        if (!HasMode(session) || String(session, "customer") != customerId)
            throw new InvalidOperationException("Sessão Stripe inválida.");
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
            if (!response.IsSuccessStatusCode) throw new HttpRequestException("A API Stripe recusou a operação.");
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new HttpRequestException("Resposta inválida da API Stripe.");
        }
        catch (HttpRequestException)
        {
            throw new HttpRequestException("Falha de comunicação com a API Stripe.");
        }
    }

    private PriceDefinition? IdentifyPrice(JsonElement price) => Prices.SingleOrDefault(definition => ValidPrice(price, definition, requireActive: false));

    private bool HasMode(JsonElement element) =>
        Property(element, "livemode").ValueKind == (Current.Livemode ? JsonValueKind.True : JsonValueKind.False);

    private static bool ValidPrice(JsonElement price, PriceDefinition definition, bool requireActive)
    {
        var recurring = Property(price, "recurring");
        var metadata = Property(price, "metadata");
        return String(price, "object") == "price" && ValidId(String(price, "id"), "price_") &&
            Property(price, "livemode").ValueKind == (definition.Account.Livemode ? JsonValueKind.True : JsonValueKind.False) &&
            (!requireActive || Property(price, "active").ValueKind == JsonValueKind.True) &&
            String(price, "lookup_key") == definition.LookupKey && String(price, "currency") == "brl" && Number(price, "unit_amount") == definition.Amount &&
            String(price, "type") == "recurring" && String(price, "billing_scheme") == "per_unit" && String(price, "product") == definition.ProductId &&
            String(recurring, "interval") == definition.Interval && Number(recurring, "interval_count") == 1 && String(recurring, "usage_type") == "licensed" &&
            String(metadata, "hm_catalog") == definition.Account.Catalog && String(metadata, "hm_plan") == definition.Plan &&
            String(metadata, "hm_cycle") == definition.Cycle && String(metadata, "hm_lookup") == definition.LookupKey;
    }

    private string ReturnUrl(string path) => options.FrontendOrigin!.TrimEnd('/') + path;
    private void EnsureEnabled()
    {
        if (!Enabled) throw new InvalidOperationException("Assinaturas Stripe indisponíveis.");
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
