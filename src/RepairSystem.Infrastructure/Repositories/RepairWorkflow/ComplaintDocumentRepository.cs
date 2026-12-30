using Microsoft.EntityFrameworkCore;
using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Application.Interfaces.RepairWorkflow;
using RepairSystem.Domain.Entities;
using RepairSystem.Domain.Enums;
using RepairSystem.Infrastructure.Data;

namespace RepairSystem.Infrastructure.Repositories.RepairWorkflow;

public sealed class ComplaintDocumentRepository : IComplaintDocumentRepository
{
    private readonly RepairDbContext _context;

    public ComplaintDocumentRepository(RepairDbContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlyList<PurchaseInvoiceDocumentDto>> GetComplaintDocumentsAsync(
        int complaintId, CancellationToken ct)
    {
        // Project into a metadata-only shape. FileData is never selected for list responses.
        var rows = await _context.ComplaintDocuments
            .AsNoTracking()
            .Where(x => x.ComplaintId == complaintId &&
                        x.DocumentType == ComplaintDocumentType.PurchaseInvoice)
            .OrderBy(x => x.UploadedAtUtc)
            .ThenBy(x => x.ComplaintDocumentId)
            .Select(x => new
            {
                x.ComplaintDocumentId,
                x.ComplaintId,
                x.OriginalFileName,
                x.ContentType,
                x.FileSizeBytes,
                x.UploadedAtUtc,
                x.Sha256Checksum
            })
            .ToListAsync(ct);

        return rows.Select(x => new PurchaseInvoiceDocumentDto(
            x.ComplaintDocumentId,
            x.ComplaintId,
            x.OriginalFileName,
            x.ContentType,
            x.FileSizeBytes,
            x.UploadedAtUtc,
            Convert.ToHexString(x.Sha256Checksum))).ToArray();
    }

    public Task<ComplaintDocument?> GetComplaintDocumentAsync(
        int complaintId, int documentId, CancellationToken ct)
    {
        return _context.ComplaintDocuments
            .AsNoTracking()
            .SingleOrDefaultAsync(
                x => x.ComplaintId == complaintId &&
                     x.ComplaintDocumentId == documentId,
                ct);
    }

    public async Task AddComplaintDocumentAsync(
        ComplaintDocument document, CancellationToken ct)
    {
        _context.ComplaintDocuments.Add(document);
        await _context.SaveChangesAsync(ct);
    }
}
