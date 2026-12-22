using RepairSystem.Application.Contracts.Complaints;
using Microsoft.EntityFrameworkCore;
using RepairSystem.Application.Interfaces.Complaints;
using RepairSystem.Domain.Entities;
using RepairSystem.Domain.Enums;
using RepairSystem.Infrastructure.Data;

namespace RepairSystem.Infrastructure.Repositories.Complaints;

public sealed class ComplaintRepository : IComplaintRepository
{
    private readonly RepairDbContext _context;

    public ComplaintRepository(RepairDbContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlyList<CustomerComplaintDto>> GetByCustomerIdAsync(int customerId)
    {
        return await _context.Complaints.AsNoTracking()
            .Where(c => c.CustomerId == customerId)
            .OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.ComplaintId)
            .Select(c => new CustomerComplaintDto
            {
                ComplaintId = c.ComplaintId, TicketNumber = c.TicketNumber,
                DeviceType = c.DeviceType, DeviceBrand = c.DeviceBrand, DeviceModel = c.DeviceModel,
                IssueDescription = c.IssueDescription, Status = c.Status.ToString(),
                CreatedAt = c.CreatedAt, UpdatedAt = c.UpdatedAt
            }).ToListAsync();
    }

    public async Task AddAsync(Complaint complaint)
    {
        _context.Complaints.Add(complaint);

        await _context.SaveChangesAsync();
    }

