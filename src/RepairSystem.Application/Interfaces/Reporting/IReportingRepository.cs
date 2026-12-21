using RepairSystem.Application.Contracts.Reporting;

namespace RepairSystem.Application.Interfaces.Reporting;

public interface IReportingRepository
{
    Task<ReportAccount?> FindAccountAsync(int userId, CancellationToken ct);
    Task<DashboardStatistics> GetStatisticsAsync(CancellationToken ct);
    Task<ComplaintSearchPage> SearchAsync(ReportAccount actor, ComplaintSearch search, CancellationToken ct);
    Task<RepairReport?> GetReportAsync(ReportAccount actor, int complaintId, CancellationToken ct);
}
