namespace RepairSystem.Web.Features.Dashboard;

/// <summary>
/// Presentation-only split of the authenticated Technician's server-scoped assignment board.
/// This grouping is not an authorization boundary; the API remains responsible for scoping tickets.
/// </summary>
public sealed record TicketAssignmentGroups<T>(
    IReadOnlyList<T> AvailableTickets,
    IReadOnlyList<T> AssignedTickets);

public static class TicketAssignmentGrouping
{
    public static TicketAssignmentGroups<T> Split<T>(
        IEnumerable<T> tickets,
        Func<T, int?> assignedTechnicianId)
    {
        ArgumentNullException.ThrowIfNull(tickets);
        ArgumentNullException.ThrowIfNull(assignedTechnicianId);

        var available = new List<T>();
        var assigned = new List<T>();

        foreach (var ticket in tickets)
        {
            if (assignedTechnicianId(ticket).HasValue)
                assigned.Add(ticket);
            else
                available.Add(ticket);
        }

        return new TicketAssignmentGroups<T>(available, assigned);
    }
}