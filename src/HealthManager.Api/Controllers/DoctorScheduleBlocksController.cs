using HealthManager.Application;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace HealthManager.Api.Controllers;

[ApiController]
[Authorize(Policy = "ClinicStaff")]
[Route("doctor-schedule-blocks")]
public sealed class DoctorScheduleBlocksController(DoctorScheduleBlockService blockService) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<PagedResult<DoctorScheduleBlockResponse>>> List([FromQuery] ScheduleBlockQuery query, CancellationToken cancellationToken)
        => Ok(await blockService.ListAsync(query, cancellationToken));

    [HttpPost]
    public async Task<ActionResult<DoctorScheduleBlockResponse>> Create([FromBody] CreateScheduleBlockRequest request, CancellationToken cancellationToken)
    {
        var response = await blockService.CreateAsync(request, cancellationToken);
        return CreatedAtAction(nameof(Create), new { id = response.Id }, response);
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        await blockService.DeleteAsync(id, cancellationToken);
        return NoContent();
    }
}
