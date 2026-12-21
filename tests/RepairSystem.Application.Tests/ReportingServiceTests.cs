using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Application.Contracts.Reporting;
using RepairSystem.Application.Interfaces.Reporting;
using RepairSystem.Application.Services.Reporting;
using RepairSystem.Domain.Enums;

namespace RepairSystem.Application.Tests;

[TestClass]
public sealed class ReportingServiceTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [TestMethod]
    public async Task Statistics_OnlyActiveAdministratorCanRead()
    {
        var repo = new Repo();
        var service = new ReportingService(repo);
        var stats = await service.GetStatisticsAsync(1, Ct);
        Assert.AreEqual(8, stats.Total);
        foreach (var id in new[] { 2, 3, 4, 99 })
        {
            var ex = await Assert.ThrowsExactlyAsync<WorkflowException>(() => service.GetStatisticsAsync(id, Ct));
            Assert.AreEqual(WorkflowError.Forbidden, ex.Error);
        }
        Assert.AreEqual(1, repo.StatisticsCalls);
    }

    [TestMethod]
    public async Task Search_NormalizesTextAndInclusiveUtcDates()
    {
        var repo = new Repo();
        await new ReportingService(repo).SearchAsync(1, new ComplaintSearchRequest
        {
            Search = "  Laptop  ", Status = "InRepair", From = new DateOnly(2026, 12, 1),
            To = new DateOnly(2026, 12, 3), Sort = "oldest", Page = 2, PageSize = 10, TechnicianId = 3
        }, Ct);
        var filter = repo.LastFilter!;
        Assert.AreEqual("Laptop", filter.Search);
        Assert.AreEqual(ComplaintStatus.InRepair, filter.Status!.Value);
        Assert.AreEqual(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), filter.FromUtc!.Value);
        Assert.AreEqual(new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc), filter.BeforeUtc!.Value);
        Assert.IsFalse(filter.NewestFirst);
        Assert.AreEqual(2, filter.Page);
        Assert.AreEqual(10, filter.PageSize);
        Assert.AreEqual(3, filter.TechnicianId!.Value);
    }

    [TestMethod]
    public async Task Search_PassesDatabaseAccountInsteadOfCallerSuppliedScope()
    {
        var repo = new Repo();
        await new ReportingService(repo).SearchAsync(2, new(), Ct);
        Assert.AreEqual(new ReportAccount(2, UserRole.Customer, true), repo.LastActor);
        await new ReportingService(repo).SearchAsync(3, new(), Ct);
        Assert.AreEqual(new ReportAccount(3, UserRole.Technician, true), repo.LastActor);
    }

    [TestMethod]
    public async Task Search_RejectsAdminFiltersForOtherRoles()
    {
        var repo = new Repo();
        var service = new ReportingService(repo);
        foreach (var id in new[] { 2, 3 })
        {
            var ex = await Assert.ThrowsExactlyAsync<WorkflowException>(
                () => service.SearchAsync(id, new() { UnassignedOnly = true }, Ct));
            Assert.AreEqual(WorkflowError.Forbidden, ex.Error);
            ex = await Assert.ThrowsExactlyAsync<WorkflowException>(
                () => service.SearchAsync(id, new() { TechnicianId = 3 }, Ct));
            Assert.AreEqual(WorkflowError.Forbidden, ex.Error);
        }
        Assert.AreEqual(0, repo.SearchCalls);
    }

    [TestMethod]
    public async Task Search_InvalidFiltersNeverReachRepository()
    {
        var repo = new Repo();
        var service = new ReportingService(repo);
        ComplaintSearchRequest[] invalid =
        [
            new() { Page = 0 }, new() { Page = int.MaxValue }, new() { PageSize = 51 },
            new() { Search = new string('a', 101) }, new() { Sort = "unknown" },
            new() { Status = "999" }, new() { Status = "3" }, new() { Status = "InRepair,Assigned" },
            new() { TechnicianId = 0 }, new() { TechnicianId = 3, UnassignedOnly = true },
            new() { From = new DateOnly(2026, 12, 3), To = new DateOnly(2026, 12, 2) },
            new() { To = DateOnly.MaxValue }
        ];
        foreach (var request in invalid)
        {
            var ex = await Assert.ThrowsExactlyAsync<WorkflowException>(() => service.SearchAsync(1, request, Ct));
            Assert.AreEqual(WorkflowError.Invalid, ex.Error);
        }
        Assert.AreEqual(0, repo.SearchCalls);
    }

    [TestMethod]
    public async Task Cursor_NormalizesUtcAndPreservesAuthenticatedScope()
    {
        var repo = new Repo();
        var instant = new DateTimeOffset(2026, 12, 1, 5, 30, 0, TimeSpan.FromHours(5.5));
        await new ReportingService(repo).SearchAsync(2, new ComplaintSearchRequest
        {
            UseCursor = true, Page = 2, AfterCreatedAt = instant, AfterComplaintId = 17
        }, Ct);
        Assert.AreEqual(new ReportAccount(2, UserRole.Customer, true), repo.LastActor);
        Assert.IsTrue(repo.LastFilter!.UseCursor);
        Assert.AreEqual(new ComplaintCursor(instant.UtcDateTime, 17), repo.LastFilter.Cursor);
    }

    [TestMethod]
    public async Task Cursor_RejectsIncompleteOrIncompatibleBoundaries()
    {
        var repo = new Repo();
        var service = new ReportingService(repo);
        var date = DateTimeOffset.UtcNow;
        ComplaintSearchRequest[] invalid =
        [
            new() { AfterComplaintId = 2 },
            new() { UseCursor = true, Page = 2 },
            new() { UseCursor = true, Page = 2, AfterCreatedAt = date },
            new() { UseCursor = true, Page = 2, AfterComplaintId = 5 },
            new() { UseCursor = true, Page = 2, AfterCreatedAt = date, AfterComplaintId = 0 },
            new() { UseCursor = true, Page = 1, AfterCreatedAt = date, AfterComplaintId = 5 },
            new() { Page = 2, AfterCreatedAt = date, AfterComplaintId = 5 }
        ];
        foreach (var request in invalid)
        {
            var ex = await Assert.ThrowsExactlyAsync<WorkflowException>(() => service.SearchAsync(2, request, Ct));
            Assert.AreEqual(WorkflowError.Invalid, ex.Error);
        }
        Assert.AreEqual(0, repo.SearchCalls);
        await service.SearchAsync(2, new() { UseCursor = true }, Ct);
        Assert.IsTrue(repo.LastFilter!.UseCursor);
        Assert.IsNull(repo.LastFilter.Cursor);
    }

    [TestMethod]
    public async Task Search_InactiveAccountNeverQueriesComplaints()
    {
        var repo = new Repo();
        var ex = await Assert.ThrowsExactlyAsync<WorkflowException>(
            () => new ReportingService(repo).SearchAsync(4, new(), Ct));
        Assert.AreEqual(WorkflowError.Forbidden, ex.Error);
        Assert.AreEqual(0, repo.SearchCalls);
    }

    [TestMethod]
    public async Task Report_HidesUnrelatedOrMissingComplaint()
    {
        var repo = new Repo();
        var service = new ReportingService(repo);
        var ex = await Assert.ThrowsExactlyAsync<WorkflowException>(() => service.GetReportAsync(2, 100, Ct));
        Assert.AreEqual(WorkflowError.NotFound, ex.Error);
        Assert.AreEqual(new ReportAccount(2, UserRole.Customer, true), repo.LastActor);
        Assert.AreEqual(100, repo.LastReportId);
    }

    private sealed class Repo : IReportingRepository
    {
        public int StatisticsCalls, SearchCalls, LastReportId;
        public ComplaintSearch? LastFilter;
        public ReportAccount? LastActor;

        public Task<ReportAccount?> FindAccountAsync(int userId, CancellationToken ct)
            => Task.FromResult<ReportAccount?>(userId switch
            {
                1 => new(1, UserRole.Admin, true),
                2 => new(2, UserRole.Customer, true),
                3 => new(3, UserRole.Technician, true),
                4 => new(4, UserRole.Admin, false),
                _ => null
            });

        public Task<DashboardStatistics> GetStatisticsAsync(CancellationToken ct)
        {
            StatisticsCalls++;
            return Task.FromResult(new DashboardStatistics([], 8, 5, 2, 1, 2, 1, 3, 1, 0, 3, []));
        }

        public Task<ComplaintSearchPage> SearchAsync(ReportAccount actor, ComplaintSearch search, CancellationToken ct)
        {
            SearchCalls++;
            LastActor = actor;
            LastFilter = search;
            return Task.FromResult(new ComplaintSearchPage(search.Page, search.PageSize, 0, []));
        }

        public Task<RepairReport?> GetReportAsync(ReportAccount actor, int complaintId, CancellationToken ct)
        {
            LastActor = actor;
            LastReportId = complaintId;
            return Task.FromResult<RepairReport?>(null);
        }
    }
}
