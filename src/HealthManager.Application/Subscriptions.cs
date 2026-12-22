using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using HealthManager.Domain;

namespace HealthManager.Application;

public interface ISubscriptionGateway
{
    bool Enabled { get; }
    Task<string> CreateCheckoutAsync(Guid reference, string adminEmail, string plan, string cycle, DateTimeOffset expiresAt, CancellationToken ct);
    Task<SubscriptionWebhook?> ParseWebhookAsync(string body, string signature, CancellationToken ct);
    Task<SubscriptionCheckout?> GetCheckoutAsync(string checkoutId, CancellationToken ct);
    Task<SubscriptionState?> GetSubscriptionAsync(string subscriptionId, CancellationToken ct);
    Task<string> CreatePortalAsync(string customerId, CancellationToken ct);
}

public interface ISubscriptionInvitationSender
{
    bool AllowsRecipient(string email) => true;
    Task SendAsync(string recipient, string plan, string cycle, string token, DateTimeOffset expiresAt, CancellationToken ct);
}

public interface ISubscriptionInvitationTokens
{
    string Protect(Guid signupId, Guid invitationVersion, DateTimeOffset expiresAt);
    SubscriptionInvitation? Unprotect(string token);
}

public record SubscriptionInvitation(Guid SignupId, Guid Version, DateTimeOffset ExpiresAt);
public record SubscriptionWebhook(string Type, string ObjectId, bool Livemode);
public record SubscriptionCheckout(Guid Reference, string Email, bool Paid, bool Livemode, string CustomerId, string SubscriptionId, string Plan, string Cycle);
public record SubscriptionState(string SubscriptionId, string CustomerId, string Status, string Plan, string Cycle, DateTimeOffset? CurrentPeriodEnd, bool CancelAtPeriodEnd, bool Livemode);

public sealed record SubscriptionSignupRequest(
    [Required, EmailAddress, MaxLength(254)] string AdminEmail,
    [Required, RegularExpression("^(essencial|profissional|clinica)$")] string Plan,
    [Required, RegularExpression("^(monthly|annual)$")] string Cycle,
    Guid? AttemptId = null);
public sealed record SubscriptionCompleteRequest(
    [Required, MaxLength(4096)] string Token,
    [Required, MaxLength(200)] string ClinicName,
    [Required, MaxLength(200)] string AdminName,
    [Required, MinLength(8), MaxLength(72)] string AdminPassword);
public sealed record SubscriptionResendRequest([Required, EmailAddress, MaxLength(254)] string AdminEmail);
public sealed record SubscriptionAvailabilityResponse(bool Enabled, bool RegistrationByEmail = true);
public sealed record SubscriptionSignupResponse(string CheckoutUrl);
public sealed record SubscriptionPortalResponse(string Url);
public sealed record CurrentSubscriptionResponse(string Status, string? Plan, string? Cycle, DateTimeOffset? CurrentPeriodEnd, bool CancelAtPeriodEnd, bool PortalAvailable);

