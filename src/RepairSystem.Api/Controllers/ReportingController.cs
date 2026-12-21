using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RepairSystem.Api.Reporting;
using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Application.Contracts.Reporting;
using RepairSystem.Application.Services.Reporting;

namespace RepairSystem.Api.Controllers;

[ApiController]
[Authorize(Roles = "Admin,Technician,Customer")]
[Route("api/reporting")]
public sealed class ReportingController(ReportingService service, RepairReportPdf pdf) : ControllerBase
{
    // Bound the full PDF operation, including loading selected large photo bytes.
    // A busy report endpoint fails promptly rather than accumulating an unbounded queue.
    private static readonly SemaphoreSlim ReportSlot = new(1, 1);

    [HttpGet("statistics")]
    [Authorize(Roles = "Admin")]
    public Task<IActionResult> Statistics(CancellationToken ct) =>
        ExecuteAsync(async id => Ok(await service.GetStatisticsAsync(id, ct)));

    [HttpGet("complaints")]
    public Task<IActionResult> Search([FromQuery] ComplaintSearchRequest request, CancellationToken ct) =>
        ExecuteAsync(async id => Ok(await service.SearchAsync(id, request, ct)));

    [HttpGet("complaints/{complaintId:int:min(1)}/pdf")]
    public Task<IActionResult> Download(int complaintId, CancellationToken ct) => ExecuteAsync(async id =>
    {
        if (!await ReportSlot.WaitAsync(0, ct))
            return StatusCode(StatusCodes.Status429TooManyRequests, new { message = "A report is being generated. Please retry shortly." });
        try
        {
            var report = await service.GetReportAsync(id, complaintId, ct);
            var bytes = pdf.Render(report, ct);
            return File(bytes, "application/pdf", $"repair-report-{complaintId}.pdf");
        }
        finally { ReportSlot.Release(); }
    });

    private async Task<IActionResult> ExecuteAsync(Func<int, Task<IActionResult>> action)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) || id <= 0)
            return Unauthorized();
        try { return await action(id); }
        catch (WorkflowException ex)
        {
            return ex.Error switch
            {
                WorkflowError.Invalid => BadRequest(new { message = ex.Message }),
                WorkflowError.Forbidden => StatusCode(403, new { message = ex.Message }),
                WorkflowError.NotFound => NotFound(new { message = ex.Message }),
                WorkflowError.Conflict => Conflict(new { message = ex.Message }),
                _ => StatusCode(500)
            };
        }
    }
}
