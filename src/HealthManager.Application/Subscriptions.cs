using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using HealthManager.Domain;

namespace HealthManager.Application;

public interface ISubscriptionGateway
{
    bool Enabled { get; }
    SubscriptionMode Mode => Enabled ? SubscriptionMode.Test : SubscriptionMode.Off;
    bool AcceptsNewContracts => Enabled;
    Task<CheckoutResolution> ResolveStuckCheckoutAsync(string checkoutId, CancellationToken ct) => Task.FromResult(CheckoutResolution.Unresolved);
    Task<CheckoutSession> CreateCheckoutAsync(Guid reference, string adminEmail, string plan, string cycle, int trialDays, DateTimeOffset expiresAt, CancellationToken ct);
    Task<SubscriptionWebhook?> ParseWebhookAsync(string body, string signature, CancellationToken ct);
    Task<SubscriptionCheckout?> GetCheckoutAsync(string checkoutId, CancellationToken ct);
    Task<SubscriptionState?> GetSubscriptionAsync(string subscriptionId, CancellationToken ct);
    Task<string> CreatePortalAsync(string customerId, CancellationToken ct);
    Task<CheckoutSession> CreateClinicCheckoutAsync(Guid reference, string? customerId, string? adminEmail, string plan, string cycle, int trialDays, DateTimeOffset expiresAt, CancellationToken ct);
    Task ExpireCheckoutAsync(string checkoutId, CancellationToken ct);
}

public interface ISubscriptionInvitationSender
{
    bool AllowsRecipient(string email) => true;
    Task SendAsync(string recipient, string plan, string cycle, string token, DateTimeOffset expiresAt, InvitationTrial? trial, CancellationToken ct);
}

public interface ISubscriptionInvitationTokens
{
    string Protect(Guid signupId, Guid invitationVersion, DateTimeOffset expiresAt);
    SubscriptionInvitation? Unprotect(string token);
}

public record SubscriptionInvitation(Guid SignupId, Guid Version, DateTimeOffset ExpiresAt);
/// <summary>A card trial still running: when it ends, what is charged then and whether it was canceled.</summary>
public record InvitationTrial(DateTimeOffset EndsAt, int AmountCents, bool Cancels);
public record SubscriptionWebhook(string Type, string ObjectId, bool Livemode);
public record SubscriptionCheckout(Guid Reference, string Email, bool Paid, bool Livemode, string CustomerId, string SubscriptionId, string Plan, string Cycle,
    string Flow = SubscriptionCheckout.SignupFlow, string State = "", string Url = "", bool Divergent = false,
    int TrialDays = 0, bool TrialStarted = false)
{
    // Paid means money received. A started trial confirms the contract without any.
    public bool Confirmed => Paid || TrialStarted;
    // Divergent: the provider reports a conclusion that does not match what this application sells.
    public const string SignupFlow = "signup";
    public const string ClinicFlow = "clinic";
}
public record CheckoutSession(string Id, string Url);
public sealed class SubscriptionConflictException(string message) : Exception(message);
public record SubscriptionState(string SubscriptionId, string CustomerId, string Status, string Plan, string Cycle, DateTimeOffset? CurrentPeriodEnd, bool CancelAtPeriodEnd, bool Livemode,
    DateTimeOffset? TrialStart = null, DateTimeOffset? TrialEnd = null);
public sealed class SubscriptionTrialChangedException(int trialDays)
    : Exception("As condições desta contratação mudaram. Confira o valor cobrado hoje antes de continuar.")
{
    public int TrialDays { get; } = trialDays;
}

public sealed record SubscriptionSignupRequest(
    [Required, EmailAddress, MaxLength(254)] string AdminEmail,
    [Required, RegularExpression("^(essencial|profissional|clinica)$")] string Plan,
    [Required, RegularExpression("^(monthly|annual)$")] string Cycle,
    Guid? AttemptId = null,
    int? ExpectedAmountCents = null,
    int? ExpectedTrialDays = null);
public sealed record SubscriptionCompleteRequest(
    [Required, MaxLength(4096)] string Token,
    [Required, MaxLength(200)] string ClinicName,
    [Required, MaxLength(200)] string AdminName,
    [Required, MinLength(8), MaxLength(72)] string AdminPassword);
public sealed record SubscriptionResendRequest([Required, EmailAddress, MaxLength(254)] string AdminEmail);
public sealed record SubscriptionAvailabilityResponse(bool Enabled, bool RegistrationByEmail = true,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TrialDays = null);
public sealed record SubscriptionSignupResponse(string CheckoutUrl);
public sealed record SubscriptionPortalResponse(string Url);
public sealed record SubscriptionCheckoutRequest(
    [Required, RegularExpression("^(essencial|profissional|clinica)$")] string Plan,
    [Required, RegularExpression("^(monthly|annual)$")] string Cycle,
    int? ExpectedAmountCents = null,
    int? ExpectedTrialDays = null);
public sealed record SubscriptionCheckoutResponse(string CheckoutUrl);
public sealed record CurrentSubscriptionResponse(string Status, string? Plan, string? Cycle, DateTimeOffset? CurrentPeriodEnd, bool CancelAtPeriodEnd, bool PortalAvailable,
    bool CheckoutAvailable = false, bool CheckoutPending = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TrialDays = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? StripeTrial = null);

