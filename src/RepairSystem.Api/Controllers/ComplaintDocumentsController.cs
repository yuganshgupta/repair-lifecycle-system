using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RepairSystem.Api.Validation;
using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Application.Services.RepairWorkflow;
using RepairSystem.Domain.Constants;

namespace RepairSystem.Api.Controllers;

[ApiController]
[Authorize(Roles = "Admin,Technician,Customer")]
[Route("api/repair-workflow/{complaintId:int:min(1)}/documents")]
public sealed class ComplaintDocumentsController : ControllerBase
{
    private readonly ComplaintDocumentService _service;
    private readonly IPurchaseInvoicePdfValidator _pdfValidator;

    public ComplaintDocumentsController(
        ComplaintDocumentService service,
        IPurchaseInvoicePdfValidator pdfValidator)
    {
        _service = service;
        _pdfValidator = pdfValidator;
    }

    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<PurchaseInvoiceDocumentDto>), StatusCodes.Status200OK)]
    public Task<IActionResult> GetDocuments(
        int complaintId, CancellationToken ct) => ExecuteAsync(async userId =>
    {
        var documents = await _service.GetDocumentsAsync(complaintId, userId, ct);
        return Ok(documents);
    });

    [HttpPost("purchase-invoice")]
    [Authorize(Roles = "Customer")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(UploadLimits.MaxMultipartRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = UploadLimits.MaxMultipartRequestBytes)]
    [ProducesResponseType(typeof(PurchaseInvoiceDocumentDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public Task<IActionResult> UploadPurchaseInvoice(
        int complaintId,
        [FromForm] IFormFile? file,
        CancellationToken ct) => ExecuteAsync(async userId =>
    {
        if (file is null || file.Length <= 0 ||
            file.Length > UploadLimits.MaxFileBytes)
        {
            return BadRequest(new
            {
                message = "The purchase invoice must be a non-empty PDF no larger than 5 MB (5,000,000 bytes)."
            });
        }

        var safeFileName = SanitizeFileName(file.FileName);
        if (safeFileName is null)
            return BadRequest(new { message = "Upload a PDF file with a .pdf filename." });

        // Reject inactive users, non-owners and unauthorized complaint access before
        // allocating the upload buffer or invoking the PDF parser.
        await _service.AuthorizePurchaseInvoiceUploadAsync(complaintId, userId, ct);

        var bytes = await ReadBoundedAsync(file, ct);
        if (bytes is null)
            return BadRequest(new { message = "The uploaded file size did not match the received data or exceeded 5 MB." });

        if (!_pdfValidator.IsValidPdf(bytes))
            return BadRequest(new { message = "The uploaded file is not a complete, readable, non-encrypted PDF." });

        var result = await _service.UploadPurchaseInvoiceAsync(
            complaintId, userId, safeFileName, bytes, ct);

        return CreatedAtAction(
            nameof(DownloadDocument),
            new { complaintId, documentId = result.ComplaintDocumentId },
            result);
    });

    [HttpGet("{documentId:int:min(1)}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public Task<IActionResult> DownloadDocument(
        int complaintId,
        int documentId,
        CancellationToken ct) => ExecuteAsync(async userId =>
    {
        var document = await _service.GetDocumentAsync(
            complaintId, documentId, userId, ct);

        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Content-Security-Policy"] = "sandbox";

        // File(..., downloadName) emits Content-Disposition: attachment and
        // safely encodes the server-sanitized display name.
        return File(document.FileData, "application/pdf", document.OriginalFileName);
    });

    private async Task<IActionResult> ExecuteAsync(
        Func<int, Task<IActionResult>> operation)
    {
        if (!int.TryParse(
                User.FindFirst(ClaimTypes.NameIdentifier)?.Value,
                out var userId) || userId <= 0)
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
                WorkflowError.NotFound =>
                    NotFound(new { message = ex.Message }),
                WorkflowError.Forbidden =>
                    StatusCode(StatusCodes.Status403Forbidden, new { message = ex.Message }),
                WorkflowError.Conflict =>
                    Conflict(new { message = ex.Message }),
                _ => StatusCode(StatusCodes.Status500InternalServerError)
            };
        }
        catch (InvalidDataException)
        {
            return StatusCode(StatusCodes.Status500InternalServerError,
                new { message = "The stored purchase invoice failed its integrity check." });
        }
    }

    private static async Task<byte[]?> ReadBoundedAsync(
        IFormFile file, CancellationToken ct)
    {
        if (file.Length <= 0 || file.Length > UploadLimits.MaxFileBytes)
            return null;

        // Allocate exactly once, after validating the declared size. The API also
        // checks the actual stream length so a dishonest Content-Length is rejected.
        var bytes = new byte[(int)file.Length];
        await using var input = file.OpenReadStream();
        var offset = 0;

        while (offset < bytes.Length)
        {
            var read = await input.ReadAsync(bytes.AsMemory(offset), ct);
            if (read == 0)
                return null;
            offset += read;
        }

        var extra = new byte[1];
        if (await input.ReadAsync(extra.AsMemory(), ct) != 0)
            return null;

        return bytes;
    }

    private static string? SanitizeFileName(string? submittedName)
    {
        if (string.IsNullOrWhiteSpace(submittedName))
            return null;

        // Normalize both separator styles regardless of the server OS.
        var leaf = submittedName.Replace('\\', '/');
        leaf = leaf[(leaf.LastIndexOf('/') + 1)..];

        // Remove control characters before checking the extension and stem.
        leaf = new string(leaf.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        if (leaf.Length <= 4 ||
            !leaf.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var stem = leaf[..^4].Trim();
        if (stem.Length == 0)
            return null;

        // Keep the display name within nvarchar(255), without cutting a UTF-16
        // surrogate pair at the truncation boundary.
        const int maximumStemLength = 255 - 4;
        if (stem.Length > maximumStemLength)
        {
            var safeLength = maximumStemLength;
            if (char.IsHighSurrogate(stem[safeLength - 1]) &&
                char.IsLowSurrogate(stem[safeLength]))
            {
                safeLength--;
            }

            stem = stem[..safeLength];
        }

        return stem + ".pdf";
    }
}
