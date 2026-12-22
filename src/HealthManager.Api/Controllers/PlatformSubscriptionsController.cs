using HealthManager.Application;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace HealthManager.Api.Controllers;

[ApiController]
[Authorize(Policy = "PlatformAdminOnly")]
[Route("platform/subscriptions")]
public sealed class PlatformSubscriptionsController(PlatformSubscriptionsService service) : ControllerBase
{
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
        foreach (var name in new[] { "stage", "page", "pageSize", "search", "plan", "status", "cycle" })
        {
            if (Request.Query.TryGetValue(name, out var values) && (values.Count != 1 || (name != "search" && string.IsNullOrWhiteSpace(values[0]))))
                return BadRequest(new ProblemDetails { Status = StatusCodes.Status400BadRequest, Detail = "Filtro ou paginação inválidos." });
        }
        return await service.ListAsync(stage, page, pageSize, ct, search, plan, status, cycle);
    }
}
