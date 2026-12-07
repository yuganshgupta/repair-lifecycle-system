namespace RepairSystem.Application.Contracts.ServiceManagement;

public sealed record ServiceRatesDto(decimal InspectionFee, decimal? LaborRate, long Revision);
public sealed record UpdateServiceRatesRequest(decimal InspectionFee, decimal? LaborRate, long Revision);
public sealed record RaiseDisputeRequest(string Category, string Reason);
public sealed record ResolveDisputeRequest(string Resolution);
public sealed record DisputeDto(int ComplaintId, string Category, string Reason,
    DateTime RaisedAtUtc, string? Resolution, int? ResolvedByUserId, DateTime? ResolvedAtUtc);
