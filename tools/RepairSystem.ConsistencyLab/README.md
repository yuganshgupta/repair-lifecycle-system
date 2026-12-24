# Batch G — Transactions, concurrency and consistency

Training experiment following the complaint-query performance work (49b0e73).

## G1. Review transaction boundaries

Existing mechanisms:
- Complaint creation already used two saves in one explicit transaction so that the generated complaint identity could be included in the business activity record.
- Assignment, status updates, quote submission/decision and dispute resolution save related mutations and history/activity within one SaveChanges call.
- SQL Server complaint and dispute rowversions and the service-rate revision already detect stale writes. These mechanisms were not newly introduced by Batch G.
- Account updates already had a Serializable transaction around their validation and write.

A gap remained: ticket assignment read an active user, then saved a complaint without sharing the account-change isolation boundary. Optimistic concurrency on the complaint alone cannot detect a change to a different Users row.

## G2. Real SQL Server consistency laboratory

Run this independent console project on Windows with the .NET SDK and SQL Server LocalDB available:

    dotnet run --project tools/RepairSystem.ConsistencyLab/RepairSystem.ConsistencyLab.csproj -c Release

It creates a uniquely named RepairConsistencyLab_* database on (localdb)\MSSQLLocalDB, uses EnsureCreated against the current EF model, inserts synthetic test records, and deletes its own database in a finally block. No application configuration, existing database or migrations are used. It is deliberately separate from the main application test projects.

Every concurrency scenario uses independently tracked DbContexts and a shared SaveChangesInterceptor that pauses both sides immediately before their first save. It does not rely on a scheduling sleep. After both sides reach the gate, one write must succeed and the conflicting one must fail; a fresh context verifies the final data and relevant audit/history counts. Unexpected exceptions, a gate timeout or a failed invariant cause a nonzero exit. A SQL Server deadlock victim (1205) is an acceptable conflict, not a successful write.

Scenarios (expected outcomes, not measured until the lab executes):
1. Standalone complaint creation: throw after the first save/identity generation; no complaint, history or activity remains.
2. The same failure within the outer account-sensitive transaction rolls back all writes.
3. Successful complaint creation commits the complaint, initial history and event.
4. Invalid history foreign key causes assignment and event to roll back.
5. Two tracked copies of the same complaint cannot both update a stale rowversion.
6. Two technicians claim the same complaint; one assignment, one history, one event.
7. Claim and technician deactivation cannot produce an inactive assignee.
8. Legacy administrator assignment versus deactivation maintains the same invariant.
9. Customer complaint creation versus deactivation cannot create an open complaint for an inactive customer.
10. Reassignment versus diagnosis cannot combine conflicting stale mutations.
11. Reassignment versus recipient deactivation cannot leave an inactive assignee.
12. Duplicate repair completion persists only one completion event and status change.
13. Opposite quotation decisions persist one consistent quote decision and complaint status.
14. Two service-rate edits with the same revision result in one update and audit event.
15. A later rate change does not reprice an already-issued quotation.
16. Two dispute resolutions persist one administrator's consistent resolution and activity.
17. Concurrent attempts by two administrators to deactivate each other leave at least one active administrator.

The first Windows run passed five scenarios, then exposed an exception-classification defect in the claim race: SQL Server correctly selected a deadlock victim (1205), but EF Core wrapped the DbUpdateException in an InvalidOperationException. Batch G's follow-up uses SqlServerErrors.HasNumber to inspect the typed inner exception chain in the lab, account-change repository and API middleware. It recognizes real SQL error numbers rather than parsing exception-message text. Serializable isolation and all post-race invariant assertions remain unchanged; no automatic retry has been introduced.

The lab stops at the first failure. If interrupted forcibly before cleanup, check the printed unique database name before manually removing anything. It never drops an existing application database.

## G3. Cross-record guards

- ComplaintService.CreateCustomerComplaintAsync and AssignTechnicianAsync execute within the existing IUserRepository.ExecuteAccountChangeAsync Serializable transaction. The application revalidates the actor's current account state within that transaction.
- ComplaintRepository.AddWithHistoryAndActivityAsync reuses an existing EF transaction, or creates its own when invoked independently. The outer transaction owner commits.
- TicketAssignmentService.ClaimAsync and MoveAsync invoke ITicketAssignmentRepository.ExecuteWriteAsync. The concrete repository wraps actor/recipient validation, complaint validation, mutation and persistence in a Serializable transaction.
- AuthService.UpdateUserStatusAsync rechecks the actual administrator's active role under the existing transaction and records UserActivated/UserDeactivated in the same save as the account change. AuthController maps a stale authority result to 403.
- The existing open-complaint guard and last-active-admin guard are retained.

Serializable prevents a competing transaction from invalidating the user/complaint predicates while the protected operation is being committed. SQL Server uses locks to enforce this isolation; a deadlock can force one competing transaction to roll back. Do not blindly retry business writes using stale decisions. Return a conflict and request a refresh.

Rowversion serves a different purpose: it detects that a particular row was modified after EF read it. Both mechanisms complement each other.

## G4. API exception handling and structured logging

ApiExceptionMiddleware centralizes WorkflowException mapping (400/403/404/409), optimistic concurrency failures (409), account-change conflicts (409), SQL deadlocks (409), and unexpected exceptions (sanitized 500). It returns application/problem+json with status, title, detail, the existing message field and a traceId. Error responses use no-store. The outer Serilog request logging middleware sees the resulting HTTP status.

Known validation responses from existing controllers remain intact, including localized ArgumentException handling. Unexpected argument exceptions reaching the middleware are not automatically treated as client validation failures. Exceptions after a response starts are not replaced with a second response. Client disconnections do not get an artificial 500.

Structured rejection/error events contain the exception type, status where relevant and correlation identifier, not raw exception messages, credentials or image contents. This deliberately minimizes logging of sensitive internal values; full forensic traces would require a separately secured logging policy.

## G5. Regression and manual verification

The batch adds service regression tests, middleware contract tests and an API status-authority test; it adjusts direct controller tests to expect typed errors now handled by the middleware at the HTTP boundary. Run the main suite, Debug/Release builds and this lab before committing. No EF model changes, application migrations or new package references are required.

Suggested manual checks:
- Sign in as two technicians, open the same available complaint, attempt to claim it in both sessions; refresh after a 409.
- Try deactivating the technician with that active ticket.
- Reassign it; verify any existing quote, photographic proof and repair progress remain.
- Check that a valid activation or deactivation produces a single business activity entry; blocked operations should not add one.
- Verify customer and technician screens can still display the message from a rejected operation.

Scope: this is not an exhaustive proof of all possible concurrent requests. Batch H rechecks attachment authorization in a short transaction after image decoding. EF test doubles check business logic but do not reproduce SQL Server locking. EnsureCreated tests the latest model, not upgrading an older database through migrations. Benchmark transaction overhead separately if needed. The application remains a training project; there is no deployment or load-test requirement.

## Batch H: observing SQL Server blocking

The lab now runs 19 scenarios. The last two use separate connections to its isolated database.
One holds a read lock by using Repeatable Read. The other updates the same complaint and holds the write lock open.
In both cases the second connection attempts an update, expects SQL Server error 1222 after a one-second lock timeout,
and retries successfully after the first transaction rolls back.

The lab prints lock resource, mode and status from sys.dm_tran_locks when permissions allow.
Lock granularity can vary by query plan and SQL Server configuration. A lock timeout indicates waiting;
a deadlock (error 1205) indicates a circular dependency for which SQL Server selected a victim.
