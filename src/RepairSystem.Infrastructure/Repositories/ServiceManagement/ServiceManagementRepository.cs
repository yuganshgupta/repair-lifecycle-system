using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Application.Interfaces.ServiceManagement;
using RepairSystem.Domain.Entities;
using RepairSystem.Infrastructure.Data;

namespace RepairSystem.Infrastructure.Repositories.ServiceManagement;

public sealed class ServiceManagementRepository(RepairDbContext db) : IServiceManagementRepository
{
    public Task<User?> GetUserAsync(int id, CancellationToken ct) => db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == id, ct);
    public Task<Complaint?> GetComplaintAsync(int id, CancellationToken ct) => db.Complaints.AsNoTracking().SingleOrDefaultAsync(x => x.ComplaintId == id, ct);
    public Task<bool> HasQuoteAsync(int complaintId, CancellationToken ct) => db.Quotes.AnyAsync(x => x.ComplaintId == complaintId, ct);
    public Task<ServiceRateSettings> GetRatesAsync(CancellationToken ct) => db.ServiceRateSettings.SingleAsync(x => x.Id == 1, ct);
    public Task<RepairDispute?> GetDisputeAsync(int complaintId, CancellationToken ct) => db.RepairDisputes.SingleOrDefaultAsync(x => x.ComplaintId == complaintId, ct);
    public async Task<IReadOnlyList<RepairDispute>> ListDisputesAsync(int page, CancellationToken ct) =>
        await db.RepairDisputes.AsNoTracking().OrderBy(x => x.ResolvedAtUtc.HasValue)
            .ThenByDescending(x => x.RaisedAtUtc).ThenByDescending(x => x.ComplaintId)
            .Skip((page - 1) * 50).Take(50).ToListAsync(ct);

    public async Task SaveAsync(BusinessActivityEvent activity, RepairDispute? newDispute, CancellationToken ct)
    {
        if (newDispute is not null) db.RepairDisputes.Add(newDispute);
        db.BusinessActivityEvents.Add(activity);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (newDispute is not null && ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            throw new WorkflowException(WorkflowError.Conflict, "A dispute already exists for this complaint.");
        }
    }
}
