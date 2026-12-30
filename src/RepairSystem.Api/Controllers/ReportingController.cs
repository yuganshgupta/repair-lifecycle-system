using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RepairSystem.Api.Reporting;
using RepairSystem.Application.Contracts.Reporting;
using RepairSystem.Application.Services.Reporting;

namespace RepairSystem.Api.Controllers;

[ApiController]
[Authorize(Roles = "Admin,Technician,Customer")]
[Route("api/reporting")]
public sealed class ReportingController(
    ReportingService service,
    RepairReportPdf pdf,
    ReportGenerationGate reportGate) : ControllerBase
{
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
        // The permit covers both report retrieval (including selected photo bytes) and rendering.
        // The lease is request-owned and is always released on success, cancellation or failure.
        using var lease = await reportGate.TryEnterAsync(ct);
        if (lease is null)
        {
            Response.Headers["Retry-After"] = ReportGenerationGate.RetryAfterSeconds.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new { message = "Report generation is at capacity. Please retry shortly." });
        }

        var report = await service.GetReportAsync(id, complaintId, ct);
        var bytes = pdf.Render(report, ct);
        return File(bytes, "application/pdf", $"repair-report-{complaintId}.pdf");
    });

    private async Task<IActionResult> ExecuteAsync(Func<int, Task<IActionResult>> action)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) || id <= 0)
            return Unauthorized();
        return await action(id);
    }
}