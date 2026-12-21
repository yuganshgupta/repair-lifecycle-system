# Batch F — Database performance laboratory

A practical training exercise for RepairLifecycleSystem after Batch E. This is
not an application migration or deployment. The only installed files are under
`tools/RepairSystem.PerformanceLab/`. The existing API, Web, Domain, Application
and Infrastructure projects and solution file remain unchanged.

## Run

From the repository root on Windows with the .NET SDK and SQL Server LocalDB:

```powershell
dotnet run -c Release --project tools/RepairSystem.PerformanceLab -- --rows 60000 --iterations 5 --output "$HOME\Downloads\RepairPerf-F"
```

Choose a fresh empty output directory for each run. Rows range from 5,000 to
100,000; repetitions from 3 to 15. Lower counts let you do a quick initial run.
Stop the application first if it is consuming substantial CPU or memory.
Have sufficient free disk space for a temporary SQL Server database and its log.

## Safety and data

The database is a fresh random name beginning with `RepairPerformanceLab_` on
`(localdb)\MSSQLLocalDB`. It uses the current Infrastructure DbContext model and
EnsureCreated, not the application's existing database or migration history.
It does not read appsettings or secret configuration. All rows are synthetic.
The 32 binary attachments are intentionally not real photographs and must
never be imported into the application. Candidate indexes only exist in this
lab. The tool attempts to remove its own confirmed-created database in finally,
including on ordinary cancellation. If the process is forcibly killed or SQL
Server cleanup fails, the console prints the exact lab database name; check
that name in SSMS before removing it yourself.

## What the experiments do

- **F1:** inventory actual SQL Server indexes in the synthetic database before
  and after adding three candidate date/ID indexes, scoped by role where useful.
  `Inspect-RepairDatabase.sql` is an optional read-only SSMS inventory of the
  existing development database; it does not read personal data or change it.
- **F2:** output EF-generated SQL (ToQueryString), STATISTICS IO/TIME and actual
  SQL Server Showplan XML captured using intercepted parameterized commands.
  Open a .sqlplan file in SSMS. Identify Sort, Index Seek, Index Scan, Key Lookup,
  actual/estimated rows, reads and any spills. Plan execution is separate from
  timed measurements. If plan capture fails, the lab records warnings.
- **F3:** compare full Complaint/User entity Includes with equivalent SQL
  projections, and full attachment retrieval with metadata-only projections.
  Batch E already projects its report list; older complaint lists still use
  Include. No production read paths are modified before we examine results.
  Both compared query forms use AsNoTracking, isolating projection differences.
- **F4:** warm-up once, then time repeated EF ToListAsync calls and report
  medians, row counts, ordinary logical reads and LOB logical reads. SQL CPU
  and elapsed time are available in raw STATISTICS TIME text. No global SQL
  Server cache is cleared. Missing IO statistics remain blank, not zero.
- **F5:** compare offset vs keyset on deep matching administrator and customer
  pages, at the same depth and with the same fields. Use CreatedAt and
  ComplaintId as the unique order/cursor, checking both sort directions and
  a tie boundary. Keyset assumes the preceding cursor is already known.
  Current page-number UI remains unchanged.

Run correctness checks on the actual LocalDB query results, including
matching row content, duplicate-date boundaries and role scope, before/after
index creation. Index storage pages and creation time are recorded; the
experiments do not benchmark insert/update overhead.

## Deliverables produced by a successful run

- measurements.csv: one row per measured scenario/phase
- comparisons.csv: index, projection and pagination comparisons; positive
  percentages mean fewer milliseconds or logical reads; negative means worse
- environment.txt: SQL Server / EF / runtime info, row counts and pagination offsets
- verification.txt: real database correctness checks
- indexes-before.tsv and indexes-after.tsv: one row per index column (UsedPages
  repeats for each column of an index; do not sum those duplicate values)
- before/after-*.sql, *.statistics.txt and *.sqlplan: generated queries, SQL
  diagnostics, actual plan files, if available
- candidate-indexes.sql: lab-only DDL for study; do not run it in RepairLifecycleDb
- plan-warnings.txt and interpretation.txt

Send measurements.csv, comparisons.csv, verification.txt, indexes-before.tsv,
and indexes-after.tsv to review. Send any failure.txt if the program stops.
Do not claim a speedup until the measurements are available. Synthetic
results are evidence for this workload, not a production performance guarantee.
The candidate indexes must be reviewed before creating an EF migration for
the actual application. A leading-wildcard substring search is not guaranteed
to benefit from a conventional B-tree index. A sequential cursor can improve
deep-page navigation, but does not replace arbitrary page-number navigation.

## Documentation

- EF Core efficient querying: https://learn.microsoft.com/ef/core/performance/efficient-querying
- EF Core pagination: https://learn.microsoft.com/ef/core/querying/pagination
- Actual plans: https://learn.microsoft.com/sql/t-sql/statements/set-statistics-xml-transact-sql
