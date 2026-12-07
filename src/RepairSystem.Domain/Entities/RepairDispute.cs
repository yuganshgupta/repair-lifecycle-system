namespace RepairSystem.Domain.Entities;

public sealed class RepairDispute
{
    public int ComplaintId { get; private set; }
    public string Category { get; private set; } = "";
    public string Reason { get; private set; } = "";
    public DateTime RaisedAtUtc { get; private set; }
    public string? Resolution { get; private set; }
    public int? ResolvedByUserId { get; private set; }
    public DateTime? ResolvedAtUtc { get; private set; }

    public static RepairDispute Raise(int complaintId, string category, string reason)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(complaintId);
        if (category is not ("Diagnostic" or "Pricing"))
            throw new ArgumentException("Select Diagnostic or Pricing.");
        return new RepairDispute { ComplaintId = complaintId, Category = category,
            Reason = Required(reason), RaisedAtUtc = DateTime.UtcNow };
    }

    public void Resolve(int adminId, string resolution)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(adminId);
        if (ResolvedAtUtc.HasValue) throw new InvalidOperationException("Dispute is already resolved.");
        Resolution = Required(resolution);
        ResolvedByUserId = adminId;
        ResolvedAtUtc = DateTime.UtcNow;
    }

    private static string Required(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim().Length <= 2000
            ? value.Trim() : throw new ArgumentException("Provide text of 1–2000 characters.");
}
