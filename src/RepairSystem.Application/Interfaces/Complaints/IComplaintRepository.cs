using RepairSystem.Application.Contracts.Complaints;
using RepairSystem.Domain.Entities;
using RepairSystem.Domain.Enums;

namespace RepairSystem.Application.Interfaces.Complaints;

public interface IComplaintRepository
{
    Task<IReadOnlyList<CustomerComplaintDto>> GetByCustomerIdAsync(
        int customerId);

    Task AddAsync(Complaint complaint);

    Task<IReadOnlyList<TechnicianComplaintDto>> GetAssignedToTechnicianAsync(
    int technicianId);

    Task<Complaint?> GetByIdAsync(int complaintId);

    Task SaveAssignmentAsync(
    Complaint complaint,
    ComplaintStatusHistory history,
    BusinessActivityEvent activity);

    Task<IReadOnlyList<AdminUnassignedComplaintDto>> GetUnassignedAsync();

    Task<bool> HasRepairMilestoneEvidenceAsync(
        int complaintId, ComplaintStatus currentStatus);

    Task SaveStatusChangeAsync(
    Complaint complaint,
    ComplaintStatusHistory history,
    BusinessActivityEvent activity);

    Task AddWithHistoryAsync(
    Complaint complaint,
    ComplaintStatusHistory history);

    Task AddWithHistoryAndActivityAsync(
    Complaint complaint,
    ComplaintStatusHistory history,
    Func<Complaint, BusinessActivityEvent> createActivity);

    Task<IReadOnlyList<CustomerComplaintHistoryDto>>
        GetStatusHistoryByComplaintIdAsync(int complaintId);
}