using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Domain.Entities;

namespace RepairSystem.Application.Interfaces.RepairWorkflow;

public interface IComplaintDocumentRepository
{
    /// <summary>Returns metadata only; implementations must not select FileData.</summary>
    Task<IReadOnlyList<PurchaseInvoiceDocumentDto>> GetComplaintDocumentsAsync(
        int complaintId, CancellationToken ct);

    /// <summary>Loads binary data for one document belonging to the complaint.</summary>
    Task<ComplaintDocument?> GetComplaintDocumentAsync(
        int complaintId, int documentId, CancellationToken ct);

    Task AddComplaintDocumentAsync(
        ComplaintDocument document, CancellationToken ct);
}
