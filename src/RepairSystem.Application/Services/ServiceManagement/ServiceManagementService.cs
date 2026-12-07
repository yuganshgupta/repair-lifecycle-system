using System.Text.Json;
using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Application.Contracts.ServiceManagement;
using RepairSystem.Application.Interfaces.ServiceManagement;
using RepairSystem.Domain.Entities;
using RepairSystem.Domain.Enums;

namespace RepairSystem.Application.Services.ServiceManagement;

public sealed class ServiceManagementService(IServiceManagementRepository repository)
{
    public async Task<ServiceRatesDto> GetRatesAsync(CancellationToken ct) => Map(await repository.GetRatesAsync(ct));

    public async Task<ServiceRatesDto> UpdateRatesAsync(int actorId, UpdateServiceRatesRequest request, CancellationToken ct)
    {
        var actor = await RequireActorAsync(actorId, UserRole.Admin, ct);
        var settings = await repository.GetRatesAsync(ct);
        if (settings.Revision != request.Revision)
            throw new WorkflowException(WorkflowError.Conflict, "Rates changed. Refresh before editing.");
        var before = Map(settings);
        if (before.InspectionFee == request.InspectionFee && before.LaborRate == request.LaborRate)
            return before;
        if (request.LaborRate is null)
            throw new ArgumentException("A standard labour rate is required.");
        settings.Update(request.InspectionFee, request.LaborRate);
        var after = Map(settings);
        await repository.SaveAsync(Activity(actor, BusinessActivityType.ServiceRatesUpdated,
            "Service rates updated", "Administrator updated standard service rates.", null,
            JsonSerializer.Serialize(new { Before = before, After = after })), null, ct);
        return after;
    }

    public async Task<DisputeDto?> GetDisputeAsync(int actorId, int complaintId, CancellationToken ct)
    {
        await RequireComplaintAsync(actorId, complaintId, null, ct);
        var dispute = await repository.GetDisputeAsync(complaintId, ct);
        return dispute is null ? null : Map(dispute);
    }

    public async Task<IReadOnlyList<DisputeDto>> ListAsync(int actorId, int page, CancellationToken ct)
    {
        await RequireActorAsync(actorId, UserRole.Admin, ct);
        if (page is < 1 or > 100000) throw new ArgumentException("Invalid page.");
        return (await repository.ListDisputesAsync(page, ct)).Select(Map).ToArray();
    }

    public async Task<DisputeDto> RaiseAsync(int actorId, int complaintId, RaiseDisputeRequest request, CancellationToken ct)
    {
        var (actor, complaint) = await RequireComplaintAsync(actorId, complaintId, UserRole.Customer, ct);
        if (!await repository.HasQuoteAsync(complaintId, ct))
            throw new WorkflowException(WorkflowError.Conflict, "A quotation is required before raising a dispute.");
        if (await repository.GetDisputeAsync(complaintId, ct) is not null)
            throw new WorkflowException(WorkflowError.Conflict, "A dispute already exists for this complaint.");
        var dispute = RepairDispute.Raise(complaintId, request.Category, request.Reason);
        await repository.SaveAsync(Activity(actor, BusinessActivityType.DisputeRaised,
            "Repair dispute raised", $"Customer raised a {dispute.Category.ToLowerInvariant()} dispute.", complaint), dispute, ct);
        return Map(dispute);
    }

    public async Task<DisputeDto> ResolveAsync(int actorId, int complaintId, ResolveDisputeRequest request, CancellationToken ct)
    {
        var (actor, complaint) = await RequireComplaintAsync(actorId, complaintId, UserRole.Admin, ct);
        var dispute = await repository.GetDisputeAsync(complaintId, ct)
            ?? throw new WorkflowException(WorkflowError.NotFound, "Dispute not found.");
        if (dispute.ResolvedAtUtc.HasValue)
            throw new WorkflowException(WorkflowError.Conflict, "Dispute is already resolved.");
        dispute.Resolve(actorId, request.Resolution);
        await repository.SaveAsync(Activity(actor, BusinessActivityType.DisputeResolved,
            "Repair dispute resolved", "Administrator recorded a dispute resolution.", complaint), null, ct);
        return Map(dispute);
    }

    private async Task<User> RequireActorAsync(int id, UserRole? role, CancellationToken ct)
    {
        var actor = await repository.GetUserAsync(id, ct);
        if (actor is null || !actor.IsActive || (role.HasValue && actor.Role != role.Value))
            throw new WorkflowException(WorkflowError.Forbidden, "Access denied.");
        return actor;
    }

    private async Task<(User Actor, Complaint Complaint)> RequireComplaintAsync(int actorId, int complaintId, UserRole? role, CancellationToken ct)
    {
        var actor = await RequireActorAsync(actorId, role, ct);
        var complaint = await repository.GetComplaintAsync(complaintId, ct);
        if (complaint is null || (actor.Role != UserRole.Admin &&
            (actor.Role != UserRole.Customer || complaint.CustomerId != actorId)))
            throw new WorkflowException(WorkflowError.NotFound, "Complaint not found.");
        return (actor, complaint);
    }

    private static BusinessActivityEvent Activity(User actor, BusinessActivityType type,
        string title, string description, Complaint? complaint, string? details = null) =>
        BusinessActivityEvent.Create(type, actor.FullName, actor.Role.ToString(), title, description,
            actorUserId: actor.UserId, complaintId: complaint?.ComplaintId,
            ticketNumber: complaint?.TicketNumber, customerId: complaint?.CustomerId, detailsJson: details);

    private static ServiceRatesDto Map(ServiceRateSettings x) => new(x.InspectionFee, x.LaborRate, x.Revision);
    private static DisputeDto Map(RepairDispute x) => new(x.ComplaintId, x.Category, x.Reason,
        x.RaisedAtUtc, x.Resolution, x.ResolvedByUserId, x.ResolvedAtUtc);
}
