
using RepairSystem.Domain.Entities;

namespace RepairSystem.Application.Interfaces.RepairWorkflow;

public interface IRepairWorkflowRepository
{
    Task<User?> GetUserAsync(
        int userId, CancellationToken ct);

    Task<Complaint?> GetComplaintAsync(
        int complaintId, CancellationToken ct, bool track = true);

    Task<Quote?> GetQuoteAsync(
        int complaintId, CancellationToken ct);

    Task<IReadOnlyList<Attachment>> GetAttachmentsAsync(
        int complaintId, CancellationToken ct);

    // Lists metadata only; binary data is loaded for one authorized attachment.
    Task<Attachment?> GetAttachmentAsync(
        int complaintId, int attachmentId, CancellationToken ct);

    Task SaveQuoteChangeAsync(
        Quote quote,
        bool isNew,
        ComplaintStatusHistory history,
        BusinessActivityEvent activity,
        CancellationToken ct);

    Task ExecuteAttachmentWriteAsync(Func<Task> operation, CancellationToken ct);

    Task AddAttachmentAsync(
        Attachment attachment, CancellationToken ct);
}
