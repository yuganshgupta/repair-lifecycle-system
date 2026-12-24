
namespace RepairSystem.Application.Contracts.RepairWorkflow;

public sealed record QuoteLineRequest(
    int ItemType,
    string Description,
    int Quantity,
    decimal UnitPrice);

public sealed record SubmitQuoteRequest(
    string DiagnosticFindings,
    bool? IsWarrantyValid,
    string? WarrantyRejectionReason,
    List<QuoteLineRequest> Items,
    decimal? ExpectedInspectionFee = null);

public sealed record QuoteDecisionRequest(
    bool? Accept,
    string? Reason);

public sealed record QuoteLineDto(
    string ItemType,
    string Description,
    int Quantity,
    decimal UnitPrice,
    decimal TotalPrice);

public sealed record QuoteDto(
    int QuoteId,
    string DiagnosticFindings,
    bool IsWarrantyValid,
    string? WarrantyRejectionReason,
    decimal InspectionFee,
    decimal InspectionFeeDue,
    decimal EstimatedTotalCost,
    string CustomerDecision,
    string? DecisionReason,
    DateTime? DecisionTimestamp,
    IReadOnlyList<QuoteLineDto> Items);

public sealed record EvidenceDto(
    int AttachmentId,
    string Purpose,
    long FileSizeBytes,
    DateTime UploadedAt,
    string? ContentType = null,
    int? ImageWidth = null,
    int? ImageHeight = null,
    string? Sha256Checksum = null,
    string? ImageOrientation = null);

public sealed record RepairWorkflowDto(
    int ComplaintId,
    string TicketNumber,
    string Status,
    decimal ConfiguredInspectionFee,
    QuoteDto? Quote,
    IReadOnlyList<EvidenceDto> Attachments,
    decimal? ConfiguredLaborRate = null,
    bool ClaimedWarranty = false);

public enum WorkflowError
{
    Invalid,
    Forbidden,
    NotFound,
    Conflict
}

public sealed class WorkflowException : Exception
{
    public WorkflowError Error { get; }

    public WorkflowException(
        WorkflowError error,
        string message) : base(message)
    {
        Error = error;
    }
}
