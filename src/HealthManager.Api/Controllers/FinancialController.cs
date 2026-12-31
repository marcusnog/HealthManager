using HealthManager.Application;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace HealthManager.Api.Controllers;

[ApiController]
[Route("financial")]
public sealed class FinancialController(
    FinancialService financialService,
    ExpenseService expenseService,
    IPasswordHasher passwordHasher) : ControllerBase
{
    [HttpGet("receivables")]
    [Authorize(Policy = "FinanceReceivablesView")]
    public async Task<ActionResult<PagedReceivableResponse>> ListReceivables([FromQuery] FinancialQuery query, CancellationToken cancellationToken)
        => Ok(await financialService.ListReceivablesAsync(query, cancellationToken));

    [HttpPost("receivables/{id:guid}/delete")]
    [Authorize(Policy = "FinanceReceivablesManage")]
    [EnableRateLimiting("receivable-delete")]
    public async Task<IActionResult> DeleteReceivable(Guid id, [FromBody] DeleteReceivableRequest request, CancellationToken cancellationToken)
    {
        await financialService.DeleteReceivableAsync(id, request.AdminPassword, passwordHasher, cancellationToken);
        return NoContent();
    }

    [HttpGet("payments")]
    [Authorize(Policy = "FinanceReceivablesView")]
    public async Task<ActionResult<PagedResult<PaymentResponse>>> ListPayments([FromQuery] PaymentQuery query, CancellationToken cancellationToken)
        => Ok(await financialService.ListPaymentsAsync(query, cancellationToken));

    [HttpGet("patients/{patientId:guid}/credit")]
    [Authorize(Policy = "FinanceReceivablesManage")]
    public async Task<ActionResult<decimal>> PatientCredit(Guid patientId, CancellationToken cancellationToken)
        => Ok(await financialService.GetPatientCreditAsync(patientId, cancellationToken));

    [HttpPost("payments")]
    [Authorize(Policy = "FinanceReceivablesManage")]
    public async Task<ActionResult<PaymentResponse>> CreatePayment([FromBody] CreatePaymentRequest request, CancellationToken cancellationToken)
    {
        var response = await financialService.CreatePaymentAsync(request, cancellationToken);
        return CreatedAtAction(nameof(CreatePayment), new { id = response.Id }, response);
    }

    [HttpPost("receivables/manual")]
    [Authorize(Policy = "FinanceReceivablesManage")]
    public async Task<ActionResult<ReceivableResponse>> CreateManualReceivable([FromBody] CreateManualReceivableRequest request, CancellationToken cancellationToken)
    {
        var response = await financialService.CreateManualReceivableAsync(request, cancellationToken);
        return CreatedAtAction(nameof(CreateManualReceivable), new { id = response.Id }, response);
    }

    [HttpDelete("payments/{id:guid}")]
    [Authorize(Policy = "FinanceReceivablesManage")]
    public async Task<IActionResult> DeletePayment(Guid id, CancellationToken cancellationToken)
    {
        await financialService.DeletePaymentAsync(id, cancellationToken);
        return NoContent();
    }

    [HttpGet("expenses")]
    [Authorize(Policy = "FinancePayablesView")]
    public async Task<ActionResult<PagedResult<ExpenseResponse>>> ListExpenses([FromQuery] ExpenseQuery query, CancellationToken cancellationToken)
        => Ok(await expenseService.ListAsync(query, cancellationToken));

    [HttpPost("expenses")]
    [Authorize(Policy = "FinancePayablesManage")]
    public async Task<ActionResult<ExpenseResponse>> CreateExpense([FromBody] ExpenseRequest request, CancellationToken cancellationToken)
    {
        var response = await expenseService.CreateAsync(request, cancellationToken);
        return CreatedAtAction(nameof(CreateExpense), new { id = response.Id }, response);
    }

    [HttpPut("expenses/{id:guid}")]
    [Authorize(Policy = "FinancePayablesManage")]
    public async Task<ActionResult<ExpenseResponse>> UpdateExpense(Guid id, [FromBody] ExpenseRequest request, CancellationToken cancellationToken)
        => Ok(await expenseService.UpdateAsync(id, request, cancellationToken));

    [HttpDelete("expenses/{id:guid}")]
    [Authorize(Policy = "FinancePayablesManage")]
    public async Task<ActionResult> DeleteExpense(Guid id, CancellationToken cancellationToken)
    {
        await expenseService.DeleteAsync(id, cancellationToken);
        return NoContent();
    }

    [HttpGet("summary")]
    [Authorize(Policy = "FinanceSummaryView")]
    public async Task<ActionResult<FinancialSummaryResponse>> GetSummary([FromQuery] string? destinationBank, CancellationToken cancellationToken)
        => Ok(await expenseService.GetSummaryAsync(destinationBank, cancellationToken));

    [HttpGet("professional-settlements")]
    [Authorize(Policy = "FinanceSettlements")]
    public async Task<ActionResult<IReadOnlyList<ProfessionalSettlementResponse>>> ListProfessionalSettlements(CancellationToken cancellationToken)
        => Ok(await financialService.ListProfessionalSettlementsAsync(cancellationToken));

    [HttpPost("professional-settlements")]
    [Authorize(Policy = "FinanceSettlements")]
    public async Task<ActionResult<SettlementResponse>> SettleProfessional([FromBody] ProfessionalSettlementRequest request, CancellationToken cancellationToken)
        => Ok(await financialService.SettleProfessionalAsync(request, cancellationToken));

    [HttpPost("owner-settlements")]
    [Authorize(Policy = "FinanceSettlements")]
    public async Task<ActionResult<SettlementResponse>> SettleOwner([FromBody] OwnerSettlementRequest request, CancellationToken cancellationToken)
        => Ok(await financialService.SettleOwnerAsync(request, cancellationToken));
}


public sealed record DeleteReceivableRequest(string AdminPassword);
