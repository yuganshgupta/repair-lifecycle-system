
using System.Security.Claims;
using RepairSystem.Api.Evidence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Application.Services.RepairWorkflow;
using RepairSystem.Application.Services.ServiceManagement;

namespace RepairSystem.Api.Controllers;

[ApiController]
[Authorize(Roles = "Admin,Technician,Customer")]
[Route("api/repair-workflow/{complaintId:int:min(1)}")]
public sealed class RepairWorkflowController : ControllerBase
{
    private const long MaxFileBytes = 20L * 1024 * 1024;
    private const long MaxRequestBytes = 21L * 1024 * 1024;

    private readonly RepairWorkflowService _service;
    private readonly IWebHostEnvironment _environment;

    public RepairWorkflowController(
        RepairWorkflowService service,
        IWebHostEnvironment environment)
    {
        _service = service;
        _environment = environment;
    }

    private string StorageDirectory =>
        Path.Combine(
            _environment.ContentRootPath,
            "App_Data",
            "attachments");

    [HttpGet]
    public Task<IActionResult> Get(
        int complaintId,
        [FromServices] ServiceManagementService rates,
        CancellationToken ct)
    {
        return ExecuteAsync(async userId =>
        {
            var current = await rates.GetRatesAsync(ct);
            return Ok(await _service.GetAsync(complaintId, userId, current.InspectionFee, ct, current.LaborRate));
        });
    }

    [HttpPost("quote")]
    [Authorize(Roles = "Technician")]
    public Task<IActionResult> SubmitQuote(
        int complaintId,
        SubmitQuoteRequest request,
        [FromServices] ServiceManagementService rates,
        CancellationToken ct)
    {
        return ExecuteAsync(async userId =>
        {
            var current = await rates.GetRatesAsync(ct);
            return StatusCode(201, await _service.SubmitQuoteAsync(
                complaintId, userId, request, current.InspectionFee, ct, current.LaborRate));
        });
    }

    [HttpPost("decision")]
    [Authorize(Roles = "Customer")]
    public Task<IActionResult> DecideQuote(
        int complaintId,
        QuoteDecisionRequest request,
        CancellationToken ct)
    {
        return ExecuteAsync(async userId =>
            Ok(await _service.DecideQuoteAsync(
                complaintId, userId, request, ct)));
    }

    [HttpPost("attachments")]
    [Authorize(Roles = "Customer,Technician")]
    [RequestSizeLimit(MaxRequestBytes)]
    [RequestFormLimits(
        MultipartBodyLengthLimit = MaxFileBytes)]
    public Task<IActionResult> UploadAttachment(
        int complaintId,
        [FromQuery] int purpose,
        [FromForm] IFormFile file,
        CancellationToken ct)
    {
        return ExecuteAsync(async userId =>
        {
            if (file.Length <= 0 ||
                file.Length > MaxFileBytes)
            {
                return BadRequest(new
                {
                    message = "Maximum allowed file size is 20 MB."
                });
            }

            await using var input = file.OpenReadStream();

            var header = new byte[8];

            var read = await input.ReadAtLeastAsync(
                    header,
                    header.Length,
                    throwOnEndOfStream: false,
                    cancellationToken: ct);

            if (read != header.Length)
            {
                return BadRequest(new
                {
                    message = "Invalid image file."
                });
            }

            var contentType = PhotoFile.DetectContentType(header);
            if (contentType is null)
            {
                return BadRequest(new
                {
                    message = "Only JPEG and PNG images are accepted."
                });
            }

            var fileKey = Guid.NewGuid().ToString("N") +
                (contentType == "image/png" ? ".png" : ".jpg");

            var attachment = await _service.PrepareAttachmentAsync(
                complaintId, userId, purpose, fileKey, contentType, file.Length, ct);

            // Allocate at most the validated upload size, not an unbounded buffer.
            var bytes = new byte[(int)file.Length];
            header.CopyTo(bytes, 0);
            var remaining = bytes.Length - header.Length;
            var bytesRead = await input.ReadAtLeastAsync(bytes.AsMemory(header.Length),
                remaining, throwOnEndOfStream: false, cancellationToken: ct);
            if (bytesRead != remaining || await input.ReadAsync(new byte[1], ct) != 0)
            {
                return BadRequest(new { message = "Invalid file size." });
            }

            if (!await PhotoFile.IsDecodableAsync(bytes, contentType, ct))
            {
                return BadRequest(new
                {
                    message = "Upload a complete, single-frame JPEG or PNG (maximum 8192 pixels per side and 24 megapixels)."
                });
            }

            attachment.ImageData = bytes;
            var result = await _service.SaveAttachmentAsync(attachment, ct);
            return StatusCode(201, result);
        });
    }

    [HttpGet("attachments/{attachmentId:int:min(1)}")]
    public Task<IActionResult> DownloadAttachment(
        int complaintId,
        int attachmentId,
        CancellationToken ct)
    {
        return ExecuteAsync(async userId =>
        {
            var attachment = await _service.GetAttachmentAsync(
                complaintId, attachmentId, userId, ct);

            if (attachment.ImageData is { } bytes)
            {
                Response.Headers.CacheControl = "no-store";
                Response.Headers["X-Content-Type-Options"] = "nosniff";
                return File(bytes, attachment.ContentType);
            }

            // Existing files remain readable until an operator imports them.
            var key = attachment.FilePath;

            if (Path.GetFileName(key) != key ||
                !Guid.TryParseExact(
                    Path.GetFileNameWithoutExtension(key),
                    "N",
                    out _) ||
                Path.GetExtension(key) is not (".png" or ".jpg"))
            {
                return NotFound();
            }

            var path = Path.Combine(StorageDirectory, key);

            if (!System.IO.File.Exists(path))
            {
                return NotFound();
            }

            Response.Headers.CacheControl = "no-store";
            Response.Headers["X-Content-Type-Options"] = "nosniff";

            return PhysicalFile(path, attachment.ContentType);
        });
    }

    private async Task<IActionResult> ExecuteAsync(
        Func<int, Task<IActionResult>> operation)
    {
        if (!int.TryParse(
                User.FindFirst(ClaimTypes.NameIdentifier)?.Value,
                out var userId) ||
            userId <= 0)
        {
            return Unauthorized();
        }

        try
        {
            return await operation(userId);
        }
        catch (WorkflowException ex)
        {
            return ex.Error switch
            {
                WorkflowError.Invalid =>
                    BadRequest(new { message = ex.Message }),

                WorkflowError.Forbidden =>
                    StatusCode(403, new { message = ex.Message }),

                WorkflowError.NotFound =>
                    NotFound(new { message = ex.Message }),

                WorkflowError.Conflict =>
                    Conflict(new { message = ex.Message }),

                _ => StatusCode(500)
            };
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }
}
