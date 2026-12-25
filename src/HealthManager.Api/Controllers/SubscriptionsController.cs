using System.Security.Claims;
using System.Text;
using HealthManager.Application;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace HealthManager.Api.Controllers;

[ApiController]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("subscriptions")]
public sealed class SubscriptionsController(SubscriptionService service, IWebHostEnvironment environment) : ControllerBase
{
    private bool Available => SubscriptionBilling.Available(environment, service);
    private bool AcceptsNew => SubscriptionBilling.AcceptsNew(environment, service);
    private string? Mode => SubscriptionBilling.ModeName(environment, service);

    [AllowAnonymous]
    [HttpGet("availability", Name = "SubscriptionAvailability")]
    public SubscriptionAvailabilityResponse Availability() => new(AcceptsNew, Mode: Mode,
        TrialDays: AcceptsNew && SubscriptionCatalog.TrialDays > 0 ? SubscriptionCatalog.TrialDays : null);

    [AllowAnonymous]
    [EnableRateLimiting("subscription-signup")]
    [HttpPost("signups", Name = "SubscriptionSignup")]
    public async Task<ActionResult<SubscriptionSignupResponse>> Signup(SubscriptionSignupRequest request, CancellationToken ct)
    {
        if (!AcceptsNew) return NotFound();
        try
        {
            return await service.SignupAsync(request, ct);
        }
        catch (SubscriptionTrialChangedException exception)
        {
            return TrialChanged(exception);
        }
        catch (HttpRequestException)
        {
            return Problem(statusCode: StatusCodes.Status502BadGateway, detail: "Não foi possível iniciar o pagamento. Tente novamente mais tarde.");
        }
        catch (TimeoutException)
        {
            return Problem(statusCode: StatusCodes.Status504GatewayTimeout, detail: "O início do pagamento excedeu o tempo limite. Tente novamente.");
        }
    }

    [AllowAnonymous]
    [EnableRateLimiting("subscription-complete")]
    [HttpPost("complete", Name = "SubscriptionComplete")]
    public async Task<IActionResult> Complete(SubscriptionCompleteRequest request, CancellationToken ct)
    {
        if (!Available) return NotFound();
        await service.CompleteAsync(request, ct);
        return NoContent();
    }

    [AllowAnonymous]
    [EnableRateLimiting("subscription-resend")]
    [HttpPost("resend", Name = "SubscriptionResend")]
    public async Task<IActionResult> Resend(SubscriptionResendRequest request, CancellationToken ct)
    {
        if (!Available) return NotFound();
        await service.ResendAsync(request, ct);
        return Accepted();
    }

    [Authorize(Policy = "ClinicAdmin")]
    [AllowDuringExpiredTrial]
    [HttpGet("current", Name = "SubscriptionCurrent")]
    public async Task<ActionResult<CurrentSubscriptionResponse>> Current(CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue("clinic_id"), out var id) || !TryGetUserId(out var userId)) return Forbid();
        var allowStripe = environment.IsDevelopment() || environment.IsEnvironment("Testing") || Available;
        return WithAvailability(await service.CurrentAsync(id, userId, allowStripe, ct));
    }

    private CurrentSubscriptionResponse WithAvailability(CurrentSubscriptionResponse result) => result with
    {
        PortalAvailable = Available && result.PortalAvailable,
        CheckoutAvailable = AcceptsNew && result.CheckoutAvailable,
        CheckoutPending = Available && result.CheckoutPending,
        Mode = Mode,
        TrialDays = AcceptsNew && result.CheckoutAvailable ? result.TrialDays : null,
        StripeTrial = Available ? result.StripeTrial : null
    };

    private ObjectResult TrialChanged(SubscriptionTrialChangedException exception)
    {
        var problem = ProblemDetailsFactory.CreateProblemDetails(HttpContext, StatusCodes.Status409Conflict, detail: exception.Message);
        problem.Extensions["code"] = "trial_changed";
        problem.Extensions["trialDays"] = exception.TrialDays;
        return new ObjectResult(problem) { StatusCode = StatusCodes.Status409Conflict };
    }

    [Authorize(Policy = "ClinicAdmin")]
    [EnableRateLimiting("subscription-checkout")]
    [AllowDuringExpiredTrial]
    [HttpPost("checkout", Name = "SubscriptionCheckout")]
    public async Task<ActionResult<SubscriptionCheckoutResponse>> Checkout(SubscriptionCheckoutRequest request, CancellationToken ct)
    {
        if (!AcceptsNew) return NotFound();
        if (!Guid.TryParse(User.FindFirstValue("clinic_id"), out var id) || !TryGetUserId(out var userId)) return Forbid();
        try
        {
            return await service.CheckoutAsync(id, userId, request, ct);
        }
        catch (SubscriptionTrialChangedException exception)
        {
            return TrialChanged(exception);
        }
        catch (SubscriptionConflictException exception)
        {
            return Problem(statusCode: StatusCodes.Status409Conflict, detail: exception.Message);
        }
        catch (HttpRequestException)
        {
            return Problem(statusCode: StatusCodes.Status502BadGateway, detail: "Não foi possível iniciar a contratação. Tente novamente mais tarde.");
        }
        catch (TimeoutException)
        {
            return Problem(statusCode: StatusCodes.Status504GatewayTimeout, detail: "A contratação excedeu o tempo limite. Tente novamente.");
        }
    }

    private bool TryGetUserId(out Guid userId) => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out userId);

    [Authorize(Policy = "ClinicAdmin")]
    [EnableRateLimiting("subscription-sync")]
    [AllowDuringExpiredTrial]
    [HttpPost("sync", Name = "SubscriptionSync")]
    public async Task<ActionResult<CurrentSubscriptionResponse>> Sync(CancellationToken ct)
    {
        if (!Available) return NotFound();
        if (!Guid.TryParse(User.FindFirstValue("clinic_id"), out var id) || !TryGetUserId(out var userId)) return Forbid();
        try
        {
            return WithAvailability(await service.SyncAsync(id, userId, ct));
        }
        catch (HttpRequestException)
        {
            return Problem(statusCode: StatusCodes.Status502BadGateway, detail: "Não foi possível atualizar a assinatura. Tente novamente mais tarde.");
        }
        catch (TimeoutException)
        {
            return Problem(statusCode: StatusCodes.Status504GatewayTimeout, detail: "A consulta da assinatura excedeu o tempo limite. Tente novamente.");
        }
    }

    [Authorize(Policy = "ClinicAdmin")]
    [EnableRateLimiting("subscription-portal")]
    [HttpPost("portal", Name = "SubscriptionPortal")]
    public async Task<ActionResult<SubscriptionPortalResponse>> Portal(CancellationToken ct)
    {
        if (!Available) return NotFound();
        if (!Guid.TryParse(User.FindFirstValue("clinic_id"), out var id)) return Forbid();
        try
        {
            return await service.PortalAsync(id, ct);
        }
        catch (HttpRequestException)
        {
            return Problem(statusCode: StatusCodes.Status502BadGateway, detail: "Não foi possível abrir o portal de assinatura. Tente novamente mais tarde.");
        }
        catch (TimeoutException)
        {
            return Problem(statusCode: StatusCodes.Status504GatewayTimeout, detail: "A abertura do portal de assinatura excedeu o tempo limite. Tente novamente.");
        }
    }

    [AllowAnonymous]
    [HttpPost("/webhooks/stripe/subscriptions", Name = "StripeSubscriptionWebhook")]
    [RequestSizeLimit(1024 * 1024)]
    public async Task<IActionResult> Webhook(CancellationToken ct)
    {
        if (!Available) return NotFound();
        using var reader = new StreamReader(Request.Body, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
        string body;
        try { body = await reader.ReadToEndAsync(ct); }
        catch (DecoderFallbackException) { return BadRequest(); }
        await service.HandleWebhookAsync(body, Request.Headers["Stripe-Signature"].ToString(), ct);
        return Ok();
    }
}