public sealed class SubscriptionService(
    IApplicationDbContext db,
    IPasswordHasher hasher,
    ISubscriptionGateway gateway,
    ISubscriptionInvitationTokens tokens,
    ISubscriptionInvitationSender sender,
    ILogger<SubscriptionService> logger)
{
    public bool Enabled => gateway.Enabled;

    public async Task<SubscriptionSignupResponse> SignupAsync(SubscriptionSignupRequest request, CancellationToken ct)
    {
        RequireEnabled();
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
                throw new InvalidOperationException("Existe um pagamento para este e-mail. Verifique sua caixa de entrada ou solicite o reenvio do convite.");
            if (attemptDigest is not null && pending.ResumeAttemptDigest == attemptDigest &&
                pending.Plan == request.Plan && pending.Cycle == request.Cycle)
                return await StartCheckoutAsync(pending, ct);
            throw new InvalidOperationException("Existe uma sessão de pagamento pendente para este e-mail. Conclua o pagamento na janela original ou aguarde a expiração da sessão.");
        }

        var signup = new PendingSubscriptionSignup
        {
            AdminEmail = email, Plan = request.Plan, Cycle = request.Cycle, ResumeAttemptDigest = attemptDigest,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(24)
        };
        db.PendingSubscriptionSignups.Add(signup);
        await db.SaveChangesAsync(ct);
        return await StartCheckoutAsync(signup, ct);
    }

    private async Task<SubscriptionSignupResponse> StartCheckoutAsync(PendingSubscriptionSignup signup, CancellationToken ct)
    {
        var checkoutExpiry = signup.CreatedAt.AddHours(2);
        if (checkoutExpiry <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException("A sessão de pagamento venceu. Aguarde a confirmação de expiração pelo Stripe para iniciar um novo cadastro (até 24 horas após a tentativa original).");
        var url = await gateway.CreateCheckoutAsync(signup.Id, signup.AdminEmail, signup.Plan, signup.Cycle, checkoutExpiry, ct);
        return new SubscriptionSignupResponse(url);
    }

    public async Task HandleWebhookAsync(string body, string signature, CancellationToken ct)
    {
        RequireEnabled();
        var webhook = await gateway.ParseWebhookAsync(body, signature, ct);
        if (webhook is null) return;
        if (webhook.Livemode) throw new UnauthorizedAccessException("Evento Stripe fora do ambiente de teste.");
        switch (webhook.Type)
        {
            case "checkout.session.completed":
                await RecordPaymentAsync(webhook.ObjectId, ct);
                break;
            case "checkout.session.expired":
                await ExpireCheckoutAsync(webhook.ObjectId, ct);
                break;
            case "invoice.paid":
            case "invoice.payment_failed":
            case "customer.subscription.updated":
            case "customer.subscription.deleted":
                await ReconcileAsync(webhook.ObjectId, ct);
                break;
        }
    }

    private async Task RecordPaymentAsync(string checkoutId, CancellationToken ct)
    {
        var checkout = await gateway.GetCheckoutAsync(checkoutId, ct);
        if (checkout is null || checkout.Livemode || !checkout.Paid || string.IsNullOrEmpty(checkout.SubscriptionId) || string.IsNullOrEmpty(checkout.CustomerId)) return;

        var signup = await db.PendingSubscriptionSignups.SingleOrDefaultAsync(x => x.Id == checkout.Reference, ct);
        if (signup is null || signup.AdminEmail != NormalizeEmail(checkout.Email) || signup.Plan != checkout.Plan || signup.Cycle != checkout.Cycle) return;
        if (signup.ConsumedAt.HasValue || signup.PaidAt.HasValue)
        {
            if (signup.StripeSubscriptionId is null || signup.StripeSubscriptionId == checkout.SubscriptionId &&
                signup.StripeCustomerId == checkout.CustomerId && signup.StripeCheckoutSessionId == checkoutId)
                await ReconcileAsync(checkout.SubscriptionId, ct);
            return;
        }
        if (signup.ClosedAt.HasValue || signup.ExpiresAt <= DateTimeOffset.UtcNow)
            throw new HttpRequestException("O pagamento não pôde ser registrado porque a referência expirou.");

        var state = await gateway.GetSubscriptionAsync(checkout.SubscriptionId, ct);
        if (state is null)
            throw new HttpRequestException("Não foi possível confirmar o estado da assinatura.");
        if (!MatchesState(signup, state, checkout.CustomerId, checkout.SubscriptionId)) return;
        var now = DateTimeOffset.UtcNow;
        signup.StripeCheckoutSessionId = checkoutId;
        signup.StripeSubscriptionId = state.SubscriptionId;
        signup.StripeCustomerId = state.CustomerId;
        signup.StripeStatus = state.Status;
        signup.PaidAt = now;
        signup.ResumeAttemptDigest = null;
        if (IsTerminal(state.Status))
            CloseSignup(signup, now);
        else if (state.Status == "active")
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
        if (signup is null || !sender.AllowsRecipient(signup.AdminEmail) || signup.ClosedAt.HasValue || signup.ConsumedAt.HasValue || !signup.PaidAt.HasValue ||
            signup.InvitationVersion != invitation.Version || !signup.InvitationExpiresAt.HasValue || signup.InvitationExpiresAt <= now ||
            string.IsNullOrWhiteSpace(signup.StripeSubscriptionId) || string.IsNullOrWhiteSpace(signup.StripeCustomerId) ||
            string.IsNullOrWhiteSpace(signup.StripeCheckoutSessionId))
            throw InvalidInvitation();

        var state = await gateway.GetSubscriptionAsync(signup.StripeSubscriptionId, ct);
        if (state is null || !MatchesState(signup, state, signup.StripeCustomerId, signup.StripeSubscriptionId) || state.Status != "active")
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
        if (signup is null || signup.StripeStatus != "active" || signup.InvitationLeaseUntil > now ||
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
        var signup = await db.PendingSubscriptionSignups.Where(x => x.ClosedAt == null && x.PaidAt != null && x.StripeStatus == "active" &&
                x.InvitationNextAttemptAt <= now && (x.InvitationLeaseUntil == null || x.InvitationLeaseUntil <= now))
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
            await sender.SendAsync(signup.AdminEmail, signup.Plan, signup.Cycle, token, expiry, ct);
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

    private async Task ExpireCheckoutAsync(string checkoutId, CancellationToken ct)
    {
        var checkout = await gateway.GetCheckoutAsync(checkoutId, ct);
        if (checkout is null || checkout.Livemode || checkout.Paid) return;
        var signup = await db.PendingSubscriptionSignups.SingleOrDefaultAsync(x => x.Id == checkout.Reference, ct);
        if (signup is null || signup.ClosedAt.HasValue || signup.PaidAt.HasValue ||
            signup.AdminEmail != NormalizeEmail(checkout.Email) || signup.Plan != checkout.Plan || signup.Cycle != checkout.Cycle) return;
        CloseSignup(signup, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync(ct);
    }

    private async Task ReconcileAsync(string subscriptionId, CancellationToken ct)
    {
        var pending = await db.PendingSubscriptionSignups.SingleOrDefaultAsync(x => x.StripeSubscriptionId == subscriptionId && x.ClosedAt == null, ct);
        var subscription = await db.ClinicSubscriptions.IgnoreQueryFilters().SingleOrDefaultAsync(x => x.StripeSubscriptionId == subscriptionId && x.DeletedAt == null, ct);
        if (pending is null && subscription is null) return;
        var state = await gateway.GetSubscriptionAsync(subscriptionId, ct);
        if (state is null)
            throw new HttpRequestException("Não foi possível consultar a assinatura.");
        if (state.Livemode || state.SubscriptionId != subscriptionId) return;
        if (pending is not null && pending.StripeCustomerId == state.CustomerId && pending.StripeStatus != state.Status)
        {
            pending.StripeStatus = state.Status;
            if (IsTerminal(state.Status))
                CloseSignup(pending, DateTimeOffset.UtcNow);
            else if (state.Status == "active" && pending.InvitationSentAt == null && pending.InvitationNextAttemptAt == null)
                QueueInitialInvitation(pending, DateTimeOffset.UtcNow);
            pending.Revision = Guid.NewGuid();
        }
        if (subscription is not null && subscription.StripeCustomerId == state.CustomerId)
            ApplyState(subscription, state);
        await db.SaveChangesAsync(ct);
    }

    public async Task<CurrentSubscriptionResponse> CurrentAsync(Guid clinicId, bool allowStripe, CancellationToken ct)
    {
        if (!await db.Clinics.AsNoTracking().AnyAsync(c => c.Id == clinicId, ct))
            return ToCurrentResponse(null);

        var local = await db.ClinicSubscriptions.AsNoTracking().LocalTrials()
            .SingleOrDefaultAsync(s => s.ClinicId == clinicId, ct);
        if (local is not null)
            return ToCurrentResponse(local) with { PortalAvailable = false };

        var subscription = allowStripe ? await FindClinicSubscriptionAsync(clinicId, ct) : null;
        return ToCurrentResponse(subscription);
    }

    public async Task<CurrentSubscriptionResponse> SyncAsync(Guid clinicId, CancellationToken ct)
    {
        RequireEnabled();
        if (!await db.Clinics.IgnoreQueryFilters().AsNoTracking().AnyAsync(x => x.Id == clinicId && x.DeletedAt == null && x.Status == ClinicStatus.Active, ct))
            throw new ForbiddenAccessException("Clínica indisponível.");

        // Capture the linked revision before calling Stripe. SaveChanges rejects a concurrent webhook update.
        var subscription = await SandboxSubscriptions().AsTracking()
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

        if (state is null || state.Livemode || state.SubscriptionId != subscription.StripeSubscriptionId || state.CustomerId != subscription.StripeCustomerId ||
            state.Plan is not ("essencial" or "profissional" or "clinica") || state.Cycle is not ("monthly" or "annual") ||
            state.Status is not ("active" or "past_due" or "canceled" or "unpaid" or "incomplete" or "incomplete_expired" or "trialing" or "paused"))
            throw new HttpRequestException("Não foi possível confirmar o estado da assinatura.");

        ApplyState(subscription, state);
        await db.SaveChangesAsync(ct);
        return ToCurrentResponse(subscription);
    }

    private CurrentSubscriptionResponse ToCurrentResponse(ClinicSubscription? subscription) => subscription is null
        ? new("none", null, null, null, false, false)
        : new(subscription.Status, subscription.Plan, subscription.Cycle, subscription.CurrentPeriodEnd, subscription.CancelAtPeriodEnd, Enabled);

    public async Task<SubscriptionPortalResponse> PortalAsync(Guid clinicId, CancellationToken ct)
    {
        RequireEnabled();
        var subscription = await FindClinicSubscriptionAsync(clinicId, ct) ?? throw new KeyNotFoundException("Assinatura não encontrada.");
        return new SubscriptionPortalResponse(await gateway.CreatePortalAsync(subscription.StripeCustomerId, ct));
    }

    private IQueryable<ClinicSubscription> SandboxSubscriptions() => db.ClinicSubscriptions.IgnoreQueryFilters()
        .Where(s => s.StripeCustomerId.StartsWith("cus_") && s.StripeSubscriptionId.StartsWith("sub_"));

    public Task<bool> IsRestrictedAsync(Guid clinicId, CancellationToken ct) => SandboxSubscriptions().AsNoTracking()
        .AnyAsync(x => x.ClinicId == clinicId && x.DeletedAt == null && (x.Status == "canceled" || x.Status == "unpaid"), ct);

    public async Task CleanupExpiredAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (!Enabled) return;
        var expired = await db.PendingSubscriptionSignups.Where(x => x.ClosedAt == null && x.PaidAt == null && x.ExpiresAt <= now).ToListAsync(ct);
        foreach (var signup in expired) CloseSignup(signup, now);
        if (expired.Count > 0) await db.SaveChangesAsync(ct);
    }

    private Task<ClinicSubscription?> FindClinicSubscriptionAsync(Guid clinicId, CancellationToken ct) => SandboxSubscriptions().AsNoTracking()
        .SingleOrDefaultAsync(x => x.ClinicId == clinicId && x.DeletedAt == null, ct);

    private Task<bool> UserExistsAsync(string email, CancellationToken ct) => db.Users.IgnoreQueryFilters().AnyAsync(x => x.DeletedAt == null && x.Email.Trim().ToLower() == email, ct);
    private static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();
    private static InvalidOperationException InvalidInvitation() => new("O convite é inválido, expirou ou já foi utilizado. Solicite um novo convite se necessário.");
    private static bool MatchesState(PendingSubscriptionSignup signup, SubscriptionState state, string customerId, string subscriptionId) =>
        !state.Livemode && state.CustomerId == customerId && state.SubscriptionId == subscriptionId && state.Plan == signup.Plan && state.Cycle == signup.Cycle;
    private static bool IsTerminal(string status) => status is "canceled" or "incomplete_expired";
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
        target.Revision = Guid.NewGuid();
    }
    private void RequireEnabled()
    {
        if (!Enabled) throw new InvalidOperationException("Cadastro de assinaturas indisponível.");
    }
}
