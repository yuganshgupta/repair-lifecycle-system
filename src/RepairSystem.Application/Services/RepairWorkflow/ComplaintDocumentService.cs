using System.Security.Cryptography;
using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Application.Interfaces.RepairWorkflow;
using RepairSystem.Domain.Constants;
using RepairSystem.Domain.Entities;
using RepairSystem.Domain.Enums;

namespace RepairSystem.Application.Services.RepairWorkflow;

/// <summary>
/// Authorization, integrity and persistence orchestration for purchase invoices.
/// PDF structure is validated by the API's PdfPig validator before this service is called.
/// </summary>
public sealed class ComplaintDocumentService
{
    private const string PdfContentType = "application/pdf";

    private readonly IRepairWorkflowRepository _workflowRepository;
    private readonly IComplaintDocumentRepository _documentRepository;

    public ComplaintDocumentService(
        IRepairWorkflowRepository workflowRepository,
        IComplaintDocumentRepository documentRepository)
    {
        _workflowRepository = workflowRepository;
        _documentRepository = documentRepository;
    }

    public async Task<IReadOnlyList<PurchaseInvoiceDocumentDto>> GetDocumentsAsync(
        int complaintId,
        int userId,
        CancellationToken ct)
    {
        await GetAuthorizedContextAsync(complaintId, userId, ct);

        return await _documentRepository.GetComplaintDocumentsAsync(
            complaintId, ct);
    }

    /// <summary>
    /// Checks that an active customer owns the complaint before the API buffers
    /// the upload or invokes the PDF parser. Authorization is repeated before persistence.
    /// </summary>
    public async Task AuthorizePurchaseInvoiceUploadAsync(
        int complaintId,
        int userId,
        CancellationToken ct)
    {
        var (actor, _) = await GetAuthorizedContextAsync(complaintId, userId, ct);
        RequireCustomerUploader(actor);
    }

    public async Task<PurchaseInvoiceDocumentDto> UploadPurchaseInvoiceAsync(
        int complaintId,
        int userId,
        string originalFileName,
        byte[] fileData,
        CancellationToken ct)
    {
        var (actor, _) = await GetAuthorizedContextAsync(complaintId, userId, ct);
        RequireCustomerUploader(actor);

        if (fileData is null || fileData.Length == 0 ||
            fileData.LongLength > UploadLimits.MaxFileBytes)
        {
            throw Invalid("The purchase invoice must be a non-empty PDF no larger than 5 MB (5,000,000 bytes).");
        }

        if (!IsSafePdfFileName(originalFileName))
        {
            throw Invalid("Provide a valid PDF filename no longer than 255 characters.");
        }

        if (!HasPdfHeader(fileData))
            throw Invalid("The uploaded file is not a PDF document.");

        var document = new ComplaintDocument
        {
            ComplaintId = complaintId,
            UploadedByUserId = userId,
            DocumentType = ComplaintDocumentType.PurchaseInvoice,
            OriginalFileName = originalFileName,
            ContentType = PdfContentType,
            FileSizeBytes = fileData.LongLength,
            // The controller owns this bounded byte array and does not mutate it after validation.
            FileData = fileData,
            Sha256Checksum = SHA256.HashData(fileData),
            UploadedAtUtc = DateTime.UtcNow
        };

        // Recheck ownership inside the serializable transaction so a stale
        // request cannot write after the complaint/account has changed.
        // Reuse the workflow repository's established serializable write wrapper.
        await _workflowRepository.ExecuteAttachmentWriteAsync(async () =>
        {
            var (currentActor, _) = await GetAuthorizedContextAsync(
                complaintId, userId, ct);
            RequireCustomerUploader(currentActor);
            await _documentRepository.AddComplaintDocumentAsync(document, ct);
        }, ct);

        return Map(document);
    }

    public async Task<ComplaintDocument> GetDocumentAsync(
        int complaintId,
        int documentId,
        int userId,
        CancellationToken ct)
    {
        await GetAuthorizedContextAsync(complaintId, userId, ct);

        var document = await _documentRepository.GetComplaintDocumentAsync(
            complaintId, documentId, ct);

        if (document is null ||
            document.DocumentType != ComplaintDocumentType.PurchaseInvoice)
        {
            throw new WorkflowException(WorkflowError.NotFound,
                "Purchase invoice not found.");
        }

        var checksum = document.Sha256Checksum;
        if (!string.Equals(document.ContentType, PdfContentType, StringComparison.Ordinal) ||
            document.FileData is null ||
            document.FileData.LongLength != document.FileSizeBytes ||
            document.FileSizeBytes <= 0 ||
            document.FileSizeBytes > UploadLimits.MaxFileBytes ||
            checksum is null || checksum.Length != 32 ||
            !CryptographicOperations.FixedTimeEquals(
                checksum, SHA256.HashData(document.FileData)))
        {
            throw new InvalidDataException(
                $"Purchase invoice {documentId} failed its stored integrity check.");
        }

        return document;
    }

    private async Task<(User Actor, Complaint Complaint)> GetAuthorizedContextAsync(
        int complaintId,
        int userId,
        CancellationToken ct)
    {
        var actor = await _workflowRepository.GetUserAsync(userId, ct);
        if (actor is null || !actor.IsActive)
            throw new WorkflowException(WorkflowError.Forbidden,
                "Your account is not active.");

        // Use a fresh no-tracking read. This also matters for the upload recheck
        // performed inside the serializable document-write transaction.
        var complaint = await _workflowRepository.GetComplaintAsync(
            complaintId, ct, track: false);

        if (complaint is null)
            throw new WorkflowException(WorkflowError.NotFound,
                "Complaint not found.");

        var allowed = actor.Role switch
        {
            UserRole.Admin => true,
            UserRole.Customer => complaint.CustomerId == userId,
            UserRole.Technician => complaint.AssignedTechnicianId == userId,
            _ => false
        };

        if (!allowed)
            throw new WorkflowException(WorkflowError.NotFound,
                "Complaint not found.");

        return (actor, complaint);
    }

    private static void RequireCustomerUploader(User actor)
    {
        if (actor.Role != UserRole.Customer)
            throw new WorkflowException(WorkflowError.Forbidden,
                "Only the customer who owns the complaint can upload its purchase invoice.");
    }

    private static bool IsSafePdfFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length is < 5 or > 255 ||
            !fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var stem = fileName[..^4];
        return !string.IsNullOrWhiteSpace(stem) &&
               fileName.All(character =>
                   !char.IsControl(character) && character is not ('/' or '\\'));
    }

    private static bool HasPdfHeader(byte[] bytes)
    {
        ReadOnlySpan<byte> marker = "%PDF-"u8;
        var length = Math.Min(bytes.Length, 1024);
        return bytes.AsSpan(0, length).IndexOf(marker) >= 0;
    }

    private static PurchaseInvoiceDocumentDto Map(ComplaintDocument document) => new(
        document.ComplaintDocumentId,
        document.ComplaintId,
        document.OriginalFileName,
        document.ContentType,
        document.FileSizeBytes,
        document.UploadedAtUtc,
        Convert.ToHexString(document.Sha256Checksum));

    private static WorkflowException Invalid(string message) =>
        new(WorkflowError.Invalid, message);
}
