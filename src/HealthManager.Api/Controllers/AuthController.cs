using System.Security.Claims;
using HealthManager.Application;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace HealthManager.Api.Controllers;

[ApiController]
[Route("auth")]
public sealed class AuthController(AuthService authService) : ControllerBase
{
    [Authorize(Policy = "ClinicStaff")]
    [HttpGet("clinic-access")]
    public async Task<ActionResult<ClinicAccessResponse>> ClinicAccess(
        [FromServices] ClinicAccessService access, [FromServices] SubscriptionService subscriptions,
        [FromServices] IWebHostEnvironment environment, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!Guid.TryParse(User.FindFirstValue("clinic_id"), out var clinicId))
            return Forbid();
        var result = await access.CheckAsync(clinicId, ct);
        // Reported here only: ClinicAccessService also guards /subscriptions, the Admin's way out of this restriction.
        if (!result.Blocked && subscriptions.Enabled && await subscriptions.IsRestrictedAsync(clinicId, ct))
            result = result with { Blocked = true, TrialEndsAt = null, TrialReminderDays = null };
        return Ok(result with { CanManageSubscription = result.Blocked && User.IsInRole("Admin") && SubscriptionBilling.Available(environment, subscriptions) });
    }

    [AllowAnonymous]
    [HttpPost("login")]
    public async Task<ActionResult<AuthResponse>> Login([FromBody] LoginRequest request, CancellationToken cancellationToken)
        => Ok(await authService.LoginAsync(request, Request.Headers.UserAgent.ToString(), cancellationToken));

    [AllowAnonymous]
    [HttpPost("refresh")]
    public async Task<ActionResult<AuthResponse>> Refresh([FromBody] RefreshTokenRequest request, CancellationToken cancellationToken)
        => Ok(await authService.RefreshAsync(request, Request.Headers.UserAgent.ToString(), cancellationToken));

    [Authorize]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout([FromBody] RefreshTokenRequest request, CancellationToken cancellationToken)
    {
        await authService.LogoutAsync(request, cancellationToken);
        return NoContent();
    }

    [Authorize]
    [HttpPost("change-password")]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest request, CancellationToken cancellationToken)
    {
        var userId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        await authService.ChangePasswordAsync(userId, request, cancellationToken);
        return NoContent();
    }
}