public sealed class SubscriptionService(
    IApplicationDbContext db,
    IPasswordHasher hasher,
    ISubscriptionGateway gateway,
    ISubscriptionInvitationTokens tokens,
    ISubscriptionInvitationSender sender,
    ILogger<SubscriptionService> logger)
{
    public bool Enabled => gateway.Enabled;
    public SubscriptionMode Mode => gateway.Mode;
    public bool AcceptsNewContracts => gateway.AcceptsNewContracts;
    private bool Live => gateway.Mode == SubscriptionMode.Live;

    // Fixed ids so alerts can be built on them. Messages carry local ids only.
    private static readonly EventId PaidUnlinked = new(4701, "SubscriptionPaidUnlinked");
    private static readonly EventId StuckCheckout = new(4702, "SubscriptionCheckoutStuck");
    private static readonly EventId LostCheckout = new(4703, "SubscriptionCheckoutLost");
    private const string PriceChanged = "O valor do plano foi atualizado. Recarregue a página.";
    private const string TrialUnconfirmed = "Confirme as condições do teste gratuito. Recarregue a página.";

    public async Task<SubscriptionSignupResponse> SignupAsync(SubscriptionSignupRequest request, CancellationToken ct)
    {
        RequireAccepting();
        if (!AmountAccepted(request.Plan, request.Cycle, request.ExpectedAmountCents))
            throw new InvalidOperationException(PriceChanged);
        if (Live && request.ExpectedTrialDays is null) throw new InvalidOperationException(TrialUnconfirmed);
        await CleanupExpiredAsync(ct);
        var email = NormalizeEmail(request.AdminEmail);
        if (!sender.AllowsRecipient(email))
            throw new InvalidOperationException("A homologação aceita somente o endereço de teste autorizado.");
        var attemptDigest = request.AttemptId is { } attempt && attempt != Guid.Empty
            ? Convert.ToHexString(SHA256.HashData(attempt.ToByteArray())) : null;
        if (await UserExistsAsync(email, ct))
            throw new InvalidOperationException("Já existe um cadastro para este e-mail.");
        var pending = await db.PendingSubscriptionSignups.SingleOrDefaultAsync(x => x.AdminEmail == email && x.ClosedAt == null, ct);
        if (pending is not null)
        {
            if (pending.PaidAt.HasValue)
                throw new InvalidOperationException("Já existe uma contratação confirmada para este e-mail. Verifique sua caixa de entrada ou solicite o reenvio do convite.");
            if (attemptDigest is not null && pending.ResumeAttemptDigest == attemptDigest &&
                pending.Plan == request.Plan && pending.Cycle == request.Cycle)
                return await StartCheckoutAsync(pending, await ExpectedSignupTrialAsync(email, request.ExpectedTrialDays, ct), ct);
            throw new InvalidOperationException("Existe uma sessão de pagamento pendente para este e-mail. Conclua o pagamento na janela original ou aguarde a expiração da sessão.");
        }

        var trialDays = await ExpectedSignupTrialAsync(email, request.ExpectedTrialDays, ct);
        var signup = new PendingSubscriptionSignup
        {
            AdminEmail = email, Plan = request.Plan, Cycle = request.Cycle, ResumeAttemptDigest = attemptDigest,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(24)
        };
        db.PendingSubscriptionSignups.Add(signup);
        await db.SaveChangesAsync(ct);
        return await StartCheckoutAsync(signup, trialDays, ct);
    }

    private async Task<int> ExpectedSignupTrialAsync(string email, int? expected, CancellationToken ct) =>
        RequireExpectedTrial(expected, await SignupTrialDaysAsync(email, ct));

    private static int RequireExpectedTrial(int? expected, int applied) =>
        expected is null || expected == applied ? applied : throw new SubscriptionTrialChangedException(applied);

    // Entitled: no contract was ever confirmed for this e-mail in the enabled mode.
    private async Task<int> SignupTrialDaysAsync(string email, CancellationToken ct)
    {
        var confirmed = db.PendingSubscriptionSignups.IgnoreQueryFilters().Where(x => x.AdminEmail == email && x.PaidAt != null);
        confirmed = Live
            ? confirmed.Where(x => x.StripeCheckoutSessionId != null && x.StripeCheckoutSessionId.StartsWith("cs_live_"))
            : confirmed.Where(x => x.StripeCheckoutSessionId == null || !x.StripeCheckoutSessionId.StartsWith("cs_live_"));
        return await confirmed.AnyAsync(ct) ? 0 : SubscriptionCatalog.TrialDays;
    }

    // Entitled: still on the local test, never linked to a Stripe subscription by checkout, and an entitled e-mail.
    private async Task<int> ClinicTrialDaysAsync(ClinicSubscription row, string email, CancellationToken ct)
    {
        if (!IsLocalTrial(row)) return 0;
        var sessions = await db.ClinicSubscriptionCheckouts.IgnoreQueryFilters()
            .Where(x => x.ClinicId == row.ClinicId && x.StripeSubscriptionId != null)
            .Select(x => x.StripeCheckoutSessionId).ToListAsync(ct);
        return sessions.Any(SessionOfMode) ? 0 : await SignupTrialDaysAsync(email, ct);
    }

    private async Task<SubscriptionSignupResponse> StartCheckoutAsync(PendingSubscriptionSignup signup, int trialDays, CancellationToken ct)
    {
        var checkoutExpiry = signup.CreatedAt.AddHours(2);
        if (checkoutExpiry <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException("A sessão de pagamento venceu. Aguarde a confirmação de expiração pelo Stripe para iniciar um novo cadastro (até 24 horas após a tentativa original).");
        var session = await CallProviderAsync(() => gateway.CreateCheckoutAsync(signup.Id, signup.AdminEmail, signup.Plan, signup.Cycle, trialDays, checkoutExpiry, ct),
            "Não foi possível iniciar o pagamento.", ct);
        // Stored before the URL is returned, so a payment whose webhook is lost can still be found.
        // The revision stays: a parallel retry of the same attempt stores the same session.
        signup.StripeCheckoutSessionId = session.Id;
        await db.SaveChangesAsync(ct);
        return new SubscriptionSignupResponse(session.Url);
    }

    public async Task HandleWebhookAsync(string body, string signature, CancellationToken ct)
    {
        RequireEnabled();
        SubscriptionWebhook? webhook;
        try { webhook = await gateway.ParseWebhookAsync(body, signature, ct); }
        catch (UnauthorizedAccessException)
        {
            logger.LogWarning("Subscription webhook rejected: invalid signature, mode or content.");
            throw;
        }
        if (webhook is null) return;
        if (webhook.Livemode != Live)
        {
            logger.LogWarning("Subscription webhook rejected: the event mode differs from the enabled mode.");
            throw new UnauthorizedAccessException("Evento Stripe fora do ambiente configurado.");
        }
        switch (webhook.Type)
        {
            case "checkout.session.completed":
                var completed = await gateway.GetCheckoutAsync(webhook.ObjectId, ct);
                if (completed is null && Live)
                    logger.LogWarning("A completed checkout session could not be validated and was not processed.");
                if (completed is { Divergent: true })
                    await RecordDivergentPaymentAsync(completed, ct);
                else if (completed?.Flow == SubscriptionCheckout.ClinicFlow)
                    await RecordClinicPaymentAsync(webhook.ObjectId, completed, ct);
                else
                    await RecordPaymentAsync(webhook.ObjectId, completed, ct);
                break;
            case "checkout.session.expired":
                await ExpireCheckoutAsync(webhook.ObjectId, ct);
                break;
            case "invoice.paid":
            case "invoice.payment_failed":
            case "customer.subscription.updated":
            case "customer.subscription.deleted":
                await ReconcileAsync(webhook.ObjectId, ct);
                if (Live && webhook.Type == "invoice.paid") await ReportUnlinkedRenewalAsync(webhook.ObjectId, ct);
                break;
            case "customer.subscription.trial_will_end":
                if (await ReconcileAsync(webhook.ObjectId, ct) is { } ending)
                    await QueueTrialReminderAsync(ending, ct);
                break;
        }
    }

    private async Task RecordPaymentAsync(string checkoutId, SubscriptionCheckout? checkout, CancellationToken ct)
    {
        if (checkout is null || checkout.Livemode != Live) return;
        if (!checkout.Confirmed || string.IsNullOrEmpty(checkout.SubscriptionId) || string.IsNullOrEmpty(checkout.CustomerId))
        {
            if (checkout.State == "complete")
                logger.LogError(StuckCheckout, "Signup checkout {SignupId} is complete without a confirmed contract.", checkout.Reference);
            return;
        }

        var signup = await db.PendingSubscriptionSignups.SingleOrDefaultAsync(x => x.Id == checkout.Reference, ct);
        if (signup is null || signup.AdminEmail != NormalizeEmail(checkout.Email) || signup.Plan != checkout.Plan || signup.Cycle != checkout.Cycle)
        {
            await RecordUnlinkedSignupAsync(checkout.Reference, signup, ct);
            return;
        }
        if (signup.ConsumedAt.HasValue || signup.PaidAt.HasValue)
        {
            if (signup.StripeSubscriptionId is null || signup.StripeSubscriptionId == checkout.SubscriptionId &&
                signup.StripeCustomerId == checkout.CustomerId && signup.StripeCheckoutSessionId == checkoutId)
                await ReconcileAsync(checkout.SubscriptionId, ct);
            else
                await RecordUnlinkedSignupAsync(signup.Id, signup, ct);
            return;
        }

        var state = await gateway.GetSubscriptionAsync(checkout.SubscriptionId, ct);
        if (state is null)
        {
            logger.LogError(PaidUnlinked, "Confirmed signup {SignupId} has an unconfirmed subscription; the delivery will be retried.", signup.Id);
            throw new HttpRequestException("Não foi possível confirmar o estado da assinatura.");
        }
        if (!MatchesState(signup, state, checkout.CustomerId, checkout.SubscriptionId) || !TrialCoherent(checkout, state))
        {
            await RecordUnlinkedSignupAsync(signup.Id, signup, ct);
            return;
        }
        var now = DateTimeOffset.UtcNow;
        var conflict = false;
        if (signup.ClosedAt.HasValue)
        {
            // Paid after the local 24h deadline: honor it unless the e-mail has already moved on.
            conflict = await db.PendingSubscriptionSignups.AnyAsync(x => x.Id != signup.Id && x.AdminEmail == signup.AdminEmail && x.ClosedAt == null, ct) ||
                await UserExistsAsync(signup.AdminEmail, ct);
            if (!conflict)
            {
                signup.ClosedAt = null;
                AuditSignup("subscription.signup.reopened", signup.Id, signup);
            }
        }
        signup.StripeCheckoutSessionId = checkoutId;
        signup.StripeSubscriptionId = state.SubscriptionId;
        signup.StripeCustomerId = state.CustomerId;
        signup.StripeStatus = state.Status;
        signup.PaidAt = now;
        signup.ResumeAttemptDigest = null;
        if (conflict)
        {
            AuditSignup("subscription.signup.unlinked", signup.Id, signup);
            signup.Revision = Guid.NewGuid();
            await db.SaveChangesAsync(ct);
            logger.LogError(PaidUnlinked, "Confirmed signup {SignupId} was closed and its e-mail is taken; manual review required.", signup.Id);
            return;
        }
        AuditSignup(checkout.TrialStarted ? "subscription.signup.trial_started" : "subscription.signup.paid", signup.Id, signup);
        if (IsTerminal(state.Status))
            CloseSignup(signup, now);
        else if (CanOnboard(state.Status))
            QueueInitialInvitation(signup, now);
        signup.Revision = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        await ReconcileAsync(state.SubscriptionId, ct);
    }

    public async Task CompleteAsync(SubscriptionCompleteRequest request, CancellationToken ct)
    {
        RequireEnabled();
        if (string.IsNullOrWhiteSpace(request.ClinicName) || string.IsNullOrWhiteSpace(request.AdminName) ||
            string.IsNullOrWhiteSpace(request.AdminPassword) || Encoding.UTF8.GetByteCount(request.AdminPassword) > 72)
            throw new InvalidOperationException("Dados de cadastro inválidos.");

        var invitation = tokens.Unprotect(request.Token);
        var now = DateTimeOffset.UtcNow;
        if (invitation is null || invitation.ExpiresAt <= now)
            throw InvalidInvitation();
        var signup = await db.PendingSubscriptionSignups.SingleOrDefaultAsync(x => x.Id == invitation.SignupId, ct);
        if (signup is null || !SessionOfMode(signup.StripeCheckoutSessionId) || !sender.AllowsRecipient(signup.AdminEmail) || signup.ClosedAt.HasValue || signup.ConsumedAt.HasValue || !signup.PaidAt.HasValue ||
            signup.InvitationVersion != invitation.Version || !signup.InvitationExpiresAt.HasValue || signup.InvitationExpiresAt <= now ||
            string.IsNullOrWhiteSpace(signup.StripeSubscriptionId) || string.IsNullOrWhiteSpace(signup.StripeCustomerId) ||
            string.IsNullOrWhiteSpace(signup.StripeCheckoutSessionId))
            throw InvalidInvitation();

        var state = await gateway.GetSubscriptionAsync(signup.StripeSubscriptionId, ct);
        if (state is null || !MatchesState(signup, state, signup.StripeCustomerId, signup.StripeSubscriptionId) || !CanOnboard(state.Status))
            throw new InvalidOperationException("A assinatura não está ativa. Regularize o pagamento antes de concluir o cadastro.");
        if (await UserExistsAsync(signup.AdminEmail, ct))
            throw new InvalidOperationException("Não foi possível concluir este cadastro. Entre em contato com o suporte.");

        var clinic = new Clinic { Name = request.ClinicName.Trim(), Slug = "clinica-" + Guid.NewGuid().ToString("N"), Email = signup.AdminEmail };
        var admin = new User { Name = request.AdminName.Trim(), Email = signup.AdminEmail, PasswordHash = hasher.Hash(request.AdminPassword), Role = UserRole.Admin, ClinicId = clinic.Id, Clinic = clinic };
        var subscription = new ClinicSubscription { ClinicId = clinic.Id, StripeCustomerId = state.CustomerId, StripeSubscriptionId = state.SubscriptionId };
        ApplyState(subscription, state);
        var consumedAt = DateTimeOffset.UtcNow;
        if (signup.InvitationExpiresAt <= consumedAt || invitation.ExpiresAt <= consumedAt)
            throw InvalidInvitation();
        signup.ConsumedAt = consumedAt;
        CloseSignup(signup, consumedAt);
        db.Clinics.Add(clinic);
        db.Users.Add(admin);
        db.ClinicSubscriptions.Add(subscription);
        await db.SaveChangesAsync(ct);
    }

    public async Task ResendAsync(SubscriptionResendRequest request, CancellationToken ct)
    {
        RequireEnabled();
        var now = DateTimeOffset.UtcNow;
        var email = NormalizeEmail(request.AdminEmail);
        if (!sender.AllowsRecipient(email)) return;
        var signup = await db.PendingSubscriptionSignups.SingleOrDefaultAsync(x => x.AdminEmail == email && x.ClosedAt == null && x.PaidAt != null, ct);
        if (signup is null || !SessionOfMode(signup.StripeCheckoutSessionId) || !CanOnboard(signup.StripeStatus) || signup.InvitationLeaseUntil > now ||
            signup.InvitationLastRequestedAt > now.AddMinutes(-5)) return;
        signup.InvitationLastRequestedAt = now;
        signup.InvitationNextAttemptAt = now;
        signup.Revision = Guid.NewGuid();
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { /* Another request already queued or claimed the invitation. */ }
    }

    // The queue persists independently of the request so webhook success does not depend on mail delivery.
    public async Task<bool> DeliverNextInvitationAsync(CancellationToken ct)
    {
        if (!Enabled) return false;
        var now = DateTimeOffset.UtcNow;
        var queue = db.PendingSubscriptionSignups.Where(x => x.ClosedAt == null && x.PaidAt != null &&
                (x.StripeStatus == "trialing" || x.StripeStatus == "active" || x.StripeStatus == "past_due") &&
                x.InvitationNextAttemptAt <= now && (x.InvitationLeaseUntil == null || x.InvitationLeaseUntil <= now));
        queue = Live
            ? queue.Where(x => x.StripeCheckoutSessionId != null && x.StripeCheckoutSessionId.StartsWith("cs_live_"))
            : queue.Where(x => x.StripeCheckoutSessionId == null || !x.StripeCheckoutSessionId.StartsWith("cs_live_"));
        var signup = await queue
            .OrderBy(x => x.InvitationNextAttemptAt).FirstOrDefaultAsync(ct);
        if (signup is null) return false;
        if (!signup.InvitationVersion.HasValue || !signup.InvitationExpiresAt.HasValue || signup.InvitationExpiresAt <= now)
        {
            signup.InvitationVersion = Guid.NewGuid();
            signup.InvitationExpiresAt = now.AddHours(24);
        }

        signup.InvitationLeaseUntil = now.AddMinutes(5);
        signup.InvitationAttempts++;
        signup.Revision = Guid.NewGuid();
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return true; }

        var sent = false;
        try
        {
            var expiry = signup.InvitationExpiresAt.Value;
            var token = tokens.Protect(signup.Id, signup.InvitationVersion.Value, expiry);
            var trial = signup.StripeStatus == "trialing" ? await ReadInvitationTrialAsync(signup, ct) : null;
            await sender.SendAsync(signup.AdminEmail, signup.Plan, signup.Cycle, token, expiry, trial, ct);
            sent = true;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Subscription invitation delivery failed; a retry will be scheduled.");
        }
        var completed = DateTimeOffset.UtcNow;
        if (sent)
        {
            signup.InvitationSentAt = completed;
            signup.InvitationNextAttemptAt = null;
        }
        else
        {
            var delaySeconds = Math.Min(1800, 15 * Math.Pow(2, Math.Min(signup.InvitationAttempts - 1, 7)));
            signup.InvitationNextAttemptAt = completed.AddSeconds(delaySeconds);
        }
        signup.InvitationLeaseUntil = null;
        signup.Revision = Guid.NewGuid();
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { /* A lifecycle event or completion changed this signup; the lease remains recoverable. */ }
        return true;
    }

    // The end date and a cancellation are only known by the provider. A failure retries like a delivery failure.
    private async Task<InvitationTrial?> ReadInvitationTrialAsync(PendingSubscriptionSignup signup, CancellationToken ct)
    {
        var state = await gateway.GetSubscriptionAsync(signup.StripeSubscriptionId!, ct);
        if (state is null || state.Livemode != Live || state.SubscriptionId != signup.StripeSubscriptionId || state.CustomerId != signup.StripeCustomerId ||
            !CanOnboard(state.Status))
            throw new HttpRequestException("Não foi possível confirmar o teste da assinatura.");
        if (state.Status != "trialing") return null;
        return new(state.TrialEnd ?? throw new HttpRequestException("Não foi possível confirmar o fim do teste."),
            SubscriptionCatalog.AmountCents(state.Plan, state.Cycle) ?? throw new HttpRequestException("Não foi possível confirmar o valor do plano."),
            state.CancelAtPeriodEnd);
    }

    // Idempotent: once queued, or sent within four days of the end, a repeated event changes nothing.
    private async Task QueueTrialReminderAsync(SubscriptionState state, CancellationToken ct)
    {
        if (state.Status != "trialing" || state.CancelAtPeriodEnd || state.TrialEnd is not { } end) return;
        var pending = await db.PendingSubscriptionSignups.SingleOrDefaultAsync(x => x.StripeSubscriptionId == state.SubscriptionId && x.ClosedAt == null, ct);
        if (pending is null || !SessionOfMode(pending.StripeCheckoutSessionId) || pending.StripeStatus != "trialing" ||
            pending.InvitationNextAttemptAt is not null || !(pending.InvitationSentAt < end.AddDays(-4))) return;
        QueueInitialInvitation(pending, DateTimeOffset.UtcNow);
        pending.Revision = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Recovers a lost webhook at the end of a trial: without it the access would stay free.</summary>
    public async Task ReconcileEndedTrialsAsync(CancellationToken ct)
    {
        if (!Enabled) return;
        const int batch = 25;
        var now = DateTimeOffset.UtcNow;
        var periodCutoff = now.AddHours(-2);
        var signupCutoff = now.AddDays(-SubscriptionCatalog.TrialDays).AddHours(-2);
        var links = await StripeSubscriptions().AsNoTracking()
            .Where(x => x.DeletedAt == null && x.Status == "trialing" && x.CurrentPeriodEnd < periodCutoff)
            .OrderBy(x => x.UpdatedAt).Select(x => new { Id = x.StripeSubscriptionId, x.UpdatedAt }).Take(batch).ToListAsync(ct);
        var signups = db.PendingSubscriptionSignups.AsNoTracking()
            .Where(x => x.ClosedAt == null && x.StripeStatus == "trialing" && x.PaidAt < signupCutoff && x.StripeSubscriptionId != null);
        signups = Live
            ? signups.Where(x => x.StripeCheckoutSessionId != null && x.StripeCheckoutSessionId.StartsWith("cs_live_"))
            : signups.Where(x => x.StripeCheckoutSessionId == null || !x.StripeCheckoutSessionId.StartsWith("cs_live_"));
        var pending = await signups.OrderBy(x => x.UpdatedAt).Select(x => new { Id = x.StripeSubscriptionId!, x.UpdatedAt }).Take(batch).ToListAsync(ct);

        foreach (var id in links.Concat(pending).OrderBy(x => x.UpdatedAt).Select(x => x.Id).Distinct().Take(batch))
        {
            try { await ReconcileAsync(id, ct); }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("An ended trial could not be reconciled; it will be retried.");
            }
            try { await MoveToEndOfQueueAsync(id, ct); }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("An ended trial could not be requeued.");
            }
        }
    }

    /// <summary>Recovers a lost checkout webhook: without it a buyer would be charged and never invited.</summary>
    public async Task RecoverSignupsAsync(CancellationToken ct)
    {
        if (!Enabled) return;
        const int batch = 25;
        var now = DateTimeOffset.UtcNow;
        var newest = now.AddMinutes(-10);
        var oldest = now.AddDays(-7);
        // Closed rows count: the 24h deadline may have passed while the webhooks were failing.
        var signups = db.PendingSubscriptionSignups.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.DeletedAt == null && x.PaidAt == null && x.ConsumedAt == null && x.StripeSubscriptionId == null &&
                x.StripeCheckoutSessionId != null && x.CreatedAt < newest && x.CreatedAt > oldest &&
                !db.AuditLogs.Any(a => a.Action == "subscription.signup.unlinked" && a.EntityId == x.Id));
        signups = Live
            ? signups.Where(x => x.StripeCheckoutSessionId!.StartsWith("cs_live_"))
            : signups.Where(x => !x.StripeCheckoutSessionId!.StartsWith("cs_live_"));
        var pending = await signups.OrderBy(x => x.UpdatedAt).Select(x => new { x.Id, SessionId = x.StripeCheckoutSessionId! }).Take(batch).ToListAsync(ct);

        foreach (var item in pending)
        {
            try { await RecoverSignupAsync(item.Id, item.SessionId, ct); }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Signup {SignupId} could not be checked at the provider; it will be retried.", item.Id);
            }
            try
            {
                (db as DbContext)?.ChangeTracker.Clear();
                if (await db.PendingSubscriptionSignups.AsTracking().SingleOrDefaultAsync(x => x.Id == item.Id, ct) is { } row)
                    row.UpdatedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Signup {SignupId} could not be requeued.", item.Id);
            }
            (db as DbContext)?.ChangeTracker.Clear();
        }
    }

    private async Task RecoverSignupAsync(Guid signupId, string sessionId, CancellationToken ct)
    {
        var session = await gateway.GetCheckoutAsync(sessionId, ct);
        if (session is null || session.Livemode != Live || session.Flow != SubscriptionCheckout.SignupFlow || session.Reference != signupId)
        {
            logger.LogWarning("The checkout session of signup {SignupId} was not found or is not valid.", signupId);
            return;
        }
        if (session.Divergent)
        {
            await RecordDivergentPaymentAsync(session, ct);
            return;
        }
        if (session.State == "expired" && !session.Confirmed)
        {
            var signup = await db.PendingSubscriptionSignups.AsTracking().SingleAsync(x => x.Id == signupId, ct);
            if (signup.PaidAt.HasValue) return;
            if (signup.ClosedAt is null) CloseSignup(signup, DateTimeOffset.UtcNow);
            signup.StripeCheckoutSessionId = null;
            signup.Revision = Guid.NewGuid();
            await db.SaveChangesAsync(ct);
            return;
        }
        if (session.Confirmed)
            logger.LogWarning("Signup {SignupId} was confirmed at the provider without a processed webhook; check the deliveries.", signupId);
        await RecordPaymentAsync(sessionId, session, ct);
    }

    // updatedAt is the queue position. Whatever a failed item left tracked is dropped first.
    private async Task MoveToEndOfQueueAsync(string subscriptionId, CancellationToken ct)
    {
        (db as DbContext)?.ChangeTracker.Clear();
        var now = DateTimeOffset.UtcNow;
        foreach (var row in await StripeSubscriptions().AsTracking().Where(x => x.StripeSubscriptionId == subscriptionId).ToListAsync(ct))
            row.UpdatedAt = now;
        foreach (var row in await db.PendingSubscriptionSignups.AsTracking().Where(x => x.StripeSubscriptionId == subscriptionId).ToListAsync(ct))
            row.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        (db as DbContext)?.ChangeTracker.Clear();
    }

    private async Task ExpireCheckoutAsync(string checkoutId, CancellationToken ct)
    {
        var checkout = await gateway.GetCheckoutAsync(checkoutId, ct);
        if (checkout is null || checkout.Livemode != Live || checkout.Confirmed || checkout.Divergent) return;
        if (checkout.Flow == SubscriptionCheckout.ClinicFlow)
        {
            var clinicCheckout = await db.ClinicSubscriptionCheckouts.IgnoreQueryFilters().AsTracking()
                .SingleOrDefaultAsync(x => x.Id == checkout.Reference && x.DeletedAt == null && x.ClosedAt == null, ct);
            if (checkout.State == "expired" && clinicCheckout?.StripeCheckoutSessionId == checkoutId)
                await CloseCheckoutAsync(clinicCheckout, ct);
            return;
        }
        var signup = await db.PendingSubscriptionSignups.SingleOrDefaultAsync(x => x.Id == checkout.Reference, ct);
        if (signup is null || signup.ClosedAt.HasValue || signup.PaidAt.HasValue ||
            signup.AdminEmail != NormalizeEmail(checkout.Email) || signup.Plan != checkout.Plan || signup.Cycle != checkout.Cycle) return;
        CloseSignup(signup, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(ct);
    }

    private async Task<SubscriptionState?> ReconcileAsync(string subscriptionId, CancellationToken ct)
    {
        var pending = await db.PendingSubscriptionSignups.SingleOrDefaultAsync(x => x.StripeSubscriptionId == subscriptionId && x.ClosedAt == null, ct);
        var subscription = await StripeSubscriptions().SingleOrDefaultAsync(x => x.StripeSubscriptionId == subscriptionId && x.DeletedAt == null, ct);
        if (pending is not null && !SessionOfMode(pending.StripeCheckoutSessionId)) pending = null;
        if (pending is null && subscription is null) return null;
        var state = await gateway.GetSubscriptionAsync(subscriptionId, ct);
        if (state is null)
            throw new HttpRequestException("Não foi possível consultar a assinatura.");
        if (state.Livemode != Live || state.SubscriptionId != subscriptionId) return null;
        if (pending is not null && pending.StripeCustomerId == state.CustomerId && pending.StripeStatus != state.Status)
        {
            pending.StripeStatus = state.Status;
            if (IsTerminal(state.Status))
                CloseSignup(pending, DateTimeOffset.UtcNow);
            else if (CanOnboard(state.Status) && pending.InvitationSentAt == null && pending.InvitationNextAttemptAt == null)
                QueueInitialInvitation(pending, DateTimeOffset.UtcNow);
            pending.Revision = Guid.NewGuid();
        }
        if (subscription is not null && subscription.StripeCustomerId == state.CustomerId)
            ApplyState(subscription, state);
        await db.SaveChangesAsync(ct);
        return state;
    }

    public async Task<SubscriptionCheckoutResponse> CheckoutAsync(Guid clinicId, Guid userId, SubscriptionCheckoutRequest request, CancellationToken ct)
    {
        RequireAccepting();
        if (!AmountAccepted(request.Plan, request.Cycle, request.ExpectedAmountCents))
            throw request.ExpectedAmountCents is null ? new InvalidOperationException(PriceChanged) : new SubscriptionConflictException(PriceChanged);
        if (Live && request.ExpectedTrialDays is null) throw new InvalidOperationException(TrialUnconfirmed);
        var email = await ClinicAdminEmailAsync(clinicId, userId, ct) ?? throw new ForbiddenAccessException("Clínica ou usuário indisponível.");
        if (!sender.AllowsRecipient(email))
            throw new InvalidOperationException("A homologação aceita somente o endereço de teste autorizado.");
        var subscription = await ClinicRow(clinicId).AsNoTracking().SingleOrDefaultAsync(ct);
        if (subscription is null || !CanContract(subscription))
            throw new SubscriptionConflictException("A clínica não pode contratar um novo plano no estado atual da assinatura.");
        var trialDays = RequireExpectedTrial(request.ExpectedTrialDays, await ClinicTrialDaysAsync(subscription, email, ct));

        var open = await db.ClinicSubscriptionCheckouts.IgnoreQueryFilters().AsTracking()
            .SingleOrDefaultAsync(x => x.ClinicId == clinicId && x.DeletedAt == null && x.ClosedAt == null, ct);
        if (open is not null)
        {
            if (open.StripeCheckoutSessionId is null)
            {
                // The URL is only returned after the session id is stored, so an abandoned attempt can be closed.
                if (open.CreatedAt > DateTimeOffset.UtcNow.AddMinutes(-2))
                    throw new SubscriptionConflictException("Já existe uma contratação em andamento. Tente novamente em instantes.");
            }
            else if (!SessionOfMode(open.StripeCheckoutSessionId))
            {
                // A test session found by live holds no money. The opposite is never discarded.
                if (!Live) throw new SubscriptionConflictException(PaymentInConfirmation);
            }
            else
            {
                var session = await ReadClinicCheckoutAsync(open, ct);
                if (session is null)
                {
                    var resolution = await ReleaseStuckCheckoutAsync(open, ct);
                    if (resolution == CheckoutResolution.Missing) throw new HttpRequestException(CheckoutFailure);
                    if (resolution == CheckoutResolution.Unresolved) RejectStuck(open.Id);
                }
                else
                {
                    if (session.Confirmed) await ActivatePaidSessionAndRejectAsync(open.StripeCheckoutSessionId, session, ct);
                    if (session.State == "open")
                    {
                        if (open.Plan == request.Plan && open.Cycle == request.Cycle && open.ReplacesSubscriptionId == subscription.StripeSubscriptionId &&
                            session.TrialDays == trialDays)
                            return session.Url.Length > 0 ? new(session.Url) : throw new HttpRequestException(CheckoutFailure);
                        await ExpireOpenSessionAsync(open, ct);
                    }
                    else if (session.State != "expired")
                    {
                        if (session.Divergent) await RecordDivergentPaymentAsync(session, ct);
                        // A complete session is only released by a terminal subscription.
                        if (await ReleaseStuckCheckoutAsync(open, ct) != CheckoutResolution.Terminated) RejectStuck(open.Id);
                    }
                }
            }
            if (open.ClosedAt is null) await CloseCheckoutAsync(open, ct);
        }
        await RejectWhilePaidUnlinkedAsync(clinicId, ct);

        var checkout = new ClinicSubscriptionCheckout
        {
            ClinicId = clinicId, RequestedByUserId = userId, Plan = request.Plan, Cycle = request.Cycle,
            ReplacesSubscriptionId = subscription.StripeSubscriptionId, ExpiresAt = DateTimeOffset.UtcNow.AddHours(2)
        };
        db.ClinicSubscriptionCheckouts.Add(checkout);
        await db.SaveChangesAsync(ct);

        CheckoutSession created;
        try
        {
            var customer = IsLocalTrial(subscription) ? null : subscription.StripeCustomerId;
            created = await CallProviderAsync(() => gateway.CreateClinicCheckoutAsync(checkout.Id, customer, customer is null ? email : null,
                checkout.Plan, checkout.Cycle, trialDays, checkout.ExpiresAt, ct), CheckoutFailure, ct);
        }
        catch
        {
            try { await CloseCheckoutAsync(checkout, CancellationToken.None); }
            catch (Exception) { logger.LogWarning("Clinic checkout {CheckoutId} could not be closed after a failed creation.", checkout.Id); }
            throw;
        }
        checkout.StripeCheckoutSessionId = created.Id;
        checkout.Revision = Guid.NewGuid();
        AuditCheckout("subscription.checkout.started", checkout, subscription, userId, trialDays > 0);
        await db.SaveChangesAsync(ct);
        return new(created.Url);
    }

    private const string CheckoutFailure = "Não foi possível iniciar a contratação.";

    private async Task ExpireOpenSessionAsync(ClinicSubscriptionCheckout checkout, CancellationToken ct)
    {
        try
        {
            await CallProviderAsync(async () =>
            {
                await gateway.ExpireCheckoutAsync(checkout.StripeCheckoutSessionId!, ct);
                return true;
            }, CheckoutFailure, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException)
        {
            // The customer may have paid while the choice was being changed.
            var session = await ReadClinicCheckoutAsync(checkout, ct);
            if (session is { Confirmed: true }) await ActivatePaidSessionAndRejectAsync(checkout.StripeCheckoutSessionId!, session, ct);
            throw;
        }
    }

    private async Task ActivatePaidSessionAndRejectAsync(string sessionId, SubscriptionCheckout session, CancellationToken ct)
    {
        await ActivateClinicCheckoutAsync(sessionId, session, ct);
        throw new SubscriptionConflictException("A contratação já foi confirmada. Atualize a assinatura.");
    }

    /// <summary>Null when the session is absent or does not validate as this checkout; a provider failure throws.</summary>
    private async Task<SubscriptionCheckout?> ReadClinicCheckoutAsync(ClinicSubscriptionCheckout checkout, CancellationToken ct)
    {
        var session = await CallProviderAsync(() => gateway.GetCheckoutAsync(checkout.StripeCheckoutSessionId!, ct), CheckoutFailure, ct);
        return session is null || session.Livemode != Live || session.Flow != SubscriptionCheckout.ClinicFlow || session.Reference != checkout.Id
            ? null : session;
    }

    /// <summary>Closes the checkout only when the provider proves it can no longer be paid or renewed.
    /// Missing is returned only while it is too early to abandon the session.</summary>
    private async Task<CheckoutResolution> ReleaseStuckCheckoutAsync(ClinicSubscriptionCheckout checkout, CancellationToken ct)
    {
        var resolution = await CallProviderAsync(() => gateway.ResolveStuckCheckoutAsync(checkout.StripeCheckoutSessionId!, ct), CheckoutFailure, ct);
        if (resolution == CheckoutResolution.Unresolved ||
            resolution == CheckoutResolution.Missing && DateTimeOffset.UtcNow <= checkout.ExpiresAt.AddHours(1))
            return resolution;
        if (resolution != CheckoutResolution.Expired)
        {
            var row = await ClinicRow(checkout.ClinicId!.Value).AsNoTracking().SingleOrDefaultAsync(ct);
            AuditCheckout("subscription.checkout.abandoned", checkout, row, null);
        }
        await CloseCheckoutAsync(checkout, ct);
        if (resolution == CheckoutResolution.Missing)
        {
            logger.LogError(LostCheckout, "Clinic checkout {CheckoutId} has no session at the provider and was abandoned.", checkout.Id);
            return CheckoutResolution.Expired;
        }
        return resolution;
    }

    private void RejectStuck(Guid checkoutId)
    {
        logger.LogError(StuckCheckout, "Clinic checkout {CheckoutId} is locked: the session cannot be confirmed.", checkoutId);
        throw new SubscriptionConflictException(PaymentInConfirmation);
    }

    // A recorded payment that could not be linked may still be renewing: never sell a second one until it is terminal.
    private async Task RejectWhilePaidUnlinkedAsync(Guid clinicId, CancellationToken ct)
    {
        var unlinked = await db.ClinicSubscriptionCheckouts.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.ClinicId == clinicId && x.DeletedAt == null && x.ClosedAt != null && x.CompletedAt == null && x.StripeSubscriptionId != null)
            .Select(x => new { x.Id, x.StripeSubscriptionId, x.StripeCheckoutSessionId }).ToListAsync(ct);
        foreach (var checkout in unlinked.Where(x => SessionOfMode(x.StripeCheckoutSessionId)))
        {
            var state = await CallProviderAsync(() => gateway.GetSubscriptionAsync(checkout.StripeSubscriptionId!, ct), CheckoutFailure, ct);
            if (state is not null && IsTerminal(state.Status)) continue;
            logger.LogError(PaidUnlinked, "Clinic checkout {CheckoutId} still has an unlinked paid subscription; manual review required.", checkout.Id);
            throw new SubscriptionConflictException("Existe um pagamento em análise. Entre em contato com o suporte.");
        }
    }

    private async Task RecordDivergentPaymentAsync(SubscriptionCheckout session, CancellationToken ct)
    {
        if (session.Flow != SubscriptionCheckout.ClinicFlow)
        {
            var signup = await db.PendingSubscriptionSignups.SingleOrDefaultAsync(x => x.Id == session.Reference, ct);
            await RecordUnlinkedSignupAsync(session.Reference, signup, ct);
            return;
        }
        var checkout = await db.ClinicSubscriptionCheckouts.IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == session.Reference && x.DeletedAt == null, ct);
        await AuditOnceAsync("subscription.checkout.unlinked", nameof(ClinicSubscriptionCheckout), session.Reference, checkout?.ClinicId, ct);
        logger.LogError(PaidUnlinked, "Confirmed clinic checkout {CheckoutId} does not match the sold plan; manual review required.", session.Reference);
    }

    private async Task RecordUnlinkedSignupAsync(Guid reference, PendingSubscriptionSignup? signup, CancellationToken ct)
    {
        // Rotating the revision serializes concurrent deliveries so the audit is written once.
        if (signup is not null) signup.Revision = Guid.NewGuid();
        await AuditOnceAsync("subscription.signup.unlinked", nameof(PendingSubscriptionSignup), reference, null, ct);
        logger.LogError(PaidUnlinked, "Paid signup {SignupId} could not be linked; manual review required.", reference);
    }

    private async Task AuditOnceAsync(string action, string entityName, Guid reference, Guid? clinicId, CancellationToken ct)
    {
        if (await db.AuditLogs.IgnoreQueryFilters().AnyAsync(x => x.Action == action && x.EntityName == entityName && x.EntityId == reference, ct)) return;
        db.AuditLogs.Add(new AuditLog { ClinicId = clinicId, Action = action, EntityName = entityName, EntityId = reference, PayloadJson = "{}" });
        await db.SaveChangesAsync(ct);
    }

    private void AuditSignup(string action, Guid reference, PendingSubscriptionSignup signup) =>
        db.AuditLogs.Add(new AuditLog
        {
            Action = action, EntityName = nameof(PendingSubscriptionSignup), EntityId = reference,
            PayloadJson = JsonSerializer.Serialize(new { plan = signup.Plan, cycle = signup.Cycle, status = signup.StripeStatus })
        });

    private async Task ReportUnlinkedRenewalAsync(string subscriptionId, CancellationToken ct)
    {
        var checkout = await db.ClinicSubscriptionCheckouts.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.StripeSubscriptionId == subscriptionId && x.ClosedAt != null && x.CompletedAt == null)
            .Select(x => (Guid?)x.Id).FirstOrDefaultAsync(ct);
        var signup = await db.PendingSubscriptionSignups.AsNoTracking()
            .Where(x => x.StripeSubscriptionId == subscriptionId && x.ClosedAt != null && x.ConsumedAt == null && x.StripeStatus != "canceled" && x.StripeStatus != "incomplete_expired")
            .Select(x => (Guid?)x.Id).FirstOrDefaultAsync(ct);
        if ((checkout ?? signup) is { } reference)
            logger.LogError(PaidUnlinked, "Unlinked subscription {Reference} issued a paid invoice; review, refund any charge and cancel the subscription.", reference);
    }

    private async Task CloseCheckoutAsync(ClinicSubscriptionCheckout checkout, CancellationToken ct)
    {
        checkout.ClosedAt = DateTimeOffset.UtcNow;
        checkout.Revision = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
    }

    private async Task RecordClinicPaymentAsync(string sessionId, SubscriptionCheckout session, CancellationToken ct)
    {
        if (!session.Confirmed)
        {
            if (session.State == "complete")
                logger.LogWarning("Clinic checkout {CheckoutId} is complete without a confirmed contract.", session.Reference);
            return;
        }
        string? linked;
        try { linked = await ActivateClinicCheckoutAsync(sessionId, session, ct); }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException)
        {
            logger.LogError(PaidUnlinked, "Paid clinic checkout {CheckoutId} is not confirmed yet; the delivery will be retried.", session.Reference);
            throw;
        }
        if (linked is not null) await ReconcileAsync(linked, ct);
    }

    /// <summary>Links a confirmed payment to the clinic row. Returns the Stripe subscription id when it is linked.</summary>
    private async Task<string?> ActivateClinicCheckoutAsync(string sessionId, SubscriptionCheckout paid, CancellationToken ct)
    {
        if (paid.Livemode != Live || !paid.Confirmed || string.IsNullOrEmpty(paid.SubscriptionId) || string.IsNullOrEmpty(paid.CustomerId)) return null;
        var checkout = await db.ClinicSubscriptionCheckouts.IgnoreQueryFilters().AsTracking()
            .SingleOrDefaultAsync(x => x.Id == paid.Reference && x.DeletedAt == null, ct);
        if (checkout is null)
        {
            await AuditOnceAsync("subscription.checkout.unlinked", nameof(ClinicSubscriptionCheckout), paid.Reference, null, ct);
            logger.LogError(PaidUnlinked, "Paid clinic checkout {CheckoutId} has no local record; manual review required.", paid.Reference);
            return null;
        }
        if (checkout.CompletedAt.HasValue)
        {
            if (checkout.StripeSubscriptionId == paid.SubscriptionId) return paid.SubscriptionId;
            await AuditOnceAsync("subscription.checkout.unlinked", nameof(ClinicSubscriptionCheckout), checkout.Id, checkout.ClinicId, ct);
            logger.LogError(PaidUnlinked, "Completed clinic checkout {CheckoutId} received another payment; manual review required.", checkout.Id);
            return null;
        }

        var subscription = await ClinicRow(checkout.ClinicId!.Value).AsTracking().SingleOrDefaultAsync(ct);
        var takenByCheckout = await db.ClinicSubscriptionCheckouts.IgnoreQueryFilters()
            .AnyAsync(x => x.Id != checkout.Id && x.StripeSubscriptionId == paid.SubscriptionId, ct);
        var linkable = subscription is not null && !takenByCheckout && checkout.StripeCheckoutSessionId == sessionId &&
            checkout.Plan == paid.Plan && checkout.Cycle == paid.Cycle &&
            checkout.ReplacesSubscriptionId == subscription.StripeSubscriptionId && CanContract(subscription) &&
            (IsLocalTrial(subscription) || subscription.StripeCustomerId == paid.CustomerId) &&
            await db.Clinics.IgnoreQueryFilters().AnyAsync(x => x.Id == checkout.ClinicId && x.DeletedAt == null, ct) &&
            !await LinkedElsewhereAsync(subscription, paid, ct);

        SubscriptionState? state = null;
        if (linkable)
        {
            state = await CallProviderAsync(() => gateway.GetSubscriptionAsync(paid.SubscriptionId, ct), CheckoutFailure, ct)
                ?? throw new HttpRequestException("Não foi possível confirmar o estado da assinatura.");
            // An incoherent trial or a paused subscription never settles by itself: record it, never retry forever.
            linkable = state.Livemode == Live && state.SubscriptionId == paid.SubscriptionId && state.CustomerId == paid.CustomerId && !IsTerminal(state.Status) &&
                state.Status != "paused" && TrialCoherent(paid, state);
            // An unsettled state must not replace the current link; a later delivery or sync decides.
            if (linkable && (state.Status is not ("trialing" or "active" or "past_due" or "unpaid") ||
                state.Plan is not ("essencial" or "profissional" or "clinica") || state.Cycle is not ("monthly" or "annual")))
                throw new HttpRequestException("Não foi possível confirmar o estado da assinatura.");
        }

        var now = DateTimeOffset.UtcNow;
        if (!linkable)
        {
            if (checkout.ClosedAt.HasValue && (takenByCheckout || checkout.StripeSubscriptionId == paid.SubscriptionId)) return null;
            if (!takenByCheckout) checkout.StripeSubscriptionId = paid.SubscriptionId;
            checkout.ClosedAt ??= now;
            checkout.Revision = Guid.NewGuid();
            AuditCheckout("subscription.checkout.unlinked", checkout, subscription, null);
            await db.SaveChangesAsync(ct);
            logger.LogError(PaidUnlinked, "Paid clinic checkout {CheckoutId} could not be linked; manual review required.", checkout.Id);
            return null;
        }

        AuditCheckout("subscription.checkout.completed", checkout, subscription!, null, paid.TrialStarted);
        subscription!.StripeCustomerId = state!.CustomerId;
        subscription.StripeSubscriptionId = state.SubscriptionId;
        ApplyState(subscription, state);
        checkout.StripeSubscriptionId = state.SubscriptionId;
        checkout.CompletedAt = now;
        checkout.ClosedAt ??= now;
        checkout.Revision = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        return state.SubscriptionId;
    }

    private async Task<bool> LinkedElsewhereAsync(ClinicSubscription row, SubscriptionCheckout paid, CancellationToken ct) =>
        await db.ClinicSubscriptions.IgnoreQueryFilters().AnyAsync(x => x.Id != row.Id &&
            (x.StripeSubscriptionId == paid.SubscriptionId || x.StripeCustomerId == paid.CustomerId), ct) ||
        await db.PendingSubscriptionSignups.IgnoreQueryFilters().AnyAsync(x => x.StripeSubscriptionId == paid.SubscriptionId ||
            (x.StripeCustomerId == paid.CustomerId && paid.CustomerId != row.StripeCustomerId), ct);

    // Built before the row changes, so status and end are the previous ones. No e-mail, URL or Stripe identifiers.
    private void AuditCheckout(string action, ClinicSubscriptionCheckout checkout, ClinicSubscription? row, Guid? userId, bool? stripeTrial = null) =>
        db.AuditLogs.Add(new AuditLog
        {
            ClinicId = checkout.ClinicId, UserId = userId, Action = action, EntityName = nameof(ClinicSubscription), EntityId = row?.Id,
            PayloadJson = JsonSerializer.Serialize(new
            {
                checkoutId = checkout.Id,
                origin = checkout.ReplacesSubscriptionId.StartsWith("local_test_subscription_", StringComparison.Ordinal) ? "trial" : "canceled",
                plan = checkout.Plan, cycle = checkout.Cycle, previousStatus = row?.Status, previousEnd = row?.CurrentPeriodEnd, stripeTrial
            })
        });

    private IQueryable<ClinicSubscription> ClinicRow(Guid clinicId) =>
        db.ClinicSubscriptions.IgnoreQueryFilters().Where(x => x.ClinicId == clinicId && x.DeletedAt == null);

    private static bool IsLocalTrial(ClinicSubscription row) =>
        row.StripeCustomerId == "local_test_customer_" + row.Id && row.StripeSubscriptionId == "local_test_subscription_" + row.Id;

    private bool CanContract(ClinicSubscription row) => IsLocalTrial(row)
        ? row.Status is "trialing" or "canceled"
        : row.StripeCustomerId.StartsWith("cus_", StringComparison.Ordinal) &&
            row.StripeSubscriptionId.StartsWith("sub_", StringComparison.Ordinal) && row.Status is "canceled" or "incomplete_expired" &&
            (row.StripeLivemode == true) == Live;

    private bool SessionOfMode(string? sessionId) => (sessionId?.StartsWith("cs_live_", StringComparison.Ordinal) == true) == Live;

    private bool AmountAccepted(string plan, string cycle, int? expected) =>
        expected is null ? !Live : expected == SubscriptionCatalog.AmountCents(plan, cycle);

    private const string PaymentInConfirmation = "Existe um pagamento em confirmação. Atualize o status da assinatura.";

    private async Task<string?> ClinicAdminEmailAsync(Guid clinicId, Guid userId, CancellationToken ct)
    {
        var email = await db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(u => u.Id == userId && u.ClinicId == clinicId && u.Role == UserRole.Admin && u.IsActive && u.DeletedAt == null &&
                db.Clinics.IgnoreQueryFilters().Any(c => c.Id == clinicId && c.DeletedAt == null && c.Status == ClinicStatus.Active))
            .Select(u => u.Email).SingleOrDefaultAsync(ct);
        return email is null ? null : NormalizeEmail(email);
    }

    private async Task<CurrentSubscriptionResponse> WithCheckoutStateAsync(CurrentSubscriptionResponse response, ClinicSubscription? row, Guid clinicId, Guid userId, CancellationToken ct)
    {
        if (!Enabled || row is null) return response;
        var email = await ClinicAdminEmailAsync(clinicId, userId, ct);
        var session = await db.ClinicSubscriptionCheckouts.IgnoreQueryFilters().Where(x =>
                x.ClinicId == clinicId && x.DeletedAt == null && x.ClosedAt == null)
            .Select(x => x.StripeCheckoutSessionId).FirstOrDefaultAsync(ct);
        var available = email is not null && sender.AllowsRecipient(email) && CanContract(row);
        return response with
        {
            CheckoutAvailable = available,
            TrialDays = available ? await ClinicTrialDaysAsync(row, email!, ct) : null,
            CheckoutPending = session is not null && SessionOfMode(session)
        };
    }

    private static async Task<T> CallProviderAsync<T>(Func<Task<T>> call, string failure, CancellationToken ct)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && (ex is TimeoutException or OperationCanceledException))
        {
            throw new TimeoutException("A comunicação com o provedor de pagamento excedeu o tempo limite.");
        }
        catch (Exception)
        {
            ct.ThrowIfCancellationRequested();
            throw new HttpRequestException(failure);
        }
    }

    public async Task<CurrentSubscriptionResponse> CurrentAsync(Guid clinicId, Guid userId, bool allowStripe, CancellationToken ct)
    {
        if (!await db.Clinics.AsNoTracking().AnyAsync(c => c.Id == clinicId, ct))
            return ToCurrentResponse(null);

        var local = await db.ClinicSubscriptions.AsNoTracking().LocalTrials()
            .SingleOrDefaultAsync(s => s.ClinicId == clinicId, ct);
        if (local is not null)
            return await WithCheckoutStateAsync(ToCurrentResponse(local) with { PortalAvailable = false }, local, clinicId, userId, ct);

        var subscription = allowStripe ? await FindClinicSubscriptionAsync(clinicId, ct) : null;
        return await WithCheckoutStateAsync(ToCurrentResponse(subscription), subscription, clinicId, userId, ct);
    }

    public async Task<CurrentSubscriptionResponse> SyncAsync(Guid clinicId, Guid userId, CancellationToken ct)
    {
        RequireEnabled();
        if (!await db.Clinics.IgnoreQueryFilters().AsNoTracking().AnyAsync(x => x.Id == clinicId && x.DeletedAt == null && x.Status == ClinicStatus.Active, ct))
            throw new ForbiddenAccessException("Clínica indisponível.");

        // Recovers a lost webhook for a checkout started by the clinic.
        var open = await db.ClinicSubscriptionCheckouts.IgnoreQueryFilters().AsTracking()
            .SingleOrDefaultAsync(x => x.ClinicId == clinicId && x.DeletedAt == null && x.ClosedAt == null && x.StripeCheckoutSessionId != null, ct);
        if (open is not null && SessionOfMode(open.StripeCheckoutSessionId))
        {
            var session = await ReadClinicCheckoutAsync(open, ct);
            if (session is null)
            {
                if (await ReleaseStuckCheckoutAsync(open, ct) is CheckoutResolution.Missing or CheckoutResolution.Unresolved)
                    throw new HttpRequestException(CheckoutFailure);
            }
            else if (session.Confirmed) await ActivateClinicCheckoutAsync(open.StripeCheckoutSessionId!, session, ct);
            else if (session.State == "expired") await CloseCheckoutAsync(open, ct);
            else if (session.State == "complete")
            {
                if (session.Divergent) await RecordDivergentPaymentAsync(session, ct);
                await ReleaseStuckCheckoutAsync(open, ct);
            }
        }
        var local = await db.ClinicSubscriptions.IgnoreQueryFilters().AsNoTracking().LocalTrials()
            .SingleOrDefaultAsync(s => s.ClinicId == clinicId, ct);
        if (local is not null)
            return await WithCheckoutStateAsync(ToCurrentResponse(local) with { PortalAvailable = false }, local, clinicId, userId, ct);

        // Capture the linked revision before calling Stripe. SaveChanges rejects a concurrent webhook update.
        var subscription = await StripeSubscriptions().AsTracking()
            .SingleOrDefaultAsync(x => x.ClinicId == clinicId && x.DeletedAt == null, ct);
        if (subscription is null) return ToCurrentResponse(null);

        SubscriptionState? state;
        try
        {
            state = await gateway.GetSubscriptionAsync(subscription.StripeSubscriptionId, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && (ex is TimeoutException or OperationCanceledException))
        {
            throw new TimeoutException("A consulta da assinatura excedeu o tempo limite.");
        }
        catch (Exception)
        {
            ct.ThrowIfCancellationRequested();
            throw new HttpRequestException("Não foi possível consultar a assinatura.");
        }

        if (state is null || state.Livemode != Live || state.SubscriptionId != subscription.StripeSubscriptionId || state.CustomerId != subscription.StripeCustomerId ||
            state.Plan is not ("essencial" or "profissional" or "clinica") || state.Cycle is not ("monthly" or "annual") ||
            state.Status is not ("active" or "past_due" or "canceled" or "unpaid" or "incomplete" or "incomplete_expired" or "trialing" or "paused"))
            throw new HttpRequestException("Não foi possível confirmar o estado da assinatura.");

        ApplyState(subscription, state);
        await db.SaveChangesAsync(ct);
        return await WithCheckoutStateAsync(ToCurrentResponse(subscription), subscription, clinicId, userId, ct);
    }

    private CurrentSubscriptionResponse ToCurrentResponse(ClinicSubscription? subscription) => subscription is null
        ? new("none", null, null, null, false, false)
        : new(subscription.Status, subscription.Plan, subscription.Cycle, subscription.CurrentPeriodEnd, subscription.CancelAtPeriodEnd, Enabled,
            StripeTrial: Enabled && subscription.Status == "trialing" && subscription.StripeSubscriptionId.StartsWith("sub_", StringComparison.Ordinal) ? true : null);

    public async Task<SubscriptionPortalResponse> PortalAsync(Guid clinicId, CancellationToken ct)
    {
        RequireEnabled();
        var subscription = await FindClinicSubscriptionAsync(clinicId, ct) ?? throw new KeyNotFoundException("Assinatura não encontrada.");
        try
        {
            return new SubscriptionPortalResponse(await gateway.CreatePortalAsync(subscription.StripeCustomerId, ct));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && (ex is TimeoutException or OperationCanceledException))
        {
            throw new TimeoutException("A abertura do portal de assinatura excedeu o tempo limite.");
        }
        catch (Exception)
        {
            ct.ThrowIfCancellationRequested();
            throw new HttpRequestException("Não foi possível abrir o portal de assinatura.");
        }
    }

    // Only links of the enabled mode: a test row never restricts or opens anything in live, and vice versa.
    private IQueryable<ClinicSubscription> StripeSubscriptions()
    {
        var links = db.ClinicSubscriptions.IgnoreQueryFilters()
            .Where(s => s.StripeCustomerId.StartsWith("cus_") && s.StripeSubscriptionId.StartsWith("sub_"));
        return Live ? links.Where(s => s.StripeLivemode == true) : links.Where(s => s.StripeLivemode != true);
    }

    public Task<bool> IsRestrictedAsync(Guid clinicId, CancellationToken ct) => StripeSubscriptions().AsNoTracking()
        .AnyAsync(x => x.ClinicId == clinicId && x.DeletedAt == null && (x.Status == "canceled" || x.Status == "unpaid" || x.Status == "incomplete_expired" || x.Status == "paused"), ct);

    public async Task CleanupExpiredAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (!Enabled) return;
        var expired = await db.PendingSubscriptionSignups.Where(x => x.ClosedAt == null && x.PaidAt == null && x.ExpiresAt <= now).ToListAsync(ct);
        foreach (var signup in expired) CloseSignup(signup, now);
        if (expired.Count > 0) await db.SaveChangesAsync(ct);
    }

    private Task<ClinicSubscription?> FindClinicSubscriptionAsync(Guid clinicId, CancellationToken ct) => StripeSubscriptions().AsNoTracking()
        .SingleOrDefaultAsync(x => x.ClinicId == clinicId && x.DeletedAt == null, ct);

    private Task<bool> UserExistsAsync(string email, CancellationToken ct) => db.Users.IgnoreQueryFilters().AnyAsync(x => x.DeletedAt == null && x.Email.Trim().ToLower() == email, ct);
    private static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();
    private static InvalidOperationException InvalidInvitation() => new("O convite é inválido, expirou ou já foi utilizado. Solicite um novo convite se necessário.");
    private bool MatchesState(PendingSubscriptionSignup signup, SubscriptionState state, string customerId, string subscriptionId) =>
        state.Livemode == Live && state.CustomerId == customerId && state.SubscriptionId == subscriptionId && state.Plan == signup.Plan && state.Cycle == signup.Cycle;
    private static bool IsTerminal(string status) => status is "canceled" or "incomplete_expired";
    private static bool CanOnboard(string? status) => status is "trialing" or "active" or "past_due";
    // A trial session must have opened a trial of the sold length; a paid one must not be trialing.
    // Later states are accepted because deliveries can be late, and a terminal one grants nothing.
    private static bool TrialCoherent(SubscriptionCheckout checkout, SubscriptionState state) => checkout.TrialDays == 0 || !checkout.TrialStarted
        ? state.Status != "trialing"
        : IsTerminal(state.Status) || state.TrialStart is { } start && state.TrialEnd is { } end &&
            Math.Abs((end - start).TotalDays - checkout.TrialDays) <= 1;
    private static void QueueInitialInvitation(PendingSubscriptionSignup signup, DateTimeOffset now)
    {
        signup.InvitationNextAttemptAt = now;
        signup.InvitationLastRequestedAt = now;
    }
    private static void CloseSignup(PendingSubscriptionSignup signup, DateTimeOffset now)
    {
        signup.ClosedAt = now;
        signup.ResumeAttemptDigest = null;
        signup.InvitationVersion = null;
        signup.InvitationExpiresAt = null;
        signup.InvitationNextAttemptAt = null;
        signup.InvitationLeaseUntil = null;
        signup.Revision = Guid.NewGuid();
    }
    private static void ApplyState(ClinicSubscription target, SubscriptionState state)
    {
        target.Status = state.Status;
        target.Plan = state.Plan;
        target.Cycle = state.Cycle;
        target.CurrentPeriodEnd = state.CurrentPeriodEnd;
        target.CancelAtPeriodEnd = state.CancelAtPeriodEnd;
        target.StripeLivemode = state.Livemode;
        target.Revision = Guid.NewGuid();
    }
    private void RequireEnabled()
    {
        if (!Enabled) throw new InvalidOperationException("Cadastro de assinaturas indisponível.");
    }
    private void RequireAccepting()
    {
        if (!AcceptsNewContracts) throw new InvalidOperationException("Cadastro de assinaturas indisponível.");
    }
}
