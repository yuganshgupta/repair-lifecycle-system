using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Application.Contracts.Reporting;
using RepairSystem.Application.Interfaces.Reporting;
using RepairSystem.Domain.Enums;

namespace RepairSystem.Application.Services.Reporting;

public sealed class ReportingService(IReportingRepository repository)
{
    public async Task<DashboardStatistics> GetStatisticsAsync(int actorId, CancellationToken ct)
    {
        var actor = await RequireActorAsync(actorId, ct);
        if (actor.Role != UserRole.Admin)
            throw new WorkflowException(WorkflowError.Forbidden, "Administrator access is required.");
        return await repository.GetStatisticsAsync(ct);
    }

    public async Task<ComplaintSearchPage> SearchAsync(int actorId, ComplaintSearchRequest request, CancellationToken ct)
    {
        var actor = await RequireActorAsync(actorId, ct);
        var search = request.Search?.Trim();
        if (search?.Length > 100 || request.Page is < 1 or > 100000 ||
            request.PageSize is < 1 or > 50 || request.Sort is not ("newest" or "oldest"))
            throw new WorkflowException(WorkflowError.Invalid, "Invalid search, page, page size or sort order.");

        // A cursor is only a position in a scoped result set. It never grants access.
        var hasDate = request.AfterCreatedAt.HasValue;
        var hasId = request.AfterComplaintId.HasValue;
        if (hasDate != hasId || request.AfterComplaintId is <= 0 ||
            (!request.UseCursor && (hasDate || hasId)) ||
            (request.UseCursor && ((request.Page == 1 && hasDate) || (request.Page > 1 && !hasDate))))
            throw new WorkflowException(WorkflowError.Invalid, "Invalid pagination cursor.");
        var cursor = hasDate ? new ComplaintCursor(request.AfterCreatedAt!.Value.UtcDateTime,
            request.AfterComplaintId!.Value) : null;

        ComplaintStatus? status = null;
        if (!string.IsNullOrWhiteSpace(request.Status))
        {
            if (!Enum.TryParse<ComplaintStatus>(request.Status, false, out var parsed) ||
                !Enum.IsDefined(parsed) || parsed.ToString() != request.Status)
                throw new WorkflowException(WorkflowError.Invalid, "Invalid complaint status.");
            status = parsed;
        }

        if (request.TechnicianId is <= 0 || (request.UnassignedOnly && request.TechnicianId.HasValue))
            throw new WorkflowException(WorkflowError.Invalid, "Invalid technician filter.");
        if ((request.TechnicianId.HasValue || request.UnassignedOnly) && actor.Role != UserRole.Admin)
            throw new WorkflowException(WorkflowError.Forbidden, "Assignment filters require administrator access.");
        if ((request.From.HasValue && request.To.HasValue && request.From.Value > request.To.Value) ||
            request.To == DateOnly.MaxValue)
            throw new WorkflowException(WorkflowError.Invalid, "Invalid date range.");

        // Inclusive calendar dates in UTC; exclusive upper boundary keeps index queries sargable.
        DateTime? from = request.From?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        DateTime? before = request.To?.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        return await repository.SearchAsync(actor, new ComplaintSearch(
            string.IsNullOrWhiteSpace(search) ? null : search, status,
            request.TechnicianId, request.UnassignedOnly, from, before,
            request.Sort == "newest", request.Page, request.PageSize, request.UseCursor, cursor), ct);
    }

    public async Task<RepairReport> GetReportAsync(int actorId, int complaintId, CancellationToken ct)
    {
        var actor = await RequireActorAsync(actorId, ct);
        if (complaintId <= 0)
            throw new WorkflowException(WorkflowError.Invalid, "Invalid complaint ID.");
        return await repository.GetReportAsync(actor, complaintId, ct)
            ?? throw new WorkflowException(WorkflowError.NotFound, "Complaint not found.");
    }

    private async Task<ReportAccount> RequireActorAsync(int userId, CancellationToken ct)
    {
        var account = userId > 0 ? await repository.FindAccountAsync(userId, ct) : null;
        if (account is null || !account.IsActive || !Enum.IsDefined(account.Role))
            throw new WorkflowException(WorkflowError.Forbidden, "Access denied.");
        return account;
    }
}
