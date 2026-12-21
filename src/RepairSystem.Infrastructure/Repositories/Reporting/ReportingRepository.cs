using Microsoft.EntityFrameworkCore;
using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Application.Contracts.Reporting;
using RepairSystem.Application.Interfaces.Reporting;
using RepairSystem.Domain.Entities;
using RepairSystem.Domain.Enums;
using RepairSystem.Infrastructure.Data;

namespace RepairSystem.Infrastructure.Repositories.Reporting;

public sealed class ReportingRepository(RepairDbContext db) : IReportingRepository
{
    public Task<ReportAccount?> FindAccountAsync(int userId, CancellationToken ct) =>
        db.Users.AsNoTracking().Where(x => x.UserId == userId)
            .Select(x => new ReportAccount(x.UserId, x.Role, x.IsActive)).SingleOrDefaultAsync(ct);

    // Always scope first. The authenticated account comes from the database, not a request body.
    public static IQueryable<Complaint> Scope(IQueryable<Complaint> source, ReportAccount actor)
    {
        if (!actor.IsActive) return source.Where(_ => false);
        return actor.Role switch
        {
            UserRole.Admin => source,
            UserRole.Customer => source.Where(x => x.CustomerId == actor.UserId),
            UserRole.Technician => source.Where(x => x.AssignedTechnicianId == actor.UserId),
            _ => source.Where(_ => false)
        };
    }

    public static IQueryable<Complaint> Filter(IQueryable<Complaint> source, ComplaintSearch filter)
    {
        if (filter.Search is { } search)
            source = source.Where(x => x.TicketNumber.Contains(search) ||
                x.Customer.FullName.Contains(search) || x.DeviceBrand.Contains(search) ||
                x.DeviceModel.Contains(search) || x.DeviceType.Contains(search));
        if (filter.Status is { } status) source = source.Where(x => x.Status == status);
        if (filter.TechnicianId is { } tech) source = source.Where(x => x.AssignedTechnicianId == tech);
        if (filter.UnassignedOnly) source = source.Where(x => x.AssignedTechnicianId == null);
        if (filter.FromUtc is { } from) source = source.Where(x => x.CreatedAt >= from);
        if (filter.BeforeUtc is { } before) source = source.Where(x => x.CreatedAt < before);
        return source;
    }

