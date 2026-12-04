using HealthManager.Application;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace HealthManager.Api.Controllers;

[ApiController]
[Authorize(Policy = "ClinicStaff")]
[Route("appointments")]
public sealed class AppointmentsController(AppointmentService appointmentService) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<PagedResult<AppointmentResponse>>> List([FromQuery] AppointmentQuery query, CancellationToken cancellationToken)
        => Ok(await appointmentService.ListAsync(query, cancellationToken));

    [HttpPost]
    public async Task<ActionResult<AppointmentResponse>> Create([FromBody] CreateAppointmentRequest request, CancellationToken cancellationToken)
    {
        if (request.Payments is { Count: > 0 } && !User.HasClaim("permission", HealthManager.Domain.Permissions.FinanceReceivablesManage))
            return Forbid();
        var response = await appointmentService.CreateAsync(request, cancellationToken);
        return CreatedAtAction(nameof(Create), new { id = response.Id }, response);
    }

    [HttpPost("group")]
    public async Task<ActionResult<IReadOnlyList<AppointmentResponse>>> CreateGroup([FromBody] CreateGroupAppointmentRequest request, CancellationToken cancellationToken)
        => StatusCode(StatusCodes.Status201Created, await appointmentService.CreateGroupAsync(request, cancellationToken));

    [HttpPatch("{id:guid}")]
    public async Task<ActionResult<AppointmentResponse>> Update(Guid id, [FromBody] UpdateAppointmentRequest request, CancellationToken cancellationToken)
        => Ok(await appointmentService.UpdateAsync(id, request, cancellationToken));

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        await appointmentService.DeleteAsync(id, cancellationToken);
        return NoContent();
    }

    [HttpPatch("{id:guid}/status")]
    public async Task<ActionResult<AppointmentResponse>> UpdateStatus(Guid id, [FromBody] UpdateAppointmentStatusRequest request, CancellationToken cancellationToken)
        => Ok(await appointmentService.UpdateStatusAsync(id, request, cancellationToken));

    [HttpPost("{id:guid}/confirm")]
    public async Task<ActionResult<AppointmentResponse>> Confirm(Guid id, CancellationToken cancellationToken)
        => Ok(await appointmentService.ConfirmAsync(id, cancellationToken));

    [HttpPost("{id:guid}/cancel")]
    public async Task<ActionResult<AppointmentResponse>> Cancel(Guid id, CancellationToken cancellationToken)
        => Ok(await appointmentService.CancelAsync(id, cancellationToken));

    [HttpPost("{id:guid}/in-progress")]
    public async Task<ActionResult<AppointmentResponse>> MarkInProgress(Guid id, CancellationToken cancellationToken)
        => Ok(await appointmentService.MarkInProgressAsync(id, cancellationToken));

    [HttpPost("{id:guid}/complete")]
    public async Task<ActionResult<AppointmentResponse>> Complete(Guid id, CancellationToken cancellationToken)
        => Ok(await appointmentService.CompleteAsync(id, cancellationToken));

    [HttpPost("{id:guid}/no-show")]
    public async Task<ActionResult<AppointmentResponse>> MarkNoShow(Guid id, CancellationToken cancellationToken)
        => Ok(await appointmentService.MarkNoShowAsync(id, cancellationToken));
}

