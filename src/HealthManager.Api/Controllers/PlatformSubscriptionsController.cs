using HealthManager.Application;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace HealthManager.Api.Controllers;

[ApiController]
[Authorize(Policy = "PlatformAdminOnly")]
[Route("platform/subscriptions")]
public sealed class PlatformSubscriptionsController(PlatformSubscriptionsService service) : ControllerBase
{
    [HttpGet("trial-history", Name = "ListTrialHistory")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<TrialHistoryResponse>> TrialHistory(CancellationToken ct,
        [FromQuery] Guid? subscriptionId = null, [FromQuery] string? action = null,
        [FromQuery] string? search = null, [FromQuery] int page = 1)
    {
        if (InvalidFilters("subscriptionId", "action", "search", "page"))
            return BadRequest(new ProblemDetails { Status = 400, Detail = "Filtro ou página inválidos." });

        return await service.ListTrialHistoryAsync(subscriptionId, action, search, page, ct);
    }

    [HttpGet("{id:guid}/reminders", Name = "ListTrialReminders")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<TrialReminderHistory>> Reminders(Guid id, CancellationToken ct, [FromQuery] int page = 1)
        => Ok(await service.ListRemindersAsync(id, page, ct));

    [HttpPost("{id:guid}/reminders/{deliveryId:guid}/resend", Name = "ResendTrialReminder")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<TrialReminderQueued>> Resend(Guid id, Guid deliveryId,
        [FromBody] ResendTrialReminderRequest request, CancellationToken ct)
        => Accepted(await service.ResendReminderAsync(id, deliveryId, request, ct));

    [HttpPost("{id:guid}/trial", Name = "ManageLocalTrial")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<LocalTrialResult>> ManageTrial(Guid id, [FromBody] ManageLocalTrialRequest request, CancellationToken ct)
        => Ok(await service.ManageTrialAsync(id, request, ct));

    [HttpGet("expired-trials", Name = "ListExpiredTrials")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<ExpiredTrialsResponse>> ExpiredTrials(
        CancellationToken ct, [FromQuery] int? days = null, [FromQuery] string? from = null,
        [FromQuery] string? to = null, [FromQuery] string? search = null,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        if (InvalidFilters("days", "from", "to", "search", "page", "pageSize"))
            return BadRequest(new ProblemDetails { Status = 400, Detail = "Filtro ou paginação inválidos." });

        return await service.ListExpiredTrialsAsync(days, from, to, search, page, pageSize, ct);
    }

    [HttpGet("expiring-trials", Name = "ListExpiringTrials")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<ExpiringTrialsResponse>> ExpiringTrials(
        CancellationToken ct, [FromQuery] int days = 30, [FromQuery] string? search = null,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        if (InvalidFilters("days", "search", "page", "pageSize"))
            return BadRequest(new ProblemDetails { Status = 400, Detail = "Filtro ou paginação inválidos." });

        return await service.ListExpiringTrialsAsync(days, search, page, pageSize, ct);
    }

    [HttpGet(Name = "ListPlatformSubscriptions")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<PlatformSubscriptionsResponse>> List(
        CancellationToken ct,
        [FromQuery] string? stage = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? search = null,
        [FromQuery] string? plan = null,
        [FromQuery] string? status = null,
        [FromQuery] string? cycle = null)
    {
        if (InvalidFilters("stage", "page", "pageSize", "search", "plan", "status", "cycle"))
            return BadRequest(new ProblemDetails { Status = 400, Detail = "Filtro ou paginação inválidos." });

        return await service.ListAsync(stage, page, pageSize, ct, search, plan, status, cycle);
    }

    private bool InvalidFilters(params string[] names) =>
        names.Any(name => Request.Query.TryGetValue(name, out var values)
            && (values.Count != 1 || (name != "search" && string.IsNullOrWhiteSpace(values[0]))));
}