    // SQL projection returns the fields consumed by the technician dashboard.
    // It never materializes a full User (including PasswordHash).
    public static IQueryable<TechnicianComplaintDto> AssignedProjection(IQueryable<Complaint> source, int technicianId) =>
        source.Where(c => c.AssignedTechnicianId == technicianId)
            .OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.ComplaintId)
            .Select(c => new TechnicianComplaintDto
            {
                ComplaintId = c.ComplaintId, TicketNumber = c.TicketNumber, CustomerName = c.Customer.FullName,
                DeviceType = c.DeviceType, DeviceBrand = c.DeviceBrand, DeviceModel = c.DeviceModel,
                SerialNumber = c.SerialNumber, IssueDescription = c.IssueDescription,
                ClaimedWarranty = c.ClaimedWarranty, Status = c.Status.ToString(),
                CreatedAt = c.CreatedAt, UpdatedAt = c.UpdatedAt
            });

    public async Task<IReadOnlyList<TechnicianComplaintDto>> GetAssignedToTechnicianAsync(int technicianId) =>
        await AssignedProjection(_context.Complaints.AsNoTracking(), technicianId).ToListAsync();

    public async Task<Complaint?> GetByIdAsync(int complaintId)
    {
        return await _context.Complaints
            .SingleOrDefaultAsync(
                complaint => complaint.ComplaintId == complaintId);
    }

    public async Task SaveAssignmentAsync(
    Complaint complaint,
    ComplaintStatusHistory history,
    BusinessActivityEvent activity)
    {
        ArgumentNullException.ThrowIfNull(complaint);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(activity);

        // The complaint is already tracked by EF Core.
        _context.ComplaintStatusHistories.Add(history);

        // Register the new business activity event.
        _context.BusinessActivityEvents.Add(activity);

        // Persist all three changes together.
        await _context.SaveChangesAsync();
    }

    public async Task<IReadOnlyList<AdminUnassignedComplaintDto>> GetUnassignedAsync()
    {
        return await _context.Complaints.AsNoTracking()
            .Where(c => c.AssignedTechnicianId == null && c.Status == ComplaintStatus.Submitted)
            .OrderBy(c => c.CreatedAt).ThenBy(c => c.ComplaintId)
            .Select(c => new AdminUnassignedComplaintDto
            {
                ComplaintId = c.ComplaintId, TicketNumber = c.TicketNumber, CustomerName = c.Customer.FullName,
                DeviceType = c.DeviceType, DeviceBrand = c.DeviceBrand, DeviceModel = c.DeviceModel,
                IssueDescription = c.IssueDescription, ClaimedWarranty = c.ClaimedWarranty,
                Status = c.Status.ToString(), CreatedAt = c.CreatedAt
            }).ToListAsync();
    }

    public async Task<bool> HasRepairMilestoneEvidenceAsync(
        int complaintId, ComplaintStatus currentStatus)
    {
        // Use lifecycle history, not UpdatedAt (which also changes on transfer).
        var enteredAt = await _context.ComplaintStatusHistories.AsNoTracking()
            .Where(x => x.ComplaintId == complaintId && x.NewStatus == currentStatus)
            .OrderByDescending(x => x.ChangedAt)
            .Select(x => (DateTime?)x.ChangedAt)
            .FirstOrDefaultAsync();

        if (enteredAt is null)
            return false;

        // SQL EXISTS; no binary payload is returned to the application.
        return await _context.Attachments.AsNoTracking().AnyAsync(x =>
            x.ComplaintId == complaintId &&
            x.Purpose == AttachmentPurpose.RepairProgressProof &&
            x.ImageData != null &&
            x.UploadedAt > enteredAt.Value);
    }

    public async Task SaveStatusChangeAsync(
    Complaint complaint,
    ComplaintStatusHistory history,
    BusinessActivityEvent activity)
    {
        ArgumentNullException.ThrowIfNull(complaint);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(activity);

        _context.ComplaintStatusHistories.Add(history);
        _context.BusinessActivityEvents.Add(activity);

        // The complaint is already tracked.
        // Save all three changes in one transaction.
        await _context.SaveChangesAsync();
    }

    public async Task AddWithHistoryAsync(
    Complaint complaint,
    ComplaintStatusHistory history)
    {
        history.Complaint = complaint;

        _context.Complaints.Add(complaint);
        _context.ComplaintStatusHistories.Add(history);

        await _context.SaveChangesAsync();
    }

    public async Task AddWithHistoryAndActivityAsync(
    Complaint complaint,
    ComplaintStatusHistory history,
    Func<Complaint, BusinessActivityEvent> createActivity)
    {
        ArgumentNullException.ThrowIfNull(complaint);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(createActivity);

        // Complaint creation normally runs inside the account-change transaction.
        // Keep standalone calls atomic too, without trying to nest transactions.
        if (_context.Database.CurrentTransaction is not null)
        {
            await SaveNewComplaintAsync(complaint, history, createActivity);
            return;
        }

        await using var transaction = await _context.Database.BeginTransactionAsync();
        await SaveNewComplaintAsync(complaint, history, createActivity);
        await transaction.CommitAsync();
    }

    private async Task SaveNewComplaintAsync(
        Complaint complaint, ComplaintStatusHistory history,
        Func<Complaint, BusinessActivityEvent> createActivity)
    {
        history.Complaint = complaint;

        _context.Complaints.Add(complaint);
        _context.ComplaintStatusHistories.Add(history);

        // First save generates the ComplaintId.
        await _context.SaveChangesAsync();

        // Now create an activity containing the generated ID.
        var activity = createActivity(complaint);

        _context.BusinessActivityEvents.Add(activity);

        // Save the activity within the same transaction.
        await _context.SaveChangesAsync();
    }

    public async Task<IReadOnlyList<CustomerComplaintHistoryDto>> GetStatusHistoryByComplaintIdAsync(int complaintId)
    {
        return await _context.ComplaintStatusHistories.AsNoTracking()
            .Where(h => h.ComplaintId == complaintId)
            .OrderBy(h => h.ChangedAt).ThenBy(h => h.ComplaintStatusHistoryId)
            .Select(h => new CustomerComplaintHistoryDto
            {
                HistoryId = h.ComplaintStatusHistoryId,
                PreviousStatus = h.PreviousStatus.HasValue ? h.PreviousStatus.Value.ToString() : null,
                NewStatus = h.NewStatus.ToString(), ChangedByName = h.ChangedByUser.FullName,
                ChangedByRole = h.ChangedByUser.Role.ToString(), ChangedAt = h.ChangedAt
            }).ToListAsync();
    }
}
