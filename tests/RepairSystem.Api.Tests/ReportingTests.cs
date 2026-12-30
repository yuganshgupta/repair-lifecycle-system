using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using RepairSystem.Api.Reporting;
using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Application.Contracts.Reporting;
using RepairSystem.Application.Interfaces.Reporting;
using RepairSystem.Domain.Entities;
using RepairSystem.Domain.Enums;
using RepairSystem.Infrastructure.Data;
using RepairSystem.Infrastructure.Repositories.Reporting;

namespace RepairSystem.Api.Tests;

[TestClass]
public sealed class ReportingTests
{
    private static readonly DateTime Day = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private static IQueryable<Complaint> Complaints() => new[]
    {
        new Complaint { ComplaintId = 1, CustomerId = 10, AssignedTechnicianId = 20,
            TicketNumber = "TKT-01", DeviceBrand = "Dell", Status = ComplaintStatus.InRepair,
            CreatedAt = Day, Customer = new User { FullName = "Customer A" } },
        new Complaint { ComplaintId = 2, CustomerId = 11, AssignedTechnicianId = 21,
            TicketNumber = "TKT-02", DeviceBrand = "HP", Status = ComplaintStatus.Assigned,
            CreatedAt = Day.AddDays(1), Customer = new User { FullName = "Customer B" } },
        new Complaint { ComplaintId = 3, CustomerId = 10, TicketNumber = "TKT-03",
            DeviceBrand = "Dell", Status = ComplaintStatus.Submitted,
            CreatedAt = Day, Customer = new User { FullName = "Customer A" } }
    }.AsQueryable();

    [TestMethod]
    public void RepositoryScope_CustomerAndTechnicianCannotSeeUnrelatedRecords()
    {
        var source = Complaints();
        int[] Ids(ReportAccount actor) => ReportingRepository.Scope(source, actor).Select(x => x.ComplaintId).ToArray();
        CollectionAssert.AreEqual(new[] { 1, 3 }, Ids(new(10, UserRole.Customer, true)));
        CollectionAssert.AreEqual(new[] { 1 }, Ids(new(20, UserRole.Technician, true)));
        CollectionAssert.AreEqual(new[] { 1, 2, 3 }, Ids(new(99, UserRole.Admin, true)));
        Assert.IsEmpty(Ids(new(99, UserRole.Admin, false)));
    }

    [TestMethod]
    public void RepositoryFilters_UseExclusiveUpperDateAndStableOrder()
    {
        var search = new ComplaintSearch("Dell", null, null, false, Day, Day.AddDays(1), true, 1, 20);
        var query = ReportingRepository.Filter(Complaints(), search);
        CollectionAssert.AreEqual(new[] { 3, 1 },
            ReportingRepository.Order(query, true).Select(x => x.ComplaintId).ToArray());
        CollectionAssert.AreEqual(new[] { 1, 3 },
            ReportingRepository.Order(query, false).Select(x => x.ComplaintId).ToArray());
        CollectionAssert.AreEqual(new[] { 3 }, ReportingRepository.Filter(query,
            search with { UnassignedOnly = true }).Select(x => x.ComplaintId).ToArray());
        Assert.HasCount(2, ReportingRepository.Filter(Complaints(), search with { Search = null }).ToArray());
    }

    [TestMethod]
    public void PaginationQuery_TranslatesToSqlServerWithoutDatabaseConnection()
    {
        using var db = new RepairDbContext(new DbContextOptionsBuilder<RepairDbContext>()
            .UseSqlServer("Server=(localdb)\\MSSQLLocalDB;Database=ReportingSqlTranslation;Trusted_Connection=True;TrustServerCertificate=True")
            .Options);
        var filter = new ComplaintSearch("Dell", ComplaintStatus.InRepair, null, false, Day, Day.AddDays(1), true, 2, 20);
        var scoped = ReportingRepository.Scope(db.Complaints.AsNoTracking(), new(10, UserRole.Customer, true));
        var sql = ReportingRepository.Order(ReportingRepository.Filter(scoped, filter), true)
            .Skip(20).Take(20).Select(x => new { x.ComplaintId, x.TicketNumber, x.Customer.FullName }).ToQueryString();
        StringAssert.Contains(sql, "OFFSET");
        StringAssert.Contains(sql, "FETCH NEXT");
        StringAssert.Contains(sql, "CustomerId");
    }

