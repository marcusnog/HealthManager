using HealthManager.Application;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace HealthManager.Api.Controllers;

[ApiController]
[Authorize(Policy = "ClinicAdmin")]
[Route("assistant")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AssistantController(ReportAssistantService assistant) : ControllerBase
{
    [HttpGet("status")]
    public AssistantStatus Status() => assistant.Status();

    [HttpPost("chat")]
    [EnableRateLimiting("report-assistant")]
    [RequestSizeLimit(64_000)]
    public Task<AssistantChatResponse> Chat(AssistantChatRequest request, CancellationToken ct) => assistant.ChatAsync(request, ct);
}
