# Batch F — Database performance laboratory

The initial F1–F5 lab is committed at 21b9033. The F7–F10 follow-up
adds cursor and page-key queries, dashboard projections, two candidate
application model indexes, and additional diagnostics and verification.
The lab continues to use an isolated synthetic LocalDB database.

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
  The follow-up changes older complaint lists and status history to return read DTOs;
  mutation queries still load tracked entities. The lab checks the technician projection.
  Both compared query forms use AsNoTracking, isolating projection differences.
- **F4:** warm-up once, then time repeated EF ToListAsync calls and report
  medians, row counts, ordinary logical reads and LOB logical reads. SQL CPU
  and elapsed time are available in raw STATISTICS TIME text. No global SQL
  Server cache is cleared. Missing IO statistics remain blank, not zero.
- **F5:** compare offset vs keyset on deep matching administrator and customer
  pages, at the same depth and with the same fields. Use CreatedAt and
  ComplaintId as the unique order/cursor, checking both sort directions and
  a tie boundary. Keyset assumes the preceding cursor is already known.
  The browse UI uses the last entry of each page as the next cursor and remembers prior
  boundaries for Previous. The existing offset API remains available. Cursor pagination
  retains the matching count query; the benchmark timings exclude that query.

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
- plan-reads.csv: per-scenario sum of reported operator logical-read counters
  from the separate actual plan. These are not statistics from timed repetitions.
- indexes-selected.tsv: inventory after removing the experimental technician index
- plan-warnings.txt and interpretation.txt

## Follow-up experiments

The model now defines the two chronological indexes that improved first-page
and customer keyset reads in the first run. The lab drops these two indexes
only in its newly created synthetic database to reproduce the original baseline.
It then tests three phases: before (original indexes), after (three candidates),
and selected (the two application model indexes). The technician index is still
experimental. The follow-up also benchmarks the production PageRows helper,
which selects page keys before joining to the details, and a technician keyset
query. Page-key offset returns 20 rows; cursor queries request 21 to detect a
next page. The actual API tests remove the extra entry.

Actual SQL Server checks exercise the production ReportingRepository for
admin/customer/technician, oldest/newest order, counts, consecutive pages and
end-of-results. The old dashboard method still returns all assigned complaints
but projects the required columns instead of loading complete entities.
No arbitrary page-jump cursor conversion or application data migration is
performed by this lab. Validate the migration generated against the index model
and review the new lab results before applying it to your development database.

Send measurements.csv, comparisons.csv, verification.txt, indexes-before.tsv,
and indexes-after.tsv to review. Send any failure.txt if the program stops.
Do not claim a speedup until the measurements are available. Synthetic
results are evidence for this workload, not a production performance guarantee.
The candidate indexes must be reviewed before applying the generated EF migration to
the actual application. The lab does not benchmark write overhead. A leading-wildcard substring search is not guaranteed
to benefit from a conventional B-tree index. A sequential cursor can improve
deep-page navigation, but does not replace arbitrary page-number navigation.

## Documentation

- EF Core efficient querying: https://learn.microsoft.com/ef/core/performance/efficient-querying
- EF Core pagination: https://learn.microsoft.com/ef/core/querying/pagination
- Actual plans: https://learn.microsoft.com/sql/t-sql/statements/set-statistics-xml-transact-sql
