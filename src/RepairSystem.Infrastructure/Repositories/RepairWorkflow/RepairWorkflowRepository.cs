
using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Application.Interfaces.RepairWorkflow;
using RepairSystem.Domain.Entities;
using RepairSystem.Infrastructure.Data;

namespace RepairSystem.Infrastructure.Repositories.RepairWorkflow;

public sealed class RepairWorkflowRepository
    : IRepairWorkflowRepository
{
    private readonly RepairDbContext _context;

    public RepairWorkflowRepository(RepairDbContext context)
    {
        _context = context;
    }

    public Task<User?> GetUserAsync(
        int userId, CancellationToken ct)
    {
        return _context.Users
            .AsNoTracking()
            .SingleOrDefaultAsync(
                x => x.UserId == userId, ct);
    }

    public Task<Complaint?> GetComplaintAsync(
        int complaintId, CancellationToken ct, bool track = true)
    {
        var complaints = track ? _context.Complaints.AsTracking() : _context.Complaints.AsNoTracking();
        return complaints.SingleOrDefaultAsync(x => x.ComplaintId == complaintId, ct);
    }

    public Task<Quote?> GetQuoteAsync(
        int complaintId, CancellationToken ct)
    {
        return _context.Quotes
            .Include(x => x.Items)
            .SingleOrDefaultAsync(
                x => x.ComplaintId == complaintId, ct);
    }

    public async Task<IReadOnlyList<Attachment>>
        GetAttachmentsAsync(
            int complaintId, CancellationToken ct)
    {
        return await _context.Attachments
            .AsNoTracking()
            .Where(x => x.ComplaintId == complaintId)
            .OrderBy(x => x.UploadedAt)
            .ThenBy(x => x.AttachmentId)
            .Select(x => new Attachment
            {
                AttachmentId = x.AttachmentId,
                ComplaintId = x.ComplaintId,
                UploadedByUserId = x.UploadedByUserId,
                Purpose = x.Purpose,
                ImageWidth = x.ImageWidth,
                ImageHeight = x.ImageHeight,
                ImageOrientation = x.ImageOrientation,
                Sha256Checksum = x.Sha256Checksum,
                FileSizeBytes = x.FileSizeBytes,
                ContentType = x.ContentType,
                UploadedAt = x.UploadedAt
            })
            .ToListAsync(ct);
    }

    public Task<Attachment?> GetAttachmentAsync(
        int complaintId, int attachmentId, CancellationToken ct)
    {
        return _context.Attachments.AsNoTracking()
            .SingleOrDefaultAsync(x => x.ComplaintId == complaintId &&
                x.AttachmentId == attachmentId, ct);
    }

    public async Task SaveQuoteChangeAsync(
        Quote quote,
        bool isNew,
        ComplaintStatusHistory history,
        BusinessActivityEvent activity,
        CancellationToken ct)
    {
        if (isNew)
        {
            _context.Quotes.Add(quote);
        }

        _context.ComplaintStatusHistories.Add(history);
        _context.BusinessActivityEvents.Add(activity);

        try
        {
            await _context.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new WorkflowException(
                WorkflowError.Conflict,
                "The quotation has changed. Refresh and try again.");
        }
        catch (DbUpdateException ex)
            when (ex.InnerException is SqlException
            { Number: 2601 or 2627 })
        {
            throw new WorkflowException(
                WorkflowError.Conflict,
                "A quotation already exists for this complaint.");
        }
    }

    public async Task ExecuteAttachmentWriteAsync(Func<Task> operation, CancellationToken ct)
    {
        try
        {
            await using var transaction = await _context.Database
                .BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await operation();
            await transaction.CommitAsync(ct);
        }
        catch (Exception ex) when (SqlServerErrors.HasNumber(ex, 1205))
        {
            throw new WorkflowException(WorkflowError.Conflict,
                "Complaint or account details changed during upload. Refresh the complaint and try again.");
        }
    }

    public async Task AddAttachmentAsync(
        Attachment attachment, CancellationToken ct)
    {
        _context.Attachments.Add(attachment);

        await _context.SaveChangesAsync(ct);
    }
}
