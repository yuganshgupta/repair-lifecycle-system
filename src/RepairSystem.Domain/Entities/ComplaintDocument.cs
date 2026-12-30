using RepairSystem.Domain.Enums;

namespace RepairSystem.Domain.Entities;

/// <summary>
/// A customer-provided PDF document associated with a repair complaint.
/// Binary content is stored in SQL Server and is only retrieved after access checks.
/// </summary>
public sealed class ComplaintDocument
{
    public int ComplaintDocumentId { get; set; }

    public int ComplaintId { get; set; }
    public Complaint Complaint { get; set; } = null!;

    public int UploadedByUserId { get; set; }
    public User UploadedByUser { get; set; } = null!;

    public ComplaintDocumentType DocumentType { get; set; }

    /// <summary>Sanitized display name only; never used as a storage path.</summary>
    public string OriginalFileName { get; set; } = string.Empty;

    public string ContentType { get; set; } = "application/pdf";

    public long FileSizeBytes { get; set; }

    public byte[] FileData { get; set; } = Array.Empty<byte>();

    /// <summary>SHA-256 digest of the exact original uploaded bytes.</summary>
    public byte[] Sha256Checksum { get; set; } = Array.Empty<byte>();

    public DateTime UploadedAtUtc { get; set; } = DateTime.UtcNow;
}