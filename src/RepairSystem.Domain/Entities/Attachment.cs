using RepairSystem.Domain.Enums;

namespace RepairSystem.Domain.Entities;

public class Attachment
{
    public int AttachmentId { get; set; }

    public int ComplaintId { get; set; }
    public Complaint Complaint { get; set; } = null!;

    public int UploadedByUserId { get; set; }
    public User UploadedByUser { get; set; } = null!;

    public AttachmentPurpose Purpose { get; set; }

    public string FilePath { get; set; } = string.Empty;

    // Null only for legacy filesystem evidence.
    public byte[]? ImageData { get; set; }

    // Nullable for photographs stored before metadata verification was introduced.
    public int? ImageWidth { get; set; }
    public int? ImageHeight { get; set; }
    public string? ImageOrientation { get; set; }
    public byte[]? Sha256Checksum { get; set; }

    public long FileSizeBytes { get; set; }

    public string ContentType { get; set; } = string.Empty;

    public DateTime UploadedAt { get; set; } = DateTime.UtcNow;
}