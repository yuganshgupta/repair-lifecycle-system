using System.Collections.Concurrent;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using RepairSystem.Application.Contracts.Assignments;
using RepairSystem.Application.Contracts.Complaints;
using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Application.Contracts.ServiceManagement;
using RepairSystem.Application.Contracts.Users;
using RepairSystem.Application.Services.Assignments;
using RepairSystem.Application.Services.Auth;
using RepairSystem.Application.Services.Complaints;
using RepairSystem.Application.Services.RepairWorkflow;
using RepairSystem.Application.Services.ServiceManagement;
using RepairSystem.Domain.Entities;
using RepairSystem.Domain.Enums;
using RepairSystem.Infrastructure.Data;
using RepairSystem.Infrastructure.Repositories.Assignments;
using RepairSystem.Infrastructure.Repositories.Complaints;
using RepairSystem.Infrastructure.Repositories.RepairWorkflow;
using RepairSystem.Infrastructure.Repositories.ServiceManagement;
using RepairSystem.Infrastructure.Repositories.Users;

// This executable never opens the application database or reads its configuration.
if (args.Length != 0)
{
    Console.Error.WriteLine("This lab takes no connection string or arguments. It uses a unique local database.");
    return 2;
}
using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(8));
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
return await new ConsistencyLab(cancellation.Token).RunAsync();

internal sealed partial class ConsistencyLab(CancellationToken ct)
{
    private readonly string _database = "RepairConsistencyLab_" + Guid.NewGuid().ToString("N");
    private int _passed;

    private DbContextOptions<RepairDbContext> Options(SaveChangesInterceptor? interceptor = null)
    {
        var connection = new SqlConnectionStringBuilder
        {
            DataSource = @"(localdb)\MSSQLLocalDB",
            InitialCatalog = _database,
            IntegratedSecurity = true,
            TrustServerCertificate = true,
            ConnectTimeout = 30,
            MultipleActiveResultSets = false
        };
        var builder = new DbContextOptionsBuilder<RepairDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.CommandTimeout(30));
        if (interceptor is not null) builder.AddInterceptors(interceptor);
        return builder.Options;
    }

    private RepairDbContext Open() => new(Options());

    public async Task<int> RunAsync()
    {
        var created = false;
        var failed = false;
        try
        {
            Console.WriteLine($"Creating isolated LocalDB database: {_database}");
            await using (var db = Open())
            {
                created = await db.Database.EnsureCreatedAsync(ct);
                Check(created, "Unexpected pre-existing lab database.");
            }

            await RunCase("Two-save complaint rollback (standalone)", () => RollbackAsync(false));
            await RunCase("Two-save complaint rollback (outer transaction)", () => RollbackAsync(true));
            await RunCase("Complaint creation commits history and activity", CreateSuccessfullyAsync);
            await RunCase("Assignment rolls back when history violates foreign key", FailedAssignmentAsync);
            await RunCase("Two stale tracked complaint versions", StaleComplaintAsync);
            await RunCase("Two technicians claim one ticket", ClaimRaceAsync);
            await RunCase("Claim versus technician deactivation", () => AssignmentVsDeactivationAsync(false));
            await RunCase("Admin assignment versus technician deactivation", () => AssignmentVsDeactivationAsync(true));
            await RunCase("Complaint creation versus customer deactivation", CreateVsDeactivateAsync);
            await RunCase("Administrator transfer versus technician diagnosis", MoveVsStatusAsync);
            await RunCase("Reassignment versus recipient deactivation", MoveVsDeactivateAsync);
            await RunCase("Duplicate repair completion", CompleteRaceAsync);
            await RunCase("Opposite quotation decisions", QuoteRaceAsync);
            await RunCase("Two administrators update the same service rates", RateRaceAsync);
            await RunCase("Existing quotation preserves its price snapshot", RateSnapshotAsync);
            await RunCase("Two administrators resolve the same dispute", DisputeRaceAsync);
            await RunCase("Two administrators deactivate one another", LastAdminRaceAsync);
            await RunCase("Read lock blocks an update", () => VerifyBlockingAsync(holdReadLock: true));
            await RunCase("Write lock blocks an update", () => VerifyBlockingAsync(holdReadLock: false));
        }
        catch (Exception ex)
        {
            failed = true;
            Console.Error.WriteLine($"FAIL after {_passed} cases: {ex}");
        }
        finally
        {
            if (created)
            {
                try
                {
                    SqlConnection.ClearAllPools();
                    await using var cleanup = Open();
                    Check(await cleanup.Database.EnsureDeletedAsync(CancellationToken.None), "Lab cleanup did not delete its database.");
                    Console.WriteLine($"Removed isolated lab database: {_database}");
                }
                catch (Exception ex)
                {
                    failed = true;
                    Console.Error.WriteLine($"Cleanup failed for {_database}: {ex.Message}");
                }
            }
        }
        Console.WriteLine($"{_passed}/19 consistency scenarios passed.");
        return failed ? 1 : 0;
    }

    private async Task RunCase(string name, Func<Task> test)
    {
        ct.ThrowIfCancellationRequested();
        Console.WriteLine($"--- {name} ---");
        await test();
        _passed++;
        Console.WriteLine("PASS");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static User NewUser(UserRole role) => new()
    {
        FullName = $"Lab {role}", Email = $"{Guid.NewGuid():N}@example.invalid",
        PasswordHash = "synthetic-not-a-credential", Role = role, IsActive = true
    };

    private static Complaint NewComplaint(int customerId, int? techId = null, ComplaintStatus status = ComplaintStatus.Submitted) =>
        new()
        {
            CustomerId = customerId, TicketNumber = $"LAB-{Guid.NewGuid():N}",
            AssignedTechnicianId = techId, Status = status,
            DeviceType = "Laptop", DeviceBrand = "Lab", DeviceModel = "Synthetic",
            IssueDescription = "Synthetic issue for database tests."
        };

    private sealed record Fixture(int Customer, int TechA, int TechB, int AdminA, int AdminB, int Complaint);

    private async Task<Fixture> SeedAsync(ComplaintStatus status = ComplaintStatus.Submitted, bool withComplaint = true)
    {
        await using var db = Open();
        var customer = NewUser(UserRole.Customer);
        var techA = NewUser(UserRole.Technician);
        var techB = NewUser(UserRole.Technician);
        var adminA = NewUser(UserRole.Admin);
        var adminB = NewUser(UserRole.Admin);
        db.Users.AddRange(customer, techA, techB, adminA, adminB);
        await db.SaveChangesAsync(ct);
        int complaintId = 0;
        if (withComplaint)
        {
            var complaint = NewComplaint(customer.UserId, status == ComplaintStatus.Submitted ? null : techA.UserId, status);
            db.Complaints.Add(complaint);
            await db.SaveChangesAsync(ct);
            complaintId = complaint.ComplaintId;
        }
        return new(customer.UserId, techA.UserId, techB.UserId, adminA.UserId, adminB.UserId, complaintId);
    }

    private static ComplaintService Complaints(RepairDbContext db) => new(new ComplaintRepository(db), new UserRepository(db));
    private static AuthService Accounts(RepairDbContext db) => new(new UserRepository(db), new PasswordHasher<User>());
    private static TicketAssignmentService Assignment(RepairDbContext db) => new(new TicketAssignmentRepository(db));
    private static RepairWorkflowService Workflow(RepairDbContext db) => new(new RepairWorkflowRepository(db));
    private static ServiceManagementService Management(RepairDbContext db) => new(new ServiceManagementRepository(db));
    private static CreateComplaintRequestDto Request() => new()
    {
        DeviceType = "Laptop", DeviceBrand = "Lab", DeviceModel = "Synthetic",
        IssueDescription = "Synthetic issue for database tests."
    };

    private async Task RollbackAsync(bool outer)
    {
        var f = await SeedAsync(withComplaint: false);
        int generated = 0;
        var complaint = NewComplaint(f.Customer);
        await using (var db = Open())
        {
            async Task<bool> Save()
            {
                await new ComplaintRepository(db).AddWithHistoryAndActivityAsync(complaint,
                    new ComplaintStatusHistory { PreviousStatus = null, NewStatus = ComplaintStatus.Submitted,
                        ChangedByUserId = f.Customer, ChangedAt = DateTime.UtcNow },
                    saved =>
                    {
                        generated = saved.ComplaintId;
                        throw new InvalidOperationException("Injected failure after first SaveChanges.");
                    });
                return true;
            }
            try
            {
                if (outer) await new UserRepository(db).ExecuteAccountChangeAsync(Save);
                else await Save();
                throw new InvalidOperationException("Expected rollback failure injection.");
            }
            catch (InvalidOperationException ex) when (ex.Message == "Injected failure after first SaveChanges.") { }
        }
        await using var verify = Open();
        Check(generated > 0, "Failure was not injected after identity generation.");
        Check(!await verify.Complaints.AnyAsync(x => x.ComplaintId == generated, ct), "Complaint survived rollback.");
        Check(!await verify.ComplaintStatusHistories.AnyAsync(x => x.ComplaintId == generated, ct), "History survived rollback.");
        Check(!await verify.BusinessActivityEvents.AnyAsync(x => x.ComplaintId == generated, ct), "Activity survived rollback.");
    }

    private async Task CreateSuccessfullyAsync()
    {
        var f = await SeedAsync(withComplaint: false);
        int id;
        await using (var db = Open())
            id = (await Complaints(db).CreateCustomerComplaintAsync(f.Customer, Request())).ComplaintId;
        await using var verify = Open();
        Check(await verify.Complaints.AnyAsync(x => x.ComplaintId == id && x.CustomerId == f.Customer, ct), "Complaint missing.");
        await CheckCountsAsync(verify, id, 1, 1);
    }

    private async Task FailedAssignmentAsync()
    {
        var f = await SeedAsync();
        await using (var db = Open())
        {
            var repository = new ComplaintRepository(db);
            var complaint = await repository.GetByIdAsync(f.Complaint) ?? throw new InvalidOperationException("Missing fixture.");
            complaint.AssignToTechnician(f.TechA);
            var history = new ComplaintStatusHistory { ComplaintId = f.Complaint,
                PreviousStatus = ComplaintStatus.Submitted, NewStatus = ComplaintStatus.Assigned,
                ChangedByUserId = int.MaxValue, ChangedAt = DateTime.UtcNow };
            var activity = BusinessActivityEvent.Create(BusinessActivityType.TechnicianAssigned,
                "Lab Admin", "Admin", "Lab assignment", "Intentional invalid history foreign key.",
                actorUserId: f.AdminA, targetUserId: f.TechA, complaintId: f.Complaint);
            try
            {
                await repository.SaveAssignmentAsync(complaint, history, activity);
                throw new InvalidOperationException("Expected SQL foreign-key failure.");
            }
            catch (Exception ex) when (SqlServerErrors.HasNumber(ex, 547)) { }
        }
        await using var verify = Open();
        var c = await verify.Complaints.SingleAsync(x => x.ComplaintId == f.Complaint, ct);
        Check(c.Status == ComplaintStatus.Submitted && c.AssignedTechnicianId is null, "Assignment survived failed save.");
        await CheckCountsAsync(verify, f.Complaint, 0, 0);
    }

    private async Task StaleComplaintAsync()
    {
        var f = await SeedAsync();
        await using var a = Open();
        await using var b = Open();
        var first = await a.Complaints.SingleAsync(x => x.ComplaintId == f.Complaint, ct);
        var stale = await b.Complaints.SingleAsync(x => x.ComplaintId == f.Complaint, ct);
        first.AssignToTechnician(f.TechA);
        stale.AssignToTechnician(f.TechB);
        await a.SaveChangesAsync(ct);
        try
        {
            await b.SaveChangesAsync(ct);
            throw new InvalidOperationException("Stale rowversion was accepted.");
        }
        catch (DbUpdateConcurrencyException) { }
        await using var verify = Open();
        Check(await verify.Complaints.AnyAsync(x => x.ComplaintId == f.Complaint && x.AssignedTechnicianId == f.TechA, ct),
            "Winning assignment was overwritten.");
    }

    // Every race pauses each independent context immediately before its first
    // SaveChanges. Both sides must reach the gate; no scheduling sleeps or
    // unrestricted retries can make a sequential test pass accidentally.
    private async Task RaceAsync(Func<RepairDbContext, Task> left, Func<RepairDbContext, Task> right)
    {
        var gate = new TwoPartySaveGate();
        async Task<string> Run(Func<RepairDbContext, Task> action)
        {
            await using var db = new RepairDbContext(Options(gate));
            try { await action(db); return "committed"; }
            catch (WorkflowException ex) when (ex.Error == WorkflowError.Conflict) { return "workflow conflict"; }
            catch (DbUpdateConcurrencyException) { return "rowversion/revision conflict"; }
            catch (AccountChangeConflictException) { return "account change conflict"; }
            catch (Exception ex) when (SqlServerErrors.HasNumber(ex, 1205)) { return "SQL deadlock victim"; }
        }

        var results = await Task.WhenAll(Run(left), Run(right));
        Console.WriteLine($"  outcomes: {results[0]} | {results[1]}");
        Check(gate.Arrived == 2, "Both independent contexts did not reach SaveChanges.");
        Check(results.Count(x => x == "committed") == 1, "Expected exactly one successful write.");
    }

    private async Task ClaimRaceAsync()
    {
        var f = await SeedAsync();
        await RaceAsync(db => Assignment(db).ClaimAsync(f.Complaint, f.TechA, ct),
            db => Assignment(db).ClaimAsync(f.Complaint, f.TechB, ct));
        await using var verify = Open();
        var complaint = await verify.Complaints.SingleAsync(x => x.ComplaintId == f.Complaint, ct);
        Check(complaint.Status == ComplaintStatus.Assigned &&
            (complaint.AssignedTechnicianId == f.TechA || complaint.AssignedTechnicianId == f.TechB), "Invalid winner.");
        await CheckCountsAsync(verify, f.Complaint, 1, 1);
    }

    private async Task AssignmentVsDeactivationAsync(bool legacy)
    {
        var f = await SeedAsync();
        await RaceAsync(async db =>
        {
            if (legacy)
                Check(await Complaints(db).AssignTechnicianAsync(f.Complaint, f.TechA, f.AdminA) ==
                    ComplaintAssignmentResult.Assigned, "Assignment did not succeed.");
            else await Assignment(db).ClaimAsync(f.Complaint, f.TechA, ct);
        }, async db => Check(await Accounts(db).UpdateUserStatusAsync(f.AdminA, f.TechA, false) ==
            UserStatusUpdateResult.Updated, "Deactivation did not succeed."));
        await using var verify = Open();
        var complaint = await verify.Complaints.SingleAsync(x => x.ComplaintId == f.Complaint, ct);
        var user = await verify.Users.SingleAsync(x => x.UserId == f.TechA, ct);
        bool assigned = complaint.AssignedTechnicianId == f.TechA;
        Check(assigned == user.IsActive, "Assignment and account state disagree.");
        Check(complaint.Status == (assigned ? ComplaintStatus.Assigned : ComplaintStatus.Submitted), "Incorrect status.");
        await CheckCountsAsync(verify, f.Complaint, assigned ? 1 : 0, assigned ? 1 : 0);
        Check(await verify.BusinessActivityEvents.CountAsync(x => x.TargetUserId == f.TechA &&
            x.EventType == BusinessActivityType.UserDeactivated, ct) == (assigned ? 0 : 1), "Incorrect deactivation audit.");
    }

    private async Task CreateVsDeactivateAsync()
    {
        var f = await SeedAsync(withComplaint: false);
        await RaceAsync(async db => { await Complaints(db).CreateCustomerComplaintAsync(f.Customer, Request()); },
            async db => Check(await Accounts(db).UpdateUserStatusAsync(f.AdminA, f.Customer, false) ==
                UserStatusUpdateResult.Updated, "Deactivation did not succeed."));
        await using var verify = Open();
        var user = await verify.Users.SingleAsync(x => x.UserId == f.Customer, ct);
        var ids = await verify.Complaints.Where(x => x.CustomerId == f.Customer).Select(x => x.ComplaintId).ToListAsync(ct);
        Check(ids.Count == (user.IsActive ? 1 : 0), "Inactive customer acquired an open complaint.");
        if (user.IsActive) await CheckCountsAsync(verify, ids.Single(), 1, 1);
        Check(await verify.BusinessActivityEvents.CountAsync(x => x.TargetUserId == f.Customer &&
            x.EventType == BusinessActivityType.UserDeactivated, ct) == (user.IsActive ? 0 : 1), "Incorrect account audit.");
    }

    private async Task MoveVsStatusAsync()
    {
        var f = await SeedAsync(ComplaintStatus.Assigned);
        await RaceAsync(db => Assignment(db).MoveAsync(f.Complaint, f.AdminA, new MoveAssignmentRequest(f.TechB, f.TechA, "Lab transfer"), ct),
            async db => Check(await Complaints(db).UpdateTechnicianComplaintStatusAsync(f.Complaint, f.TechA,
                ComplaintStatus.InDiagnosis) == TechnicianStatusUpdateResult.Updated, "Status update did not succeed."));
        await using var verify = Open();
        var c = await verify.Complaints.SingleAsync(x => x.ComplaintId == f.Complaint, ct);
        bool moved = c.AssignedTechnicianId == f.TechB;
        Check(moved ? c.Status == ComplaintStatus.Assigned :
            c.AssignedTechnicianId == f.TechA && c.Status == ComplaintStatus.InDiagnosis, "Mixed stale mutations.");
        await CheckCountsAsync(verify, f.Complaint, moved ? 0 : 1, 1);
    }

    private async Task MoveVsDeactivateAsync()
    {
        var f = await SeedAsync(ComplaintStatus.Assigned);
        await RaceAsync(db => Assignment(db).MoveAsync(f.Complaint, f.AdminA,
                new MoveAssignmentRequest(f.TechB, f.TechA, "Lab transfer"), ct),
            async db => Check(await Accounts(db).UpdateUserStatusAsync(f.AdminA, f.TechB, false) ==
                UserStatusUpdateResult.Updated, "Deactivation did not succeed."));
        await using var verify = Open();
        var complaint = await verify.Complaints.SingleAsync(x => x.ComplaintId == f.Complaint, ct);
        var target = await verify.Users.SingleAsync(x => x.UserId == f.TechB, ct);
        bool moved = complaint.AssignedTechnicianId == f.TechB;
        Check(moved == target.IsActive && complaint.Status == ComplaintStatus.Assigned &&
            (moved || complaint.AssignedTechnicianId == f.TechA), "Reassignment/account mismatch.");
        await CheckCountsAsync(verify, f.Complaint, 0, moved ? 1 : 0);
        Check(await verify.BusinessActivityEvents.CountAsync(x => x.TargetUserId == f.TechB &&
            x.EventType == BusinessActivityType.UserDeactivated, ct) == (moved ? 0 : 1), "Incorrect account audit.");
    }

    private async Task CompleteRaceAsync()
    {
        var f = await SeedAsync(ComplaintStatus.InRepair);
        await using (var setup = Open())
        {
            var entered = DateTime.UtcNow.AddMinutes(-1);
            setup.ComplaintStatusHistories.Add(new ComplaintStatusHistory { ComplaintId = f.Complaint,
                PreviousStatus = ComplaintStatus.Approved, NewStatus = ComplaintStatus.InRepair,
                ChangedByUserId = f.TechA, ChangedAt = entered });
            // Small PNG fixture. Image decoding is tested separately at the API boundary.
            byte[] photo = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAFklEQVR4nGOUS9nHwMDAxMDAwMDAAAAOigFEJGMdqgAAAABJRU5ErkJggg==");
            setup.Attachments.Add(new Attachment { ComplaintId = f.Complaint, UploadedByUserId = f.TechA,
                Purpose = AttachmentPurpose.RepairProgressProof, FilePath = $"{Guid.NewGuid():N}.png",
                ImageData = photo, FileSizeBytes = photo.Length, ContentType = "image/png", UploadedAt = entered.AddSeconds(1) });
            await setup.SaveChangesAsync(ct);
        }
        async Task Complete(RepairDbContext db) => Check(await Complaints(db).UpdateTechnicianComplaintStatusAsync(
            f.Complaint, f.TechA, ComplaintStatus.Completed) == TechnicianStatusUpdateResult.Updated, "Completion did not succeed.");
        await RaceAsync(Complete, Complete);
        await using var verify = Open();
        Check(await verify.Complaints.AnyAsync(x => x.ComplaintId == f.Complaint && x.Status == ComplaintStatus.Completed, ct), "Not completed.");
        await CheckCountsAsync(verify, f.Complaint, 2, 1); // one baseline history + one completion
    }

    private async Task<int> SeedQuoteAsync(Fixture f)
    {
        await using var db = Open();
        var quote = Quote.Create(f.Complaint, f.TechA, false, "Warranty expired", 300m,
            "Synthetic diagnosis", [(QuoteItemType.Part, "Replacement part", 1, 500m)]);
        db.Quotes.Add(quote);
        await db.SaveChangesAsync(ct);
        return quote.QuoteId;
    }

    private async Task QuoteRaceAsync()
    {
        var f = await SeedAsync(ComplaintStatus.QuotePending);
        int quoteId = await SeedQuoteAsync(f);
        await RaceAsync(async db => { await Workflow(db).DecideQuoteAsync(f.Complaint, f.Customer, new QuoteDecisionRequest(true, null), ct); },
            async db => { await Workflow(db).DecideQuoteAsync(f.Complaint, f.Customer, new QuoteDecisionRequest(false, "Declined"), ct); });
        await using var verify = Open();
        var q = await verify.Quotes.SingleAsync(x => x.QuoteId == quoteId, ct);
        var c = await verify.Complaints.SingleAsync(x => x.ComplaintId == f.Complaint, ct);
        Check(q.CustomerDecision == QuoteDecision.Accepted && c.Status == ComplaintStatus.Approved ||
            q.CustomerDecision == QuoteDecision.Rejected && c.Status == ComplaintStatus.Cancelled, "Decision and status disagree.");
        await CheckCountsAsync(verify, f.Complaint, 1, 1);
    }

    private async Task RateRaceAsync()
    {
        var f = await SeedAsync(withComplaint: false);
        long revision;
        await using (var db = Open()) revision = (await db.ServiceRateSettings.SingleAsync(ct)).Revision;
        await RaceAsync(async db => { await Management(db).UpdateRatesAsync(f.AdminA, new(400m, 600m, revision), ct); },
            async db => { await Management(db).UpdateRatesAsync(f.AdminB, new(500m, 700m, revision), ct); });
        await using var verify = Open();
        var settings = await verify.ServiceRateSettings.SingleAsync(ct);
        Check(settings.Revision == revision + 1, "Revision advanced incorrectly.");
        Check(settings.InspectionFee == 400m && settings.LaborRate == 600m ||
            settings.InspectionFee == 500m && settings.LaborRate == 700m, "Mixed rate settings.");
        Check(await verify.BusinessActivityEvents.CountAsync(x => x.EventType == BusinessActivityType.ServiceRatesUpdated, ct) == 1,
            "Duplicate rate activity.");
    }

    private async Task RateSnapshotAsync()
    {
        var f = await SeedAsync(ComplaintStatus.QuotePending);
        int quoteId = await SeedQuoteAsync(f);
        await using (var db = Open())
        {
            var current = await Management(db).GetRatesAsync(ct);
            await Management(db).UpdateRatesAsync(f.AdminA, new(800m, 900m, current.Revision), ct);
        }
        await using var verify = Open();
        var q = await verify.Quotes.SingleAsync(x => x.QuoteId == quoteId, ct);
        Check(q.InspectionFee == 300m && q.EstimatedTotalCost == 500m, "Existing quote was repriced.");
        Check((await verify.ServiceRateSettings.SingleAsync(ct)).InspectionFee == 800m, "New service rate not persisted.");
    }

    private async Task DisputeRaceAsync()
    {
        var f = await SeedAsync(ComplaintStatus.QuotePending);
        await SeedQuoteAsync(f);
        await using (var db = Open())
        {
            db.RepairDisputes.Add(RepairDispute.Raise(f.Complaint, "Pricing", "Synthetic concern"));
            await db.SaveChangesAsync(ct);
        }
        await RaceAsync(async db => { await Management(db).ResolveAsync(f.AdminA, f.Complaint, new("First resolution"), ct); },
            async db => { await Management(db).ResolveAsync(f.AdminB, f.Complaint, new("Second resolution"), ct); });
        await using var verify = Open();
        var dispute = await verify.RepairDisputes.SingleAsync(x => x.ComplaintId == f.Complaint, ct);
        Check(dispute.ResolvedAtUtc.HasValue &&
            (dispute.ResolvedByUserId == f.AdminA && dispute.Resolution == "First resolution" ||
             dispute.ResolvedByUserId == f.AdminB && dispute.Resolution == "Second resolution"), "Mixed resolution.");
        await CheckCountsAsync(verify, f.Complaint, 0, 1);
    }

    private async Task LastAdminRaceAsync()
    {
        var f = await SeedAsync(withComplaint: false);
        // All prior fixtures are synthetic. Reduce the lab's active-admin population
        // to precisely these two admins to exercise the last-admin rule.
        await using (var setup = Open())
            await setup.Users.Where(x => x.Role == UserRole.Admin && x.UserId != f.AdminA && x.UserId != f.AdminB)
                .ExecuteUpdateAsync(x => x.SetProperty(u => u.IsActive, false), ct);
        await RaceAsync(async db => Check(await Accounts(db).UpdateUserStatusAsync(f.AdminA, f.AdminB, false) == UserStatusUpdateResult.Updated,
                "First deactivation did not succeed."),
            async db => Check(await Accounts(db).UpdateUserStatusAsync(f.AdminB, f.AdminA, false) == UserStatusUpdateResult.Updated,
                "Second deactivation did not succeed."));
        await using var verify = Open();
        Check(await verify.Users.CountAsync(x => x.Role == UserRole.Admin && x.IsActive, ct) == 1, "Last administrator lost.");
        Check(await verify.BusinessActivityEvents.CountAsync(x => x.EventType == BusinessActivityType.UserDeactivated &&
            (x.TargetUserId == f.AdminA || x.TargetUserId == f.AdminB), ct) == 1, "Incorrect admin audit.");
    }

    private async Task CheckCountsAsync(RepairDbContext db, int id, int histories, int activities)
    {
        Check(await db.ComplaintStatusHistories.CountAsync(x => x.ComplaintId == id, ct) == histories, "Incorrect history count.");
        Check(await db.BusinessActivityEvents.CountAsync(x => x.ComplaintId == id, ct) == activities, "Incorrect activity count.");
    }

    private sealed class TwoPartySaveGate : SaveChangesInterceptor
    {
        private readonly ConcurrentDictionary<Guid, byte> _contexts = new();
        private readonly TaskCompletionSource<bool> _both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;
        public int Arrived => Volatile.Read(ref _arrived);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_contexts.TryAdd(eventData.Context!.ContextId.InstanceId, 0))
            {
                if (Interlocked.Increment(ref _arrived) == 2) _both.TrySetResult(true);
                await _both.Task.WaitAsync(TimeSpan.FromSeconds(25), cancellationToken);
            }
            return result;
        }
    }
}