    public static IOrderedQueryable<Complaint> Order(IQueryable<Complaint> source, bool newestFirst) =>
        newestFirst
            ? source.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.ComplaintId)
            : source.OrderBy(x => x.CreatedAt).ThenBy(x => x.ComplaintId);

    // CreatedAt is not unique. Use ComplaintId as the tie-breaker in both directions.
    public static IQueryable<Complaint> After(IQueryable<Complaint> source, ComplaintCursor cursor, bool newestFirst) =>
        newestFirst
            ? source.Where(x => x.CreatedAt < cursor.CreatedAt ||
                (x.CreatedAt == cursor.CreatedAt && x.ComplaintId < cursor.ComplaintId))
            : source.Where(x => x.CreatedAt > cursor.CreatedAt ||
                (x.CreatedAt == cursor.CreatedAt && x.ComplaintId > cursor.ComplaintId));

    // Select only page keys first. The subsequent join retrieves the details of those
    // keys in the same statement, rather than potentially looking up every skipped row.
    // Scope and filters MUST already be applied to eligible. The join cannot add IDs.
    public static IQueryable<Complaint> PageRows(IQueryable<Complaint> all, IQueryable<Complaint> eligible,
        ComplaintSearch search)
    {
        if (search.UseCursor && search.Cursor is { } cursor)
            eligible = After(eligible, cursor, search.NewestFirst);
        var ordered = Order(eligible, search.NewestFirst);
        var pageKeys = (search.UseCursor ? ordered : ordered.Skip((search.Page - 1) * search.PageSize))
            .Take(search.PageSize + (search.UseCursor ? 1 : 0)).Select(x => x.ComplaintId);
        return Order(all.Join(pageKeys, x => x.ComplaintId, id => id, (x, id) => x), search.NewestFirst);
    }

    public async Task<ComplaintSearchPage> SearchAsync(ReportAccount actor, ComplaintSearch search, CancellationToken ct)
    {
        var all = db.Complaints.AsNoTracking();
        var query = Filter(Scope(all, actor), search);
        var count = await query.CountAsync(ct); // Preserve the existing matching-count contract.
        var rows = await PageRows(all, query, search)
            .Select(x => new { x.ComplaintId, x.TicketNumber, CustomerName = x.Customer.FullName,
                x.AssignedTechnicianId, TechnicianName = x.AssignedTechnician == null ? null : x.AssignedTechnician.FullName,
                x.DeviceType, x.DeviceBrand, x.DeviceModel, x.Status, x.CreatedAt })
            .ToListAsync(ct);
        return new ComplaintSearchPage(search.Page, search.PageSize, count,
            rows.Take(search.PageSize).Select(x => new ComplaintListEntry(x.ComplaintId, x.TicketNumber, x.CustomerName,
                x.AssignedTechnicianId, x.TechnicianName, x.DeviceType, x.DeviceBrand,
                x.DeviceModel, x.Status.ToString(), x.CreatedAt)).ToArray(),
            search.UseCursor ? rows.Count > search.PageSize : count > search.Page * search.PageSize);
    }

    public async Task<DashboardStatistics> GetStatisticsAsync(CancellationToken ct)
    {
        var complaints = db.Complaints.AsNoTracking();
        var counts = await complaints.GroupBy(x => x.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() }).ToListAsync(ct);
        var statuses = Enum.GetValues<ComplaintStatus>().Select(status =>
            new StatusCount(status.ToString(), counts.Where(x => x.Status == status).Sum(x => x.Count))).ToArray();
        var total = counts.Sum(x => x.Count);
        var completed = counts.Where(x => x.Status == ComplaintStatus.Completed).Sum(x => x.Count);
        var cancelled = counts.Where(x => x.Status == ComplaintStatus.Cancelled).Sum(x => x.Count);
        var open = complaints.Where(x => x.Status != ComplaintStatus.Completed && x.Status != ComplaintStatus.Cancelled);
        var unassigned = await open.CountAsync(x => x.AssignedTechnicianId == null, ct);
        var quotes = await db.Quotes.AsNoTracking().GroupBy(x => new { x.IsWarrantyValid, x.CustomerDecision })
            .Select(g => new { g.Key.IsWarrantyValid, g.Key.CustomerDecision, Count = g.Count() }).ToListAsync(ct);
        var disputes = await db.RepairDisputes.AsNoTracking().CountAsync(x => x.ResolvedAtUtc == null, ct);
        var technicians = db.Users.AsNoTracking().Where(x => x.IsActive && x.Role == UserRole.Technician);
        var activeCount = await technicians.CountAsync(ct);
        // Include zero-workload technicians; show the 25 busiest, with a stable tie-break.
        var workload = await technicians.Select(x => new
            { x.UserId, x.FullName, Count = open.Count(c => c.AssignedTechnicianId == x.UserId) })
            .OrderByDescending(x => x.Count).ThenBy(x => x.FullName).ThenBy(x => x.UserId)
            .Take(25).ToListAsync(ct);
        return new DashboardStatistics(statuses, total, total - completed - cancelled, completed, cancelled,
            unassigned, quotes.Where(x => x.IsWarrantyValid).Sum(x => x.Count),
            quotes.Where(x => !x.IsWarrantyValid).Sum(x => x.Count),
            quotes.Where(x => x.CustomerDecision == QuoteDecision.Pending).Sum(x => x.Count),
            disputes, activeCount, workload.Select(x => new TechnicianWorkload(x.UserId, x.FullName, x.Count)).ToArray());
    }

    public async Task<RepairReport?> GetReportAsync(ReportAccount actor, int complaintId, CancellationToken ct)
    {
        var visible = Scope(db.Complaints.AsNoTracking(), actor).Where(x => x.ComplaintId == complaintId);
        var row = await visible.Select(x => new
        {
            x.ComplaintId, x.TicketNumber, CustomerName = x.Customer.FullName,
            TechnicianName = x.AssignedTechnician == null ? null : x.AssignedTechnician.FullName,
            x.DeviceType, x.DeviceBrand, x.DeviceModel, x.SerialNumber, x.IssueDescription,
            x.ClaimedWarranty, x.Status, x.CreatedAt, x.UpdatedAt
        }).SingleOrDefaultAsync(ct);
        if (row is null) return null; // No quote, history or image read for an unrelated complaint.

        var header = new ReportHeader(row.ComplaintId, row.TicketNumber, row.CustomerName,
            row.TechnicianName, row.DeviceType, row.DeviceBrand, row.DeviceModel, row.SerialNumber,
            row.IssueDescription, row.ClaimedWarranty, row.Status.ToString(), row.CreatedAt, row.UpdatedAt);

        var quote = await db.Quotes.AsNoTracking().Where(x => visible.Any(c => c.ComplaintId == x.ComplaintId))
            .Include(x => x.Items).SingleOrDefaultAsync(ct);
        var quotedBy = quote is null ? null : await db.Users.AsNoTracking()
            .Where(x => x.UserId == quote.TechnicianId).Select(x => x.FullName).SingleOrDefaultAsync(ct);
        var quoteDto = quote is null ? null : new QuoteDto(quote.QuoteId, quote.DiagnosticFindings,
            quote.IsWarrantyValid, quote.WarrantyRejectionReason, quote.InspectionFee, quote.InspectionFeeDue,
            quote.EstimatedTotalCost, quote.CustomerDecision.ToString(), quote.DecisionReason, quote.DecisionTimestamp,
            quote.Items.OrderBy(x => x.QuoteItemId).Select(x => new QuoteLineDto(x.ItemType.ToString(),
                x.Description, x.Quantity, x.UnitPrice, x.TotalPrice)).ToArray());

        var history = db.ComplaintStatusHistories.AsNoTracking().Where(x => visible.Any(c => c.ComplaintId == x.ComplaintId));
        var historyCount = await history.CountAsync(ct);
        var changes = await history.OrderByDescending(x => x.ChangedAt).ThenByDescending(x => x.ComplaintStatusHistoryId)
            .Take(200).Select(x => new { x.PreviousStatus, x.NewStatus, Name = x.ChangedByUser.FullName,
                x.ChangedAt, x.ComplaintStatusHistoryId }).ToListAsync(ct);

        var evidence = db.Attachments.AsNoTracking().Where(x => visible.Any(c => c.ComplaintId == x.ComplaintId));
        var evidenceCount = await evidence.CountAsync(ct);
        var attachments = await evidence.OrderByDescending(x => x.UploadedAt).ThenByDescending(x => x.AttachmentId)
            .Take(100).Select(x => new { x.AttachmentId, x.Purpose, Name = x.UploadedByUser.FullName,
                x.UploadedAt, x.FileSizeBytes, HasImage = x.ImageData != null }).ToListAsync(ct);

        // Select latest customer and warranty photos, and latest two repair progress photos.
        // Each query has a bounded result; legacy filesystem files are metadata-only in reports.
        var photos = new List<ReportPhoto>();
        foreach (var purpose in Enum.GetValues<AttachmentPurpose>())
        {
            var selected = await evidence.Where(x => x.Purpose == purpose && x.ImageData != null &&
                    x.FileSizeBytes > 0 && x.FileSizeBytes <= 20L * 1024 * 1024)
                .OrderByDescending(x => x.UploadedAt).ThenByDescending(x => x.AttachmentId)
                .Take(purpose == AttachmentPurpose.RepairProgressProof ? 2 : 1)
                .Select(x => new ReportPhoto(x.AttachmentId, x.Purpose, x.UploadedAt, x.ContentType, x.ImageData!)).ToListAsync(ct);
            photos.AddRange(selected);
        }

        // Recheck scope before returning in case assignment changed while reading the report.
        if (!await visible.AnyAsync(ct) || !await db.Users.AsNoTracking().AnyAsync(
                x => x.UserId == actor.UserId && x.IsActive && x.Role == actor.Role, ct)) return null;
        return new RepairReport(header, quoteDto, quotedBy, quote?.CreatedAt,
            changes.OrderBy(x => x.ChangedAt).ThenBy(x => x.ComplaintStatusHistoryId)
                .Select(x => new ReportHistory(x.PreviousStatus?.ToString(), x.NewStatus.ToString(), x.Name, x.ChangedAt)).ToArray(),
            historyCount, attachments.Select(x => new ReportEvidence(x.AttachmentId, x.Purpose.ToString(),
                x.Name, x.UploadedAt, x.FileSizeBytes, x.HasImage)).ToArray(), evidenceCount, photos, DateTime.UtcNow);
    }
}
