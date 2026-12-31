using Microsoft.VisualStudio.TestTools.UnitTesting;
using RepairSystem.Web.Features.Dashboard;

namespace RepairSystem.Web.Tests;

[TestClass]
public sealed class TicketAssignmentGroupingTests
{
    private sealed record SampleTicket(int ComplaintId, int? AssignedTechnicianId);

    [TestMethod]
    public void Split_SeparatesAvailableFromAssignedWithoutDroppingOrDuplicatingTickets()
    {
        SampleTicket[] tickets =
        [
            new(101, null),
            new(102, 20),
            new(103, null),
            new(104, 20)
        ];

        var groups = TicketAssignmentGrouping.Split(tickets, ticket => ticket.AssignedTechnicianId);

        CollectionAssert.AreEqual(
            new[] { 101, 103 },
            groups.AvailableTickets.Select(ticket => ticket.ComplaintId).ToArray());
        CollectionAssert.AreEqual(
            new[] { 102, 104 },
            groups.AssignedTickets.Select(ticket => ticket.ComplaintId).ToArray());
        Assert.AreEqual(tickets.Length,
            groups.AvailableTickets.Count + groups.AssignedTickets.Count);
    }

    [TestMethod]
    public void Split_EmptyBoardReturnsTwoEmptyGroups()
    {
        var groups = TicketAssignmentGrouping.Split(
            Array.Empty<SampleTicket>(),
            ticket => ticket.AssignedTechnicianId);

        Assert.IsEmpty(groups.AvailableTickets);
        Assert.IsEmpty(groups.AssignedTickets);
    }

    [TestMethod]
    public void Split_RequiresTicketCollectionAndAssignmentSelector()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            TicketAssignmentGrouping.Split<SampleTicket>(null!, ticket => ticket.AssignedTechnicianId));
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            TicketAssignmentGrouping.Split(Array.Empty<SampleTicket>(), null!));
    }
}