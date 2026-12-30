namespace RepairSystem.Application.Contracts.RepairWorkflow;

/// <summary>
/// Metadata for a customer-provided purchase invoice. Binary content is never
/// included in list responses.
/// </summary>
public sealed record PurchaseInvoiceDocumentDto(
    int ComplaintDocumentId,
    int ComplaintId,
    string OriginalFileName,
    string ContentType,
    long FileSizeBytes,
    DateTime UploadedAtUtc,
    string Sha256Checksum);
