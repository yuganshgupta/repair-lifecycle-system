using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Application.Contracts.ServiceManagement;
using RepairSystem.Application.Interfaces.ServiceManagement;
using RepairSystem.Application.Services.ServiceManagement;
using RepairSystem.Domain.Entities;
using RepairSystem.Domain.Enums;

namespace RepairSystem.Application.Tests;

[TestClass]
public sealed class ServiceManagementTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [TestMethod]
    public async Task Rates_AdminUpdatesAndAudits()
    {
        var repo = new Repo();
        var result = await new ServiceManagementService(repo).UpdateRatesAsync(1, new(350m, 500m, 1), Ct);
        Assert.AreEqual(350m, result.InspectionFee);
        Assert.AreEqual(500m, result.LaborRate!.Value);
        Assert.AreEqual(2L, result.Revision);
        Assert.AreEqual(BusinessActivityType.ServiceRatesUpdated, repo.LastActivity!.EventType);
        Assert.AreEqual(1, repo.Saves);
    }

    [TestMethod]
    public async Task Rates_CustomerCannotUpdate()
    {
        var repo = new Repo();
        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() => new ServiceManagementService(repo).UpdateRatesAsync(2, new(350m, 500m, 1), Ct));
        Assert.AreEqual(WorkflowError.Forbidden, error.Error);
        Assert.AreEqual(0, repo.Saves);
    }

    [TestMethod]
    public async Task Rates_StaleRevisionRejected()
    {
        var repo = new Repo();
        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() => new ServiceManagementService(repo).UpdateRatesAsync(1, new(350m, 500m, 0), Ct));
        Assert.AreEqual(WorkflowError.Conflict, error.Error);
        Assert.AreEqual(0, repo.Saves);
    }

    [TestMethod]
    public async Task Rates_InvalidLaborDoesNotChangeSettings()
    {
        var repo = new Repo();
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => new ServiceManagementService(repo).UpdateRatesAsync(1, new(350m, 0m, 1), Ct));
        Assert.AreEqual(300m, repo.Rates.InspectionFee);
        Assert.AreEqual(0, repo.Saves);
    }

    [TestMethod]
    public async Task Dispute_OwnerRaisesAndAdminResolvesWithoutChangingComplaint()
    {
        var repo = new Repo();
        var service = new ServiceManagementService(repo);
        var raised = await service.RaiseAsync(2, 101, new("Pricing", "Review labour charges"), Ct);
        Assert.IsNull(raised.ResolvedAtUtc);
        Assert.AreEqual(BusinessActivityType.DisputeRaised, repo.LastActivity!.EventType);
        var resolved = await service.ResolveAsync(1, 101, new("Charges reviewed; explanation supplied"), Ct);
        Assert.AreEqual(1, resolved.ResolvedByUserId!.Value);
        Assert.IsNotNull(resolved.ResolvedAtUtc);
        Assert.AreEqual(BusinessActivityType.DisputeResolved, repo.LastActivity!.EventType);
        Assert.AreEqual(ComplaintStatus.QuotePending, repo.Complaint.Status);
        Assert.AreEqual(resolved, await service.GetDisputeAsync(2, 101, Ct));
    }

    [TestMethod]
    public async Task Dispute_OtherCustomerCannotReadOrRaise()
    {
        var repo = new Repo();
        var service = new ServiceManagementService(repo);
        var read = await Assert.ThrowsExactlyAsync<WorkflowException>(() => service.GetDisputeAsync(3, 101, Ct));
        var raise = await Assert.ThrowsExactlyAsync<WorkflowException>(() => service.RaiseAsync(3, 101, new("Pricing", "Not mine"), Ct));
        Assert.AreEqual(WorkflowError.NotFound, read.Error);
        Assert.AreEqual(WorkflowError.NotFound, raise.Error);
        Assert.AreEqual(0, repo.Saves);
    }

    [TestMethod]
    public async Task Dispute_RequiresQuotation()
    {
        var repo = new Repo { HasQuote = false };
        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() => new ServiceManagementService(repo).RaiseAsync(2, 101, new("Diagnostic", "Review"), Ct));
        Assert.AreEqual(WorkflowError.Conflict, error.Error);
        Assert.AreEqual(0, repo.Saves);
    }

    [TestMethod]
    public async Task Dispute_CannotRaiseTwiceOrResolveAsCustomer()
    {
        var repo = new Repo();
        var service = new ServiceManagementService(repo);
        await service.RaiseAsync(2, 101, new("Diagnostic", "Review"), Ct);
        var duplicate = await Assert.ThrowsExactlyAsync<WorkflowException>(() => service.RaiseAsync(2, 101, new("Pricing", "Again"), Ct));
        var unauthorized = await Assert.ThrowsExactlyAsync<WorkflowException>(() => service.ResolveAsync(2, 101, new("Close"), Ct));
        Assert.AreEqual(WorkflowError.Conflict, duplicate.Error);
        Assert.AreEqual(WorkflowError.Forbidden, unauthorized.Error);
        Assert.AreEqual(1, repo.Saves);
    }

    [TestMethod]
    public async Task Dispute_ResolutionCannotBeOverwritten()
    {
        var repo = new Repo();
        var service = new ServiceManagementService(repo);
        await service.RaiseAsync(2, 101, new("Diagnostic", "Review"), Ct);
        await service.ResolveAsync(1, 101, new("Original"), Ct);
        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() => service.ResolveAsync(1, 101, new("Overwrite"), Ct));
        Assert.AreEqual(WorkflowError.Conflict, error.Error);
        Assert.AreEqual("Original", repo.Dispute!.Resolution);
        Assert.AreEqual(2, repo.Saves);
    }

    private sealed class Repo : IServiceManagementRepository
    {
        public ServiceRateSettings Rates { get; } = ServiceRateSettings.Create(300m);
        public Complaint Complaint { get; } = new() { ComplaintId = 101, CustomerId = 2, TicketNumber = "TKT-101", Status = ComplaintStatus.QuotePending };
        public RepairDispute? Dispute { get; private set; }
        public bool HasQuote { get; set; } = true;
        public BusinessActivityEvent? LastActivity { get; private set; }
        public int Saves { get; private set; }
        public Task<User?> GetUserAsync(int id, CancellationToken ct) => Task.FromResult<User?>(id is >= 1 and <= 3 ? new User { UserId = id, FullName = "Test user", Role = id == 1 ? UserRole.Admin : UserRole.Customer, IsActive = true } : null);
        public Task<Complaint?> GetComplaintAsync(int id, CancellationToken ct) => Task.FromResult<Complaint?>(id == 101 ? Complaint : null);
        public Task<bool> HasQuoteAsync(int id, CancellationToken ct) => Task.FromResult(HasQuote);
        public Task<ServiceRateSettings> GetRatesAsync(CancellationToken ct) => Task.FromResult(Rates);
        public Task<RepairDispute?> GetDisputeAsync(int id, CancellationToken ct) => Task.FromResult(Dispute);
        public Task<IReadOnlyList<RepairDispute>> ListDisputesAsync(int page, CancellationToken ct) => Task.FromResult<IReadOnlyList<RepairDispute>>(Dispute is null ? [] : [Dispute]);
        public Task SaveAsync(BusinessActivityEvent activity, RepairDispute? newDispute, CancellationToken ct)
        {
            if (newDispute is not null) Dispute = newDispute;
            LastActivity = activity; Saves++;
            return Task.CompletedTask;
        }
    }
}
