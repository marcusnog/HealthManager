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
    private bool SandboxEnabled => (environment.IsDevelopment() || environment.IsEnvironment("Testing") || environment.IsStaging()) && service.Enabled;

    [AllowAnonymous]
    [HttpGet("availability", Name = "SubscriptionAvailability")]
    public SubscriptionAvailabilityResponse Availability() => new(SandboxEnabled);

    [AllowAnonymous]
    [EnableRateLimiting("subscription-signup")]
    [HttpPost("signups", Name = "SubscriptionSignup")]
    public async Task<ActionResult<SubscriptionSignupResponse>> Signup(SubscriptionSignupRequest request, CancellationToken ct)
    {
        if (!SandboxEnabled) return NotFound();
        return await service.SignupAsync(request, ct);
    }

    [AllowAnonymous]
    [EnableRateLimiting("subscription-complete")]
    [HttpPost("complete", Name = "SubscriptionComplete")]
    public async Task<IActionResult> Complete(SubscriptionCompleteRequest request, CancellationToken ct)
    {
        if (!SandboxEnabled) return NotFound();
        await service.CompleteAsync(request, ct);
        return NoContent();
    }

    [AllowAnonymous]
    [EnableRateLimiting("subscription-resend")]
    [HttpPost("resend", Name = "SubscriptionResend")]
    public async Task<IActionResult> Resend(SubscriptionResendRequest request, CancellationToken ct)
    {
        if (!SandboxEnabled) return NotFound();
        await service.ResendAsync(request, ct);
        return Accepted();
    }

    [Authorize(Policy = "ClinicAdmin")]
    [HttpGet("current", Name = "SubscriptionCurrent")]
    public async Task<ActionResult<CurrentSubscriptionResponse>> Current(CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue("clinic_id"), out var id)) return Forbid();
        var allowStripe = environment.IsDevelopment() || environment.IsEnvironment("Testing") || SandboxEnabled;
        var result = await service.CurrentAsync(id, allowStripe, ct);
        return result with { PortalAvailable = SandboxEnabled && result.PortalAvailable };
    }

    [Authorize(Policy = "ClinicAdmin")]
    [EnableRateLimiting("subscription-sync")]
    [HttpPost("sync", Name = "SubscriptionSync")]
    public async Task<ActionResult<CurrentSubscriptionResponse>> Sync(CancellationToken ct)
    {
        if (!SandboxEnabled) return NotFound();
        if (!Guid.TryParse(User.FindFirstValue("clinic_id"), out var id)) return Forbid();
        try
        {
            return await service.SyncAsync(id, ct);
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
    [HttpPost("portal", Name = "SubscriptionPortal")]
    public async Task<ActionResult<SubscriptionPortalResponse>> Portal(CancellationToken ct)
    {
        if (!SandboxEnabled) return NotFound();
        if (!Guid.TryParse(User.FindFirstValue("clinic_id"), out var id)) return Forbid();
        return await service.PortalAsync(id, ct);
    }

    [AllowAnonymous]
    [HttpPost("/webhooks/stripe/subscriptions", Name = "StripeSubscriptionWebhook")]
    [RequestSizeLimit(1024 * 1024)]
    public async Task<IActionResult> Webhook(CancellationToken ct)
    {
        if (!SandboxEnabled) return NotFound();
        using var reader = new StreamReader(Request.Body, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
        string body;
        try { body = await reader.ReadToEndAsync(ct); }
        catch (DecoderFallbackException) { return BadRequest(); }
        await service.HandleWebhookAsync(body, Request.Headers["Stripe-Signature"].ToString(), ct);
        return Ok();
    }
}