    [TestMethod]
    public void Cursor_RespectsScopeAndTimestampTieInBothDirections()
    {
        var all = Complaints();
        var scoped = ReportingRepository.Scope(all, new(10, UserRole.Customer, true));
        var newest = new ComplaintSearch(null, null, null, false, null, null, true, 2, 1,
            true, new ComplaintCursor(Day, 3));
        CollectionAssert.AreEqual(new[] { 1 }, ReportingRepository.PageRows(all, scoped, newest)
            .Select(x => x.ComplaintId).ToArray());
        var oldest = newest with { NewestFirst = false, Cursor = new ComplaintCursor(Day, 1) };
        CollectionAssert.AreEqual(new[] { 3 }, ReportingRepository.PageRows(all, scoped, oldest)
            .Select(x => x.ComplaintId).ToArray());
        // A cursor containing another customer's ID cannot grant access.
        var unrelated = newest with { Cursor = new ComplaintCursor(Day.AddDays(1), 2) };
        CollectionAssert.AreEqual(new[] { 3, 1 }, ReportingRepository.PageRows(all, scoped, unrelated)
            .Select(x => x.ComplaintId).ToArray());
    }

    [TestMethod]
    public void IndexAndProjectionQueries_TranslateWithoutConnecting()
    {
        using var db = new RepairDbContext(new DbContextOptionsBuilder<RepairDbContext>()
            .UseSqlServer("Server=(localdb)\\MSSQLLocalDB;Database=ReportingSqlTranslation;Trusted_Connection=True;TrustServerCertificate=True")
            .Options);
        var all = db.Complaints.AsNoTracking();
        var scope = ReportingRepository.Scope(all, new(10, UserRole.Customer, true));
        var request = new ComplaintSearch(null, null, null, false, null, null, true, 2, 20);
        var offsetSql = ReportingRepository.PageRows(all, scope, request)
            .Select(x => new { x.ComplaintId, x.Customer.FullName }).ToQueryString();
        StringAssert.Contains(offsetSql, "OFFSET");
        StringAssert.Contains(offsetSql, "CustomerId");
        var cursorSql = ReportingRepository.PageRows(all, scope,
                request with { UseCursor = true, Cursor = new ComplaintCursor(Day, 3) })
            .Select(x => new { x.ComplaintId, x.Customer.FullName }).ToQueryString();
        Assert.IsFalse(cursorSql.Contains("OFFSET", StringComparison.OrdinalIgnoreCase));
        StringAssert.Contains(cursorSql, "CreatedAt");
        StringAssert.Contains(cursorSql, "CustomerId");

        var assignedSql = RepairSystem.Infrastructure.Repositories.Complaints.ComplaintRepository
            .AssignedProjection(all, 20).ToQueryString();
        StringAssert.Contains(assignedSql, "FullName");
        Assert.IsFalse(assignedSql.Contains("PasswordHash", StringComparison.OrdinalIgnoreCase));

        var indexes = db.Model.FindEntityType(typeof(Complaint))!.GetIndexes();
        Assert.IsTrue(indexes.Any(i => i.GetDatabaseName() == "IX_Complaints_CreatedAt_ComplaintId"));
        Assert.IsTrue(indexes.Any(i => i.GetDatabaseName() == "IX_Complaints_CustomerId_CreatedAt_ComplaintId"));
    }

    [TestMethod]
    public void Pdf_ProducesReadableStructuredReport()
    {
        var bytes = new RepairReportPdf().Render(SampleReport(), default);
        Assert.IsTrue(bytes.AsSpan().StartsWith("%PDF-"u8));
        Assert.IsLessThan(20 * 1024 * 1024, bytes.Length);

        var text = ExtractPdfText(bytes, out var pageCount);
        Assert.IsGreaterThanOrEqualTo(1, pageCount);
        StringAssert.Contains(text, "REPAIR REPORT");
        StringAssert.Contains(text, "TKT-01");
        StringAssert.Contains(text, "Customer A");
        StringAssert.Contains(text, "Intermittent shutdown");
        StringAssert.Contains(text, "DIAGNOSIS AND QUOTATION");
        StringAssert.Contains(text, "ESTIMATED REPAIR TOTAL");
        StringAssert.Contains(text.ToUpperInvariant(), "NOT A PAYMENT RECEIPT");
    }

