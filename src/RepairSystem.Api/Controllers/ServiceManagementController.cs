using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Application.Contracts.ServiceManagement;
using RepairSystem.Application.Services.ServiceManagement;

namespace RepairSystem.Api.Controllers;

[ApiController]
[Authorize(Roles = "Admin,Customer")]
[Route("api/service-management")]
public sealed class ServiceManagementController(ServiceManagementService service) : ControllerBase
{
    [HttpGet("rates")]
    [Authorize(Roles = "Admin")]
    public Task<IActionResult> Rates(CancellationToken ct) => ExecuteAsync(async _ => Ok(await service.GetRatesAsync(ct)));

    [HttpPut("rates")]
    [Authorize(Roles = "Admin")]
    public Task<IActionResult> UpdateRates(UpdateServiceRatesRequest request, CancellationToken ct) =>
        ExecuteAsync(async id => Ok(await service.UpdateRatesAsync(id, request, ct)));

    [HttpGet("disputes")]
    [Authorize(Roles = "Admin")]
    public Task<IActionResult> List([FromQuery] int page = 1, CancellationToken ct = default) =>
        ExecuteAsync(async id => Ok(await service.ListAsync(id, page, ct)));

    [HttpGet("disputes/{complaintId:int:min(1)}")]
    public Task<IActionResult> Get(int complaintId, CancellationToken ct) => ExecuteAsync(async id =>
    {
        var dispute = await service.GetDisputeAsync(id, complaintId, ct);
        return dispute is null ? NoContent() : Ok(dispute);
    });

    [HttpPost("disputes/{complaintId:int:min(1)}")]
    [Authorize(Roles = "Customer")]
    public Task<IActionResult> Raise(int complaintId, RaiseDisputeRequest request, CancellationToken ct) =>
        ExecuteAsync(async id => StatusCode(201, await service.RaiseAsync(id, complaintId, request, ct)));

    [HttpPost("disputes/{complaintId:int:min(1)}/resolve")]
    [Authorize(Roles = "Admin")]
    public Task<IActionResult> Resolve(int complaintId, ResolveDisputeRequest request, CancellationToken ct) =>
        ExecuteAsync(async id => Ok(await service.ResolveAsync(id, complaintId, request, ct)));

    private async Task<IActionResult> ExecuteAsync(Func<int, Task<IActionResult>> action)
    {
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) || id <= 0) return Unauthorized();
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
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
    }
}
