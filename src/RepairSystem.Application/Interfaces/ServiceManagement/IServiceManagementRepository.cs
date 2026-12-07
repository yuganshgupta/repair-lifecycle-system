using RepairSystem.Domain.Entities;

namespace RepairSystem.Application.Interfaces.ServiceManagement;

public interface IServiceManagementRepository
{
    Task<User?> GetUserAsync(int id, CancellationToken ct);
    Task<Complaint?> GetComplaintAsync(int id, CancellationToken ct);
    Task<bool> HasQuoteAsync(int complaintId, CancellationToken ct);
    Task<ServiceRateSettings> GetRatesAsync(CancellationToken ct);
    Task<RepairDispute?> GetDisputeAsync(int complaintId, CancellationToken ct);
    Task<IReadOnlyList<RepairDispute>> ListDisputesAsync(int page, CancellationToken ct);
    Task SaveAsync(BusinessActivityEvent activity, RepairDispute? newDispute, CancellationToken ct);
}