    [TestMethod]
    public void Pdf_PaginatesLongHistoryAndRetainsReadableText()
    {
        var report = SampleReport() with
        {
            History = Enumerable.Range(1, 120).Select(i => new ReportHistory(
                "InDiagnosis", "InRepair", $"Technician {i}", Day.AddMinutes(i))).ToArray(),
            HistoryCount = 120,
            Evidence = [new(1, "CustomerIssueProof", "Customer A", Day, 79, true)],
            EvidenceCount = 1,
            Photos = [new(1, AttachmentPurpose.CustomerIssueProof, Day, "image/png",
                Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAFklEQVR4nGOUS9nHwMDAxMDAwMDAAAAOigFEJGMdqgAAAABJRU5ErkJggg=="))]
        };
        var bytes = new RepairReportPdf().Render(report, default);
        var text = ExtractPdfText(bytes, out var pageCount);

        Assert.IsGreaterThanOrEqualTo(3, pageCount);
        StringAssert.Contains(text, "Technician 1");
        StringAssert.Contains(text, "Technician 120");
        StringAssert.Contains(text, "PHOTOGRAPHIC EVIDENCE");
        StringAssert.Contains(text.ToUpperInvariant(), "NOT A PAYMENT RECEIPT");
    }

    [TestMethod]
    public void Pdf_HandlesMissingQuoteAndCorruptPreview()
    {
        var report = SampleReport() with
        {
            Quote = null,
            Photos = [new(5, AttachmentPurpose.CustomerIssueProof, Day, "image/png", new byte[16])]
        };
        var bytes = new RepairReportPdf().Render(report, default);
        var text = ExtractPdfText(bytes, out var pageCount);

        Assert.IsGreaterThanOrEqualTo(1, pageCount);
        StringAssert.Contains(text, "No quotation has been submitted");
        StringAssert.Contains(text, "Preview unavailable");
    }

    [TestMethod]
    public async Task Pdf_RendersThreeReportsInParallelAndEachPdfIsReadable()
    {
        using var gate = new ReportGenerationGate(3, TimeSpan.FromSeconds(10));
        using var barrier = new Barrier(3);

        // Dedicated workers ensure all three renders reach the start barrier simultaneously;
        // this tests the real renderer under parallel calls, not just sequential gate leases.
        var tasks = Enumerable.Range(0, 3).Select(index => Task.Factory.StartNew(() =>
        {
            using var lease = gate.TryEnterAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult()
                ?? throw new AssertFailedException("A concurrent report slot was not granted.");
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("The three report renders did not reach the parallel start barrier.");

            var sample = SampleReport();
            var report = sample with
            {
                Header = sample.Header with { TicketNumber = $"TKT-PARALLEL-{index}" }
            };
            return new RepairReportPdf().Render(report, CancellationToken.None);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

        var outputs = await Task.WhenAll(tasks);
        Assert.HasCount(3, outputs);
        for (var i = 0; i < outputs.Length; i++)
        {
            Assert.IsTrue(outputs[i].AsSpan().StartsWith("%PDF-"u8));
            var text = ExtractPdfText(outputs[i], out var pageCount);
            Assert.IsGreaterThanOrEqualTo(1, pageCount);
            StringAssert.Contains(text, $"TKT-PARALLEL-{i}");
            StringAssert.Contains(text.ToUpperInvariant(), "NOT A PAYMENT RECEIPT");
        }
    }

    [TestMethod]
    public async Task PdfEndpoint_Returns429AndRetryAfterWhenGenerationGateIsFull()
    {
        using var gate = new ReportGenerationGate(3, TimeSpan.FromMilliseconds(200));
        using var first = await gate.TryEnterAsync(CancellationToken.None)
            ?? throw new AssertFailedException("First report slot was not granted.");
        using var second = await gate.TryEnterAsync(CancellationToken.None)
            ?? throw new AssertFailedException("Second report slot was not granted.");
        using var third = await gate.TryEnterAsync(CancellationToken.None)
            ?? throw new AssertFailedException("Third report slot was not granted.");

        using var factory = new RepairApiFactory();
        using var configured = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IReportingRepository>();
            services.AddSingleton<IReportingRepository>(new ReportRepository());
            services.RemoveAll<ReportGenerationGate>();
            services.AddSingleton(gate);
        }));
        using var client = configured.CreateClient();
        Authenticate(client, "Customer", 10);

        using var response = await client.GetAsync("/api/reporting/complaints/1/pdf");
        Assert.AreEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.IsTrue(response.Headers.TryGetValues("Retry-After", out var retryAfter));
        Assert.AreEqual("5", retryAfter!.Single());
    }

    [TestMethod]
    public async Task Endpoints_RequireAuthenticationAndAdminStatisticsRole()
    {
        using var factory = new RepairApiFactory();
        using var client = factory.CreateClient();
        using var anonymous = await client.GetAsync("/api/reporting/complaints");
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Authenticate(client, "Customer", 10);
        using var forbidden = await client.GetAsync("/api/reporting/statistics");
        Assert.AreEqual(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [TestMethod]
    public async Task PdfEndpoint_AuthorizesReportScopeAndReturnsDownload()
    {
        using var factory = new RepairApiFactory();
        using var configured = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IReportingRepository>();
            services.AddSingleton<IReportingRepository>(new ReportRepository());
        }));
        using var client = configured.CreateClient();
        Authenticate(client, "Customer", 11);
        using var hidden = await client.GetAsync("/api/reporting/complaints/1/pdf");
        Assert.AreEqual(HttpStatusCode.NotFound, hidden.StatusCode);
        Authenticate(client, "Customer", 10);
        using var response = await client.GetAsync("/api/reporting/complaints/1/pdf");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("application/pdf", response.Content.Headers.ContentType?.MediaType);
        Assert.AreEqual("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.IsTrue(response.Headers.CacheControl?.NoStore ?? false);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.IsTrue(bytes.AsSpan().StartsWith("%PDF-"u8));
    }

    private static string ExtractPdfText(byte[] bytes, out int pageCount)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var document = PdfDocument.Open(stream);

        pageCount = document.NumberOfPages;

        var extractedWords = document.GetPages()
            .SelectMany(page => page.GetWords())
            .Select(word => word.Text);

        return System.Text.RegularExpressions.Regex.Replace(
            string.Join(" ", extractedWords),
            @"\s+",
            " ").Trim();
    }

    private static RepairReport SampleReport() => new(
        new(1, "TKT-01", "Customer A", "Technician", "Laptop", "Dell", "Model A", null,
            "Intermittent shutdown", true, "Completed", Day, Day.AddDays(2)),
        new QuoteDto(1, "Checked power supply", true, null, 0, 0, 0, "Accepted", null,
            Day.AddHours(1), [new("Labor", "Inspection", 1, 0, 0)]),
        "Technician", Day, [], 0, [], 0, [], Day.AddDays(2));

    private static void Authenticate(HttpClient client, string role, int userId)
    {
        var claims = new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.Name, "Integration Test User"), new Claim(ClaimTypes.Email, "integration-test@example.com"),
            new Claim(ClaimTypes.Role, role) };
        var jwt = new JwtSecurityToken(RepairApiFactory.Issuer, RepairApiFactory.Audience, claims,
            expires: DateTime.UtcNow.AddMinutes(5), signingCredentials:
            new SigningCredentials(new SymmetricSecurityKey(RepairApiFactory.SigningKeyBytes), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(jwt));
    }

    private sealed class ReportRepository : IReportingRepository
    {
        public Task<ReportAccount?> FindAccountAsync(int userId, CancellationToken ct)
            => Task.FromResult<ReportAccount?>(new(userId, UserRole.Customer, true));
        public Task<DashboardStatistics> GetStatisticsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<ComplaintSearchPage> SearchAsync(ReportAccount actor, ComplaintSearch search, CancellationToken ct) => throw new NotSupportedException();
        public Task<RepairReport?> GetReportAsync(ReportAccount actor, int complaintId, CancellationToken ct)
            => Task.FromResult<RepairReport?>(actor.UserId == 10 && complaintId == 1 ? SampleReport() : null);
    }
}
