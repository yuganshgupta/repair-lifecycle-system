using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Domain.Enums;

namespace RepairSystem.Application.Contracts.Reporting;

// Read-only models. No entity credentials or attachment bytes leave the listing APIs.
public sealed record ReportAccount(int UserId, UserRole Role, bool IsActive);

public sealed class ComplaintSearchRequest
{
    public string? Search { get; set; }
    public string? Status { get; set; }
    public int? TechnicianId { get; set; }
    public bool UnassignedOnly { get; set; }
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
    public string Sort { get; set; } = "newest";
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 20;
    // Optional sequential navigation. The original offset contract still works.
    public bool UseCursor { get; set; }
    public DateTimeOffset? AfterCreatedAt { get; set; }
    public int? AfterComplaintId { get; set; }
}

public sealed record ComplaintSearch(string? Search, ComplaintStatus? Status,
    int? TechnicianId, bool UnassignedOnly, DateTime? FromUtc, DateTime? BeforeUtc,
    bool NewestFirst, int Page, int PageSize, bool UseCursor = false,
    ComplaintCursor? Cursor = null);

public sealed record ComplaintCursor(DateTime CreatedAt, int ComplaintId);

public sealed record ComplaintListEntry(int ComplaintId, string TicketNumber,
    string CustomerName, int? TechnicianId, string? TechnicianName,
    string DeviceType, string DeviceBrand, string DeviceModel, string Status, DateTime CreatedAt);

public sealed record ComplaintSearchPage(int Page, int PageSize, int TotalCount,
    IReadOnlyList<ComplaintListEntry> Items, bool HasMore = false);

public sealed record StatusCount(string Status, int Count);
public sealed record TechnicianWorkload(int TechnicianId, string Name, int OpenComplaints);
public sealed record DashboardStatistics(IReadOnlyList<StatusCount> Statuses,
    int Total, int Open, int Completed, int Cancelled, int Unassigned,
    int WarrantyQuotations, int OutOfWarrantyQuotations, int PendingQuotations,
    int OpenDisputes, int ActiveTechnicians, IReadOnlyList<TechnicianWorkload> Workload);

public sealed record ReportHeader(int ComplaintId, string TicketNumber, string CustomerName,
    string? TechnicianName, string DeviceType, string DeviceBrand, string DeviceModel,
    string? SerialNumber, string IssueDescription, bool ClaimedWarranty, string Status,
    DateTime CreatedAt, DateTime UpdatedAt);
public sealed record ReportHistory(string? PreviousStatus, string NewStatus,
    string ChangedBy, DateTime ChangedAt);
public sealed record ReportEvidence(int AttachmentId, string Purpose, string UploadedBy,
    DateTime UploadedAt, long FileSizeBytes, bool HasStoredImage);
// Only used inside the API's PDF pipeline, never returned as JSON.
public sealed record ReportPhoto(int AttachmentId, AttachmentPurpose Purpose, DateTime UploadedAt, string ContentType, byte[] Bytes);
public sealed record RepairReport(ReportHeader Header, QuoteDto? Quote,
    string? QuotedBy, DateTime? QuoteCreatedAt, IReadOnlyList<ReportHistory> History,
    int HistoryCount, IReadOnlyList<ReportEvidence> Evidence, int EvidenceCount,
    IReadOnlyList<ReportPhoto> Photos, DateTime GeneratedAtUtc);
