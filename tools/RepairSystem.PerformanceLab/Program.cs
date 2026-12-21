using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using RepairSystem.Infrastructure.Repositories.Complaints;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using RepairSystem.Application.Contracts.Reporting;
using RepairSystem.Domain.Entities;
using RepairSystem.Domain.Enums;
using RepairSystem.Infrastructure.Data;
using RepairSystem.Infrastructure.Repositories.Reporting;

// Deliberately a separate console tool, not part of the application or its DI container.
return await PerformanceLab.RunAsync(args);

internal static class PerformanceLab
{
    private const int PageSize = 20;
    private const int AttachmentBytes = 256 * 1024;
    private const int AttachmentCount = 32;
    private static readonly Regex Reads = new(@"(?<!lob )\blogical reads\s+(\d+)", RegexOptions.IgnoreCase);
    private static readonly Regex LobReads = new(@"\blob logical reads\s+(\d+)", RegexOptions.IgnoreCase);

    public static async Task<int> RunAsync(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        var rows = 60_000;
        var iterations = 5;
        var output = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "RepairPerformanceLab-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        try
        {
            for (int i = 0; i < args.Length; i += 2)
            {
                if (i + 1 >= args.Length) throw new ArgumentException("Missing argument value.");
                switch (args[i])
                {
                    case "--rows": rows = int.Parse(args[i + 1], CultureInfo.InvariantCulture); break;
                    case "--iterations": iterations = int.Parse(args[i + 1], CultureInfo.InvariantCulture); break;
                    case "--output": output = Path.GetFullPath(args[i + 1]); break;
                    default: throw new ArgumentException($"Unknown argument: {args[i]}");
                }
            }
            if (rows is < 5000 or > 100_000 || iterations is < 3 or > 15)
                throw new ArgumentException("Rows: 5,000–100,000; iterations: 3–15.");
            if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
                throw new ArgumentException("Output directory must be empty.");
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }

        Directory.CreateDirectory(output);
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        var ct = cancellation.Token;
        var database = "RepairPerformanceLab_" + Guid.NewGuid().ToString("N");
        // Hard-coded local development instance and random database name.
        // Never read appsettings, environment connection strings, or production credentials.
        var connectionString = new SqlConnectionStringBuilder
        {
            DataSource = @"(localdb)\MSSQLLocalDB",
            InitialCatalog = database,
            IntegratedSecurity = true,
            TrustServerCertificate = true,
            ConnectTimeout = 30,
            MultipleActiveResultSets = false
        }.ConnectionString;
        var capture = new QueryCapture();
        var options = new DbContextOptionsBuilder<RepairDbContext>()
            .UseSqlServer(connectionString, o => o.CommandTimeout(120))
            .AddInterceptors(capture).Options;

        var created = false;
        var successful = false;
        var results = new List<Measurement>();
        var checks = new List<string>();
        await using var db = new RepairDbContext(options);
        try
        {
            Console.WriteLine($"Creating isolated LocalDB database: {database}");
            if (!await db.Database.EnsureCreatedAsync(ct))
                throw new InvalidOperationException("Lab database unexpectedly exists; refusing to use or delete it.");
            created = true;
            await db.Database.OpenConnectionAsync(ct);
            var connection = (SqlConnection)db.Database.GetDbConnection();
            var messages = new List<string>();
            connection.InfoMessage += (_, e) =>
            {
                foreach (SqlError error in e.Errors) messages.Add(error.Message);
            };
            await ExecuteAsync(connection, "SET LANGUAGE us_english;", ct);
            await File.WriteAllTextAsync(Path.Combine(output, "environment.txt"),
                $"Synthetic database: {database}\nSQL Server version: {connection.ServerVersion}\n" +
                $"EF Core: {typeof(DbContext).Assembly.GetName().Version}\n" +
                $"Runtime: {Environment.Version}\nRows requested: {rows}\nTimed repetitions: {iterations}\n", ct);

            Console.WriteLine($"Seeding {rows:N0} synthetic complaints and {AttachmentCount} binary attachments...");
            var customers = Enumerable.Range(1, 20).Select(i => NewUser($"Customer {i}", $"c{i}", UserRole.Customer)).ToArray();
            var technicians = Enumerable.Range(1, 5).Select(i => NewUser($"Technician {i}", $"t{i}", UserRole.Technician)).ToArray();
            db.Users.AddRange(customers);
            db.Users.AddRange(technicians);
            await db.SaveChangesAsync(ct);
            var customerId = customers[0].UserId;
            var technicianId = technicians[0].UserId;
            db.ChangeTracker.Clear();
            await SeedComplaintsAsync(connection, rows, ct);
            var complaintId = await db.Complaints.MinAsync(x => x.ComplaintId, ct);
            await SeedAttachmentsAsync(connection, complaintId, customerId, ct);
            var actualCount = await db.Complaints.CountAsync(ct);
            Require(actualCount == rows, $"Seed count: {actualCount:N0} complaints.", checks);
            // EnsureCreated now includes the two application candidate indexes. Remove them
            // only from this unique lab DB so the baseline remains comparable to Batch F.
            await ExecuteAsync(connection, """
                DROP INDEX IF EXISTS IX_Complaints_CreatedAt_ComplaintId ON dbo.Complaints;
                DROP INDEX IF EXISTS IX_Complaints_CustomerId_CreatedAt_ComplaintId ON dbo.Complaints;
                """, ct);
            await WriteIndexesAsync(connection, Path.Combine(output, "indexes-before.tsv"), ct);

            // Reuse the actual Batch E scoping, filtering and deterministic ordering helpers.
            var all = db.Complaints.AsNoTracking();
            var admin = new ReportAccount(0, UserRole.Admin, true);
            var customer = new ReportAccount(customerId, UserRole.Customer, true);
            var technician = new ReportAccount(technicianId, UserRole.Technician, true);
            var noFilters = new ComplaintSearch(null, null, null, false, null, null, true, 1, PageSize);
            IQueryable<Complaint> Scoped(ReportAccount actor) =>
                ReportingRepository.Filter(ReportingRepository.Scope(all, actor), noFilters);

            // Page offsets are aligned with actual row counts. Keyset starts after the exact
            // preceding row; obtaining that cursor is excluded from both timed page queries.
            var adminOffset = Math.Max(PageSize, (int)(actualCount * .8) / PageSize * PageSize);
            var customerCount = await Scoped(customer).CountAsync(ct);
            var technicianCount = await Scoped(technician).CountAsync(ct);
            var customerOffset = Math.Max(PageSize, (int)(customerCount * .8) / PageSize * PageSize);
            var technicianOffset = Math.Max(PageSize, (int)(technicianCount * .8) / PageSize * PageSize);
            var adminCursor = await SeekCursorAsync(Scoped(admin), adminOffset, true, ct);
            var customerCursor = await SeekCursorAsync(Scoped(customer), customerOffset, true, ct);
            var oldCursor = await SeekCursorAsync(Scoped(admin), adminOffset, false, ct);
            var technicianCursor = await SeekCursorAsync(Scoped(technician), technicianOffset, true, ct);

            var adminPage = Projection(ReportingRepository.Order(Scoped(admin), true).Skip(adminOffset).Take(PageSize));
            var adminSeek = Projection(ReportingRepository.Order(After(Scoped(admin), adminCursor, true), true).Take(PageSize));
            var customerPage = Projection(ReportingRepository.Order(Scoped(customer), true).Skip(customerOffset).Take(PageSize));
            var customerSeek = Projection(ReportingRepository.Order(After(Scoped(customer), customerCursor, true), true).Take(PageSize));
            var technicianPage = Projection(ReportingRepository.Order(Scoped(technician), true).Skip(technicianOffset).Take(PageSize));
            var technicianSeek = Projection(ReportingRepository.Order(After(Scoped(technician), technicianCursor, true), true).Take(PageSize));
            var actualAdminOffset = Projection(ReportingRepository.PageRows(all, Scoped(admin),
                noFilters with { Page = adminOffset / PageSize + 1 }));
            var actualAdminCursor = Projection(ReportingRepository.PageRows(all, Scoped(admin),
                noFilters with { Page = adminOffset / PageSize + 1, UseCursor = true,
                    Cursor = new ComplaintCursor(adminCursor.CreatedAt, adminCursor.ComplaintId) }));
            var actualTechnicianCursor = Projection(ReportingRepository.PageRows(all, Scoped(technician),
                noFilters with { Page = technicianOffset / PageSize + 1, UseCursor = true,
                    Cursor = new ComplaintCursor(technicianCursor.CreatedAt, technicianCursor.ComplaintId) }));
            var assignedProjection = ComplaintRepository.AssignedProjection(all, technicianId);
            var oldestOffset = Projection(ReportingRepository.Order(Scoped(admin), false).Skip(adminOffset).Take(PageSize));
            var oldestSeek = Projection(ReportingRepository.Order(After(Scoped(admin), oldCursor, false), false).Take(PageSize));
            var firstPage = Projection(ReportingRepository.Order(Scoped(admin), true).Take(PageSize));
            var searchTerm = "Dell";
            var textSearch = Projection(ReportingRepository.Order(ReportingRepository.Filter(
                Scoped(admin), noFilters with { Search = searchTerm }), true).Take(PageSize));
            var fullPage = ReportingRepository.Order(Scoped(admin), true).Skip(adminOffset).Take(PageSize)
                .Include(c => c.Customer).Include(c => c.AssignedTechnician);
            var attachments = db.Attachments.AsNoTracking().Where(x => x.ComplaintId == complaintId);
            var attachmentFull = attachments.OrderBy(x => x.AttachmentId);
            var attachmentMetadata = attachmentFull.Select(x => new AttachmentRow(x.AttachmentId,
                x.ComplaintId, x.Purpose, x.FileSizeBytes, x.ContentType, x.UploadedAt));

            // Real SQL Server correctness checks. Duplicate timestamps are intentionally seeded.
            var expected = await adminPage.ToListAsync(ct);
            Require(expected.Count == PageSize && expected.SequenceEqual(await adminSeek.ToListAsync(ct)),
                "Newest-first keyset matches offset, including timestamp ties.", checks);
            var expectedOld = await oldestOffset.ToListAsync(ct);
            Require(expectedOld.Count == PageSize && expectedOld.SequenceEqual(await oldestSeek.ToListAsync(ct)),
                "Oldest-first keyset matches offset.", checks);
            var expectedCustomer = await customerPage.ToListAsync(ct);
            var expectedTechnician = await technicianPage.ToListAsync(ct);
            Require(expectedCustomer.Count == PageSize && expectedCustomer.SequenceEqual(await customerSeek.ToListAsync(ct)),
                "Customer-scoped keyset matches offset.", checks);
            Require(expectedTechnician.SequenceEqual(await technicianSeek.ToListAsync(ct)),
                "Technician keyset matches offset.", checks);
            Require(expected.SequenceEqual(await actualAdminOffset.ToListAsync(ct)) &&
                expected.SequenceEqual((await actualAdminCursor.ToListAsync(ct)).Take(PageSize)) &&
                expectedTechnician.SequenceEqual((await actualTechnicianCursor.ToListAsync(ct)).Take(PageSize)),
                "Application page-key join and cursor return the expected entries.", checks);
            var actualAssigned = await assignedProjection.ToListAsync(ct);
            Require(actualAssigned.Count == technicianCount &&
                actualAssigned.Select(x => x.ComplaintId).SequenceEqual(await ReportingRepository.Order(Scoped(technician), true)
                    .Select(x => x.ComplaintId).ToListAsync(ct)) &&
                actualAssigned.All(x => x.CustomerName.StartsWith("Synthetic Customer ", StringComparison.Ordinal)),
                "Projected technician dashboard preserves ID, ordering and customer name.", checks);
            Require(await Scoped(customer).AllAsync(x => x.CustomerId == customerId, ct) &&
                await Scoped(technician).AllAsync(x => x.AssignedTechnicianId == technicianId, ct) &&
                expectedTechnician.Count == PageSize && expectedTechnician.All(x => x.TechnicianId == technicianId),
                "Customer and technician filters remain within their own scope.", checks);
            // Explicitly put the cursor inside a timestamp tie. A two-column comparison
            // must retrieve exactly the next page even when the date is unchanged.
            var boundary = await ReportingRepository.Order(Scoped(admin), true).Take(40)
                .Select(x => new Cursor(x.CreatedAt, x.ComplaintId)).ToListAsync(ct);
            var tieIndex = Enumerable.Range(0, boundary.Count - 1)
                .First(i => boundary[i].CreatedAt == boundary[i + 1].CreatedAt);
            var tieExpected = await Projection(ReportingRepository.Order(Scoped(admin), true)
                .Skip(tieIndex + 1).Take(PageSize)).ToListAsync(ct);
            var tieActual = await Projection(ReportingRepository.Order(After(Scoped(admin),
                boundary[tieIndex], true), true).Take(PageSize)).ToListAsync(ct);
            Require(tieExpected.SequenceEqual(tieActual) && tieExpected[0].CreatedAt == boundary[tieIndex].CreatedAt,
                "Keyset returns the correct next page when the cursor splits identical timestamps.", checks);
            Require(expected.SequenceEqual((await fullPage.ToListAsync(ct)).Select(Map)),
                "Full entities with Include and SQL projection return identical report rows.", checks);
            var fullEvidence = await attachmentFull.ToListAsync(ct);
            var metadata = await attachmentMetadata.ToListAsync(ct);
            Require(fullEvidence.Count == AttachmentCount &&
                metadata.SequenceEqual(fullEvidence.Select(x => new AttachmentRow(x.AttachmentId,
                    x.ComplaintId, x.Purpose, x.FileSizeBytes, x.ContentType, x.UploadedAt))),
                "Attachment metadata projection returns the same requested fields.", checks);
            Require(fullEvidence.Sum(x => (long)(x.ImageData?.Length ?? 0)) == (long)AttachmentCount * AttachmentBytes,
                $"Full attachment entities materialize {AttachmentCount * AttachmentBytes:N0} binary bytes; metadata projection excludes them.", checks);

            async Task VerifyApplicationPagesAsync(string phase)
            {
                var repository = new ReportingRepository(db);
                foreach (var actor in new[] { admin, customer, technician })
                foreach (var newest in new[] { true, false })
                {
                    var firstRequest = noFilters with { NewestFirst = newest, UseCursor = true };
                    var first = await repository.SearchAsync(actor, firstRequest, ct);
                    Require(first.Items.Count == PageSize && first.HasMore &&
                        first.TotalCount == await Scoped(actor).CountAsync(ct),
                        $"{phase}/{actor.Role}/{newest}: first cursor page and matching count.", checks);
                    var last = first.Items[^1];
                    var second = await repository.SearchAsync(actor, firstRequest with
                    {
                        Page = 2, Cursor = new ComplaintCursor(last.CreatedAt, last.ComplaintId)
                    }, ct);
                    var offset = await repository.SearchAsync(actor, firstRequest with
                    {
                        Page = 2, UseCursor = false
                    }, ct);
                    Require(second.Items.SequenceEqual(offset.Items) &&
                        second.TotalCount == offset.TotalCount && second.HasMore == offset.HasMore &&
                        !second.Items.Select(x => x.ComplaintId).Intersect(first.Items.Select(x => x.ComplaintId)).Any(),
                        $"{phase}/{actor.Role}/{newest}: application cursor matches offset; no duplicates.", checks);
                    var tail = await ReportingRepository.Order(Scoped(actor), !newest)
                        .Select(x => new ComplaintCursor(x.CreatedAt, x.ComplaintId)).FirstAsync(ct);
                    var empty = await repository.SearchAsync(actor, firstRequest with { Page = 2, Cursor = tail }, ct);
                    Require(empty.Items.Count == 0 && !empty.HasMore,
                        $"{phase}/{actor.Role}/{newest}: end of traversal reports no next page.", checks);
                }
            }
            await VerifyApplicationPagesAsync("before");

            // Report exact offsets/cursor exclusion to make the comparison reproducible.
            File.AppendAllText(Path.Combine(output, "environment.txt"),
                $"Administrator offset: {adminOffset}\nCustomer ID/offset: {customerId}/{customerOffset}\n" +
                $"Technician ID/offset: {technicianId}/{technicianOffset}\nPage size: {PageSize}\n");
            await ExecuteAsync(connection, "SET STATISTICS IO ON; SET STATISTICS TIME ON;", ct);
            var planWarnings = new List<string>();
            var planReads = new List<string>
            {
                "Phase,Scenario,PlanActualLogicalReads,PlanActualLobLogicalReads,PlanCounterNodes"
            };
            async Task MeasurePhaseAsync(string phase)
            {
                Console.WriteLine($"\n--- {phase} ---");
                await MeasureAsync(phase, "admin-first-offset", firstPage);
                await MeasureAsync(phase, "admin-deep-offset", adminPage);
                await MeasureAsync(phase, "admin-deep-keyset", adminSeek);
                await MeasureAsync(phase, "customer-deep-offset", customerPage);
                await MeasureAsync(phase, "customer-deep-keyset", customerSeek);
                await MeasureAsync(phase, "technician-deep-offset", technicianPage);
                await MeasureAsync(phase, "technician-deep-keyset", technicianSeek);
                await MeasureAsync(phase, "admin-offset-page-keys", actualAdminOffset);
                await MeasureAsync(phase, "admin-cursor-page-keys", actualAdminCursor);
                await MeasureAsync(phase, "technician-cursor-page-keys", actualTechnicianCursor);
                await MeasureAsync(phase, "admin-text-contains", textSearch);
                await MeasureAsync(phase, "full-entities-include", fullPage);
                await MeasureAsync(phase, "attachment-full-binary", attachmentFull);
                await MeasureAsync(phase, "attachment-metadata-only", attachmentMetadata);
            }
            async Task MeasureAsync<T>(string phase, string scenario, IQueryable<T> query)
            {
                ct.ThrowIfCancellationRequested();
                var path = Path.Combine(output, phase + "-" + scenario);
                await File.WriteAllTextAsync(path + ".sql", query.ToQueryString(), ct);
                await query.ToListAsync(ct); // Warm-up: no global cache clearing.
                var samples = new List<Sample>();
                for (int i = 0; i < iterations; i++)
                {
                    messages.Clear();
                    capture.Last = null;
                    var sw = Stopwatch.StartNew();
                    var result = await query.ToListAsync(ct);
                    sw.Stop();
                    var raw = string.Join(Environment.NewLine, messages);
                    // STATISTICS IO can report separate ordinary and LOB logical reads.
                    // Missing messages must stay unknown, not be misrepresented as zero reads.
                    var matches = Reads.Matches(raw);
                    var lobMatches = LobReads.Matches(raw);
                    samples.Add(new Sample(result.Count, sw.Elapsed.TotalMilliseconds,
                        matches.Count > 0 ? Sum(matches) : null,
                        matches.Count > 0 ? Sum(lobMatches) : null));
                    await File.AppendAllTextAsync(path + ".statistics.txt",
                        $"--- Run {i + 1} ({sw.Elapsed.TotalMilliseconds:F3} ms, {result.Count} rows) ---\n{raw}\n\n", ct);
                }
                Require(samples.Select(s => s.Rows).Distinct().Count() == 1,
                    $"{phase}/{scenario}: stable row count across repetitions.", checks);
                var measurement = new Measurement(phase, scenario, samples[0].Rows,
                    Median(samples.Select(s => s.Milliseconds)), MedianNullable(samples.Select(s => s.LogicalReads)),
                    MedianNullable(samples.Select(s => s.LobReads)));
                results.Add(measurement);
                Console.WriteLine($"{scenario,-26} {measurement.Milliseconds,10:F2} ms; reads {measurement.Reads?.ToString() ?? "n/a"}; LOB {measurement.LobReads?.ToString() ?? "n/a"}");
                // Use the exact intercepted parameterized command, not ToQueryString's debug text.
                var command = capture.Last ?? throw new InvalidOperationException("EF command was not captured.");
                try
                {
                    var stats = await SaveActualPlanAsync(connection, command, path + ".sqlplan", ct);
                    planReads.Add(string.Join(",", phase, scenario, stats.Reads?.ToString() ?? "",
                        stats.LobReads?.ToString() ?? "", stats.CounterNodes));
                    Console.WriteLine($"  Separate actual plan: reads {stats.Reads?.ToString() ?? "n/a"}; LOB {stats.LobReads?.ToString() ?? "n/a"}");
                    await File.WriteAllLinesAsync(Path.Combine(output, "plan-reads.csv"), planReads, ct);
                }
                catch (Exception e) when (e is SqlException or InvalidOperationException or System.Xml.XmlException)
                {
                    var warning = $"{phase}/{scenario}: actual plan unavailable ({e.Message})";
                    Console.WriteLine(warning);
                    planWarnings.Add(warning);
                }
                await WriteResultsAsync(Path.Combine(output, "measurements.csv"), results, ct);
            }

            await MeasurePhaseAsync("before");
            await ExecuteAsync(connection, "SET STATISTICS IO OFF; SET STATISTICS TIME OFF;", ct);

            // F1: only candidate indexes on the synthetic database. A narrow key avoids
            // adding large strings/blobs to indexes. Existing PK/FK indexes remain intact.
            const string ddl = """
                CREATE INDEX IX_Complaints_CreatedAt_ComplaintId
                  ON dbo.Complaints (CreatedAt DESC, ComplaintId DESC);
                CREATE INDEX IX_Complaints_CustomerId_CreatedAt_ComplaintId
                  ON dbo.Complaints (CustomerId, CreatedAt DESC, ComplaintId DESC);
                CREATE INDEX IX_Lab_Complaints_Technician_CreatedAt_Id
                  ON dbo.Complaints (AssignedTechnicianId, CreatedAt DESC, ComplaintId DESC);
                """;
            await File.WriteAllTextAsync(Path.Combine(output, "candidate-indexes.sql"), ddl, ct);
            Console.WriteLine("\nCreating three candidate indexes on the lab database only...");
            var indexWatch = Stopwatch.StartNew();
            await ExecuteAsync(connection, ddl, ct);
            indexWatch.Stop();
            File.AppendAllText(Path.Combine(output, "environment.txt"), $"Index-build time: {indexWatch.Elapsed.TotalMilliseconds:F2} ms\n");
            await WriteIndexesAsync(connection, Path.Combine(output, "indexes-after.tsv"), ct);

            Require(expected.SequenceEqual(await adminPage.ToListAsync(ct)) &&
                expected.SequenceEqual(await adminSeek.ToListAsync(ct)) &&
                expectedCustomer.SequenceEqual(await customerPage.ToListAsync(ct)) &&
                expectedCustomer.SequenceEqual(await customerSeek.ToListAsync(ct)) &&
                expectedTechnician.SequenceEqual(await technicianPage.ToListAsync(ct)) &&
                expectedTechnician.SequenceEqual(await technicianSeek.ToListAsync(ct)) &&
                expected.SequenceEqual(await actualAdminOffset.ToListAsync(ct)) &&
                expected.SequenceEqual((await actualAdminCursor.ToListAsync(ct)).Take(PageSize)) &&
                expectedTechnician.SequenceEqual((await actualTechnicianCursor.ToListAsync(ct)).Take(PageSize)),
                "Candidate indexes preserve the query results and role scope.", checks);
            await ExecuteAsync(connection, "SET STATISTICS IO ON; SET STATISTICS TIME ON;", ct);
            await MeasurePhaseAsync("after");
            await ExecuteAsync(connection, "SET STATISTICS IO OFF; SET STATISTICS TIME OFF;", ct);

            // Third phase isolates the effect of the technician-specific candidate.
            // Only the other two indexes are configured in the application model.
            await ExecuteAsync(connection, "DROP INDEX IX_Lab_Complaints_Technician_CreatedAt_Id ON dbo.Complaints;", ct);
            await WriteIndexesAsync(connection, Path.Combine(output, "indexes-selected.tsv"), ct);
            await VerifyApplicationPagesAsync("selected");
            await ExecuteAsync(connection, "SET STATISTICS IO ON; SET STATISTICS TIME ON;", ct);
            await MeasurePhaseAsync("selected");
            await ExecuteAsync(connection, "SET STATISTICS IO OFF; SET STATISTICS TIME OFF;", ct);

            await WriteComparisonsAsync(Path.Combine(output, "comparisons.csv"), results, ct);
            await File.WriteAllLinesAsync(Path.Combine(output, "verification.txt"), checks, ct);
            await File.WriteAllLinesAsync(Path.Combine(output, "plan-warnings.txt"), planWarnings, ct);
            await File.WriteAllTextAsync(Path.Combine(output, "interpretation.txt"), """
                Compare before and after rows for the SAME scenario in measurements.csv.
                Compare offset and keyset at SAME depth and phase. Keyset assumes a known preceding cursor.
                Compare admin-deep-offset with full-entities-include for SQL projection vs Include.
                The full-entity measurement excludes subsequent C# mapping (favors the baseline).
                Compare attachment-full-binary and attachment-metadata-only for binary overfetching.
                Medians are warm query end-to-end timings on ONE synthetic LocalDB workload.
                STATISTICS IO counts logical page reads, not network bytes or physical disk IO.
                The plan files represent a separate actual execution, not a timed repetition.
                plan-reads.csv sums reported operator counters from those actual plans.
                It is not a replacement median; blanks mean no reported counter.
                A zero LOB plan counter does not establish that no binary bytes were materialized.
                Cursor page-key queries deliberately return up to 21 rows to detect a next page.
                The timed page queries exclude the separate count in the current API.
                Before = original index inventory; after = all three candidates;
                selected = two indexes configured in the application model (technician candidate removed).
                Indexes may add storage and write overhead; see indexes-after.tsv and index-build time.
                Contains is substring search: a conventional chronological B-tree may not optimize it.
                Do not conclude an improvement if measured evidence does not support it.
                The lab itself never accesses application data or changes the application database.
                """, ct);
            successful = true;
            Console.WriteLine($"\nAll correctness checks passed. Results: {output}");
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Lab stopped: {e.Message}\nSynthetic database name: {database}");
            await File.WriteAllTextAsync(Path.Combine(output, "failure.txt"), e.ToString());
        }
        finally
        {
            try
            {
                await db.Database.CloseConnectionAsync();
                if (created)
                {
                    // Only delete the unique database that EnsureCreated confirmed it created.
                    if (await db.Database.EnsureDeletedAsync(CancellationToken.None))
                        Console.WriteLine($"Removed isolated lab database {database}.");
                    else
                    {
                        Console.Error.WriteLine($"Lab database deletion was not confirmed: {database}");
                        successful = false;
                    }
                }
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"Lab database cleanup could not be confirmed: {database}. {e.Message}");
                successful = false;
            }
        }
        return successful ? 0 : 1;
    }

    private static User NewUser(string name, string id, UserRole role) => new()
    {
        FullName = "Synthetic " + name,
        Email = id + "@performance-lab.invalid",
        PasswordHash = "NOT-A-REAL-ACCOUNT",
        Role = role, IsActive = true, CreatedAt = new DateTime(2025, 1, 1)
    };

    private static async Task SeedComplaintsAsync(SqlConnection connection, int rows, CancellationToken ct)
    {
        const string sql = """
            ;WITH E1(n) AS (SELECT n FROM (VALUES(0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) AS x(n)),
            E2(n) AS (SELECT 0 FROM E1 a CROSS JOIN E1 b),
            E4(n) AS (SELECT 0 FROM E2 a CROSS JOIN E2 b),
            Numbers(n) AS (SELECT TOP (@rows) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM E4 a CROSS JOIN E2 b),
            Customers AS (SELECT UserId, ROW_NUMBER() OVER (ORDER BY UserId) AS rn FROM dbo.Users WHERE Role = @customerRole),
            Technicians AS (SELECT UserId, ROW_NUMBER() OVER (ORDER BY UserId) AS rn FROM dbo.Users WHERE Role = @technicianRole)
            INSERT dbo.Complaints
            (TicketNumber, CustomerId, AssignedTechnicianId, DeviceType, DeviceBrand, DeviceModel, SerialNumber,
             IssueDescription, ClaimedWarranty, Status, CreatedAt, UpdatedAt)
            SELECT CONCAT(N'LAB-', n.n), c.UserId,
                   CASE WHEN n.n % 8 = 0 THEN NULL ELSE t.UserId END,
                   CASE WHEN n.n % 2 = 0 THEN N'Laptop' ELSE N'Phone' END,
                   CASE WHEN n.n % 3 = 0 THEN N'Dell' WHEN n.n % 3 = 1 THEN N'HP' ELSE N'Samsung' END,
                   CONCAT(N'Model-', n.n % 40), NULL, REPLICATE(N'Synthetic repair description. ', 20),
                   CAST(n.n % 2 AS bit), CAST(n.n % 8 AS int),
                   DATEADD(second, CONVERT(int, (n.n-1)/3), CONVERT(datetime2, '2025-01-01T00:00:00')),
                   DATEADD(second, CONVERT(int, (n.n-1)/3), CONVERT(datetime2, '2025-01-01T00:00:00'))
            FROM Numbers n
            JOIN Customers c ON c.rn = 1 + ((n.n-1) % 20)
            JOIN Technicians t ON t.rn = 1 + (((n.n-1)/20) % 5);
            """;
        using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        command.Parameters.Add("@rows", SqlDbType.Int).Value = rows;
        command.Parameters.Add("@customerRole", SqlDbType.Int).Value = (int)UserRole.Customer;
        command.Parameters.Add("@technicianRole", SqlDbType.Int).Value = (int)UserRole.Technician;
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task SeedAttachmentsAsync(SqlConnection connection, int complaintId, int userId, CancellationToken ct)
    {
        // Deliberately synthetic binary data (not a decodable photo). Never passed to the application.
        const string sql = """
            DECLARE @i int=0;
            WHILE @i < @count
            BEGIN
              INSERT dbo.Attachments (ComplaintId, UploadedByUserId, Purpose, FilePath, FileSizeBytes, ContentType, UploadedAt, ImageData)
              VALUES (@complaint, @user, 0, N'lab-only', @bytes, N'application/octet-stream',
                      DATEADD(second,@i,CONVERT(datetime2,'2025-01-01T00:00:00')),
                      CONVERT(varbinary(max), REPLICATE(CONVERT(varchar(max),'x'),@bytes)));
              SET @i=@i+1;
            END
            """;
        using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        command.Parameters.Add("@count", SqlDbType.Int).Value = AttachmentCount;
        command.Parameters.Add("@complaint", SqlDbType.Int).Value = complaintId;
        command.Parameters.Add("@user", SqlDbType.Int).Value = userId;
        command.Parameters.Add("@bytes", SqlDbType.Int).Value = AttachmentBytes;
        await command.ExecuteNonQueryAsync(ct);
    }

    private static IQueryable<ReportRow> Projection(IQueryable<Complaint> q) => q.Select(x =>
        new ReportRow(x.ComplaintId, x.TicketNumber, x.Customer.FullName, x.AssignedTechnicianId,
            x.AssignedTechnician == null ? null : x.AssignedTechnician.FullName,
            x.DeviceType, x.DeviceBrand, x.DeviceModel, x.Status, x.CreatedAt));

    private static ReportRow Map(Complaint x) => new(x.ComplaintId, x.TicketNumber,
        x.Customer.FullName, x.AssignedTechnicianId, x.AssignedTechnician?.FullName,
        x.DeviceType, x.DeviceBrand, x.DeviceModel, x.Status, x.CreatedAt);

    private static Task<Cursor> SeekCursorAsync(IQueryable<Complaint> q, int offset, bool newest, CancellationToken ct) =>
        ReportingRepository.Order(q, newest).Skip(offset - 1).Select(x => new Cursor(x.CreatedAt, x.ComplaintId)).FirstAsync(ct);

    private static IQueryable<Complaint> After(IQueryable<Complaint> scoped, Cursor cursor, bool newest) =>
        ReportingRepository.After(scoped, new ComplaintCursor(cursor.CreatedAt, cursor.ComplaintId), newest);

    private static async Task ExecuteAsync(SqlConnection connection, string sql, CancellationToken ct)
    {
        using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task WriteIndexesAsync(SqlConnection connection, string path, CancellationToken ct)
    {
        const string sql = """
            SELECT t.name AS TableName, i.name AS IndexName, i.type_desc, i.is_unique,
                   ic.key_ordinal, ic.is_included_column, ic.is_descending_key, c.name AS ColumnName,
                   i.has_filter, COALESCE(i.filter_definition,N'') AS FilterDefinition,
                   COALESCE(p.used_pages,0) AS UsedPages
            FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id=t.schema_id
            JOIN sys.indexes i ON i.object_id=t.object_id AND i.index_id>0 AND i.is_hypothetical=0
            JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
            JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
            LEFT JOIN (SELECT object_id,index_id,SUM(used_page_count) AS used_pages
                       FROM sys.dm_db_partition_stats GROUP BY object_id,index_id) p
              ON p.object_id=i.object_id AND p.index_id=i.index_id
            WHERE s.name=N'dbo' AND t.name IN (N'Complaints',N'Users',N'Attachments',N'ComplaintStatusHistories',N'Quotes')
            ORDER BY t.name,i.name,ic.key_ordinal,ic.index_column_id;
            """;
        using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        await using var reader = await command.ExecuteReaderAsync(ct);
        using var writer = new StreamWriter(path);
        await writer.WriteLineAsync(string.Join("\t", Enumerable.Range(0, reader.FieldCount).Select(reader.GetName)));
        while (await reader.ReadAsync(ct))
            await writer.WriteLineAsync(string.Join("\t", Enumerable.Range(0, reader.FieldCount)
                .Select(i => Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture))));
    }

    private static async Task<PlanStats> SaveActualPlanAsync(SqlConnection connection, CapturedCommand captured, string path, CancellationToken ct)
    {
        await ExecuteAsync(connection, "SET STATISTICS XML ON;", ct);
        var plans = new List<string>();
        try
        {
            using var command = new SqlCommand(captured.Text, connection) { CommandTimeout = 120 };
            foreach (var p in captured.Parameters)
            {
                var parameter = command.Parameters.Add(p.Name, p.Type, p.Size);
                parameter.Precision = p.Precision;
                parameter.Scale = p.Scale;
                parameter.Value = p.Value ?? DBNull.Value;
            }
            await using var reader = await command.ExecuteReaderAsync(ct);
            do
            {
                var isPlan = reader.FieldCount == 1 &&
                    (reader.GetName(0).Contains("Showplan", StringComparison.OrdinalIgnoreCase) ||
                     reader.GetDataTypeName(0).Equals("xml", StringComparison.OrdinalIgnoreCase));
                while (await reader.ReadAsync(ct))
                {
                    if (!isPlan) continue;
                    var value = reader.GetValue(0);
                    var xml = value is System.Data.SqlTypes.SqlXml sqlXml ? sqlXml.Value : value.ToString();
                    if (xml?.Contains("ShowPlanXML", StringComparison.OrdinalIgnoreCase) == true)
                        plans.Add(xml);
                }
            } while (await reader.NextResultAsync(ct));
        }
        finally
        {
            await ExecuteAsync(connection, "SET STATISTICS XML OFF;", CancellationToken.None);
        }
        if (plans.Count == 0) throw new InvalidOperationException("SQL Server returned no Showplan XML.");
        await File.WriteAllTextAsync(path, plans[0], ct);
        for (int i = 1; i < plans.Count; i++)
            await File.WriteAllTextAsync(Path.ChangeExtension(path, $".{i+1}.sqlplan"), plans[i], ct);

        // Provider InfoMessage sometimes omits STATISTICS IO. Actual plans report
        // per-operator runtime counters separately from the timed EF execution.
        var counters = plans.SelectMany(xml => XDocument.Parse(xml).Descendants()
            .Where(e => e.Name.LocalName == "RunTimeCountersPerThread")).ToArray();
        long? Total(string name)
        {
            var values = counters.Select(e => (long?)e.Attribute(name)).Where(v => v.HasValue).ToArray();
            return values.Length == 0 ? null : values.Sum(v => v!.Value);
        }
        return new PlanStats(Total("ActualLogicalReads"), Total("ActualLobLogicalReads"), counters.Length);
    }

    private static void Require(bool condition, string description, List<string> checks)
    {
        if (!condition) throw new InvalidOperationException("Correctness check failed: " + description);
        checks.Add("PASS: " + description);
    }
    private static long Sum(MatchCollection matches) =>
        matches.Cast<Match>().Sum(m => long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
    private static double Median(IEnumerable<double> samples)
    {
        var ordered = samples.Order().ToArray();
        return ordered.Length % 2 == 1 ? ordered[ordered.Length / 2] :
            (ordered[ordered.Length / 2 - 1] + ordered[ordered.Length / 2]) / 2;
    }
    private static double? MedianNullable(IEnumerable<long?> samples)
    {
        var values = samples.ToArray();
        return values.All(v => v.HasValue) ? Median(values.Select(v => (double)v!.Value)) : null;
    }
    private static Task WriteResultsAsync(string path, IEnumerable<Measurement> results, CancellationToken ct) =>
        File.WriteAllLinesAsync(path, new[] { "Phase,Scenario,Rows,MedianElapsedMs,MedianLogicalReads,MedianLobLogicalReads" }
            .Concat(results.Select(r => string.Join(",", r.Phase, r.Scenario, r.Rows.ToString(),
                r.Milliseconds.ToString("F3"), r.Reads?.ToString("F1") ?? "", r.LobReads?.ToString("F1") ?? ""))), ct);

    private static Task WriteComparisonsAsync(string path, IReadOnlyList<Measurement> results, CancellationToken ct)
    {
        var rows = new List<string>
        {
            "Comparison,BaselineMs,CandidateMs,ElapsedReductionPercent,BaselineReads,CandidateReads,LogicalReadReductionPercent,BaselineLobReads,CandidateLobReads"
        };
        string Format(double? value) => value?.ToString("F2", CultureInfo.InvariantCulture) ?? "";
        double? Reduction(double? baseline, double? candidate) =>
            baseline is > 0 && candidate.HasValue ? (baseline.Value - candidate.Value) / baseline.Value * 100 : null;
        void Compare(string label, string beforePhase, string beforeScenario, string afterPhase, string afterScenario)
        {
            var a = results.Single(r => r.Phase == beforePhase && r.Scenario == beforeScenario);
            var b = results.Single(r => r.Phase == afterPhase && r.Scenario == afterScenario);
            rows.Add(string.Join(",", label, Format(a.Milliseconds), Format(b.Milliseconds),
                Format(Reduction(a.Milliseconds, b.Milliseconds)), Format(a.Reads), Format(b.Reads),
                Format(Reduction(a.Reads, b.Reads)), Format(a.LobReads), Format(b.LobReads)));
        }
        foreach (var scenario in results.Where(x => x.Phase == "before").Select(x => x.Scenario))
            Compare("indexes/" + scenario, "before", scenario, "after", scenario);
        foreach (var scenario in results.Where(x => x.Phase == "before").Select(x => x.Scenario))
            Compare("selected-indexes/" + scenario, "before", scenario, "selected", scenario);
        foreach (var phase in new[] { "before", "after", "selected" })
        {
            Compare(phase + "/admin-offset-vs-keyset", phase, "admin-deep-offset", phase, "admin-deep-keyset");
            Compare(phase + "/customer-offset-vs-keyset", phase, "customer-deep-offset", phase, "customer-deep-keyset");
            Compare(phase + "/technician-offset-vs-keyset", phase, "technician-deep-offset", phase, "technician-deep-keyset");
            Compare(phase + "/admin-offset-page-keys", phase, "admin-deep-offset", phase, "admin-offset-page-keys");
            Compare(phase + "/include-vs-projection", phase, "full-entities-include", phase, "admin-deep-offset");
            Compare(phase + "/binary-vs-metadata", phase, "attachment-full-binary", phase, "attachment-metadata-only");
        }
        return File.WriteAllLinesAsync(path, rows, ct);
    }

    private sealed record PlanStats(long? Reads, long? LobReads, int CounterNodes);
    private sealed record Cursor(DateTime CreatedAt, int ComplaintId);
    private sealed record ReportRow(int ComplaintId, string TicketNumber, string CustomerName, int? TechnicianId,
        string? TechnicianName, string DeviceType, string DeviceBrand, string DeviceModel, ComplaintStatus Status, DateTime CreatedAt);
    private sealed record AttachmentRow(int AttachmentId, int ComplaintId, AttachmentPurpose Purpose, long FileSizeBytes, string ContentType, DateTime UploadedAt);
    private sealed record Sample(int Rows, double Milliseconds, long? LogicalReads, long? LobReads);
    private sealed record Measurement(string Phase, string Scenario, int Rows, double Milliseconds, double? Reads, double? LobReads);
}

internal sealed record CapturedParameter(string Name, SqlDbType Type, int Size, byte Precision, byte Scale, object? Value);
internal sealed record CapturedCommand(string Text, IReadOnlyList<CapturedParameter> Parameters);

internal sealed class QueryCapture : DbCommandInterceptor
{
    public CapturedCommand? Last { get; set; }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Last = new CapturedCommand(command.CommandText, command.Parameters.Cast<SqlParameter>()
            .Select(p => new CapturedParameter(p.ParameterName, p.SqlDbType, p.Size,
                p.Precision, p.Scale, p.Value)).ToArray());
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }
}
