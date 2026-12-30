using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RepairSystem.Api.Controllers;
using RepairSystem.Api.Validation;
using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Application.Interfaces.RepairWorkflow;
using RepairSystem.Application.Services.RepairWorkflow;
using RepairSystem.Domain.Constants;
using RepairSystem.Domain.Entities;
using RepairSystem.Domain.Enums;

namespace RepairSystem.Api.Tests;

[TestClass]
public sealed class ComplaintDocumentsControllerTests
{
    private static readonly byte[] PdfBytes = Encoding.ASCII.GetBytes("%PDF-1.7\ninvoice\n%%EOF");

    [TestMethod]
    public async Task UploadPurchaseInvoice_SavesPdfAndSanitizesDisplayFileName()
    {
        var (controller, documents, _, _) = CreateController();
        using var input = new MemoryStream(PdfBytes);
        var file = new FormFile(input, 0, PdfBytes.Length, "file", @"C:\fakepath\invoice-original.pdf");

        var result = await controller.UploadPurchaseInvoice(101, file, default);

        Assert.IsInstanceOfType<CreatedAtActionResult>(result);
        Assert.HasCount(1, documents.Stored);
        Assert.AreEqual("invoice-original.pdf", documents.Stored[0].OriginalFileName);
        CollectionAssert.AreEqual(PdfBytes, documents.Stored[0].FileData);
        CollectionAssert.AreEqual(SHA256.HashData(PdfBytes), documents.Stored[0].Sha256Checksum);
    }

    [TestMethod]
    public async Task UploadPurchaseInvoice_RejectsNonPdfExtension()
    {
        var (controller, documents, validator, _) = CreateController();
        using var input = new MemoryStream(PdfBytes);
        var file = new FormFile(input, 0, PdfBytes.Length, "file", "invoice.jpg");

        var result = await controller.UploadPurchaseInvoice(101, file, default);

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        Assert.IsEmpty(documents.Stored);
        Assert.AreEqual(0, validator.Calls);
    }

    [TestMethod]
    public async Task UploadPurchaseInvoice_RejectsStructurallyInvalidPdf()
    {
        var (controller, documents, validator, _) = CreateController();
        validator.IsValid = false;
        using var input = new MemoryStream(PdfBytes);
        var file = new FormFile(input, 0, PdfBytes.Length, "file", "invoice.pdf");

        var result = await controller.UploadPurchaseInvoice(101, file, default);

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        Assert.AreEqual(1, validator.Calls);
        Assert.IsEmpty(documents.Stored);
    }

    [TestMethod]
    public async Task UploadPurchaseInvoice_RejectsFilesAboveFiveMegabytesBeforeReading()
    {
        var (controller, documents, validator, _) = CreateController();
        using var input = new MemoryStream(new byte[8]);
        var file = new FormFile(input, 0, UploadLimits.MaxFileBytes + 1,
            "file", "large-invoice.pdf");

        var result = await controller.UploadPurchaseInvoice(101, file, default);

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        Assert.AreEqual(0, validator.Calls);
        Assert.IsEmpty(documents.Stored);
    }

    [TestMethod]
    public async Task DownloadDocument_ReturnsPdfAsAttachmentWithNoStoreHeaders()
    {
        var (controller, documents, _, _) = CreateController();
        var service = new ComplaintDocumentService(
            new FakeWorkflowRepository(), documents);
        var saved = await service.UploadPurchaseInvoiceAsync(
            101, 7, "invoice.pdf", PdfBytes, default);

        var result = await controller.DownloadDocument(
            101, saved.ComplaintDocumentId, default);

        var file = result as FileContentResult;
        Assert.IsNotNull(file);
        var downloadedFile = file!;
        CollectionAssert.AreEqual(PdfBytes, downloadedFile.FileContents);
        Assert.AreEqual("application/pdf", downloadedFile.ContentType);
        Assert.AreEqual("invoice.pdf", downloadedFile.FileDownloadName);
        Assert.AreEqual("no-store", controller.Response.Headers.CacheControl.ToString());
        Assert.AreEqual("nosniff", controller.Response.Headers["X-Content-Type-Options"].ToString());
        Assert.AreEqual("sandbox", controller.Response.Headers["Content-Security-Policy"].ToString());
    }

    [TestMethod]
    public async Task UploadPurchaseInvoice_TruncatesLongNameWithoutSplittingSurrogatePair()
    {
        var (controller, documents, _, _) = CreateController();
        using var input = new MemoryStream(PdfBytes);
        var submittedName = new string('a', 250) + "😀.pdf";
        var file = new FormFile(input, 0, PdfBytes.Length, "file", submittedName);

        var result = await controller.UploadPurchaseInvoice(101, file, default);

        Assert.IsInstanceOfType<CreatedAtActionResult>(result);
        var savedName = documents.Stored.Single().OriginalFileName;
        Assert.IsLessThanOrEqualTo(255, savedName.Length);
        Assert.AreEqual(new string('a', 250) + ".pdf", savedName);
        Assert.IsFalse(char.IsHighSurrogate(savedName[^5]));
    }

    [TestMethod]
    public async Task UploadPurchaseInvoice_RejectsInactiveCustomerBeforeParsingPdf()
    {
        var (controller, documents, validator, workflow) = CreateController();
        workflow.Actor.IsActive = false;
        using var input = new MemoryStream(PdfBytes);
        var file = new FormFile(input, 0, PdfBytes.Length, "file", "invoice.pdf");

        var result = await controller.UploadPurchaseInvoice(101, file, default);

        Assert.IsInstanceOfType<ObjectResult>(result);
        Assert.AreEqual(StatusCodes.Status403Forbidden, ((ObjectResult)result).StatusCode);
        Assert.AreEqual(0, validator.Calls);
        Assert.IsEmpty(documents.Stored);
    }

    [TestMethod]
    public async Task UploadPurchaseInvoice_RejectsNonOwnerBeforeParsingPdf()
    {
        var (controller, documents, validator, workflow) = CreateController();
        workflow.Complaint.CustomerId = 99;
        using var input = new MemoryStream(PdfBytes);
        var file = new FormFile(input, 0, PdfBytes.Length, "file", "invoice.pdf");

        var result = await controller.UploadPurchaseInvoice(101, file, default);

        Assert.IsInstanceOfType<NotFoundObjectResult>(result);
        Assert.AreEqual(0, validator.Calls);
        Assert.IsEmpty(documents.Stored);
    }

    [TestMethod]
    public async Task UploadPurchaseInvoice_RejectsStemlessPdfFilenameBeforeParsing()
    {
        var (controller, documents, validator, _) = CreateController();
        using var input = new MemoryStream(PdfBytes);
        var file = new FormFile(input, 0, PdfBytes.Length, "file", "\u0001.pdf");

        var result = await controller.UploadPurchaseInvoice(101, file, default);

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        Assert.AreEqual(0, validator.Calls);
        Assert.IsEmpty(documents.Stored);
    }

    [TestMethod]
    public void UploadPurchaseInvoice_UsesSharedMultipartRequestLimit()
    {
        var method = typeof(ComplaintDocumentsController)
            .GetMethod(nameof(ComplaintDocumentsController.UploadPurchaseInvoice))!;
        var requestLimit = method.GetCustomAttributes(typeof(RequestSizeLimitAttribute), true)
            .Cast<RequestSizeLimitAttribute>().Single();
        var formLimit = method.GetCustomAttributes(typeof(RequestFormLimitsAttribute), true)
            .Cast<RequestFormLimitsAttribute>().Single();

        var requestLimitBytes = ((Microsoft.AspNetCore.Http.Metadata.IRequestSizeLimitMetadata)requestLimit)
            .MaxRequestBodySize.GetValueOrDefault();

        Assert.AreEqual(UploadLimits.MaxMultipartRequestBytes, requestLimitBytes);
        Assert.AreEqual(UploadLimits.MaxMultipartRequestBytes, formLimit.MultipartBodyLengthLimit);
    }

    private static (ComplaintDocumentsController Controller, FakeDocumentRepository Documents,
        FakePdfValidator Validator, FakeWorkflowRepository Workflow) CreateController()
    {
        var documents = new FakeDocumentRepository();
        var validator = new FakePdfValidator();
        var workflow = new FakeWorkflowRepository();
        var service = new ComplaintDocumentService(workflow, documents);
        var controller = new ComplaintDocumentsController(service, validator)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, "7")], "test"))
                }
            }
        };
        return (controller, documents, validator, workflow);
    }

    private sealed class FakePdfValidator : IPurchaseInvoicePdfValidator
    {
        public bool IsValid { get; set; } = true;
        public int Calls { get; private set; }
        public bool IsValidPdf(byte[] fileData)
        {
            Calls++;
            return IsValid;
        }
    }

    private sealed class FakeDocumentRepository : IComplaintDocumentRepository
    {
        public List<ComplaintDocument> Stored { get; } = new();

        public Task<IReadOnlyList<PurchaseInvoiceDocumentDto>> GetComplaintDocumentsAsync(
            int complaintId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PurchaseInvoiceDocumentDto>>(
                Stored.Where(x => x.ComplaintId == complaintId &&
                                  x.DocumentType == ComplaintDocumentType.PurchaseInvoice)
                    .Select(x => new PurchaseInvoiceDocumentDto(
                        x.ComplaintDocumentId, x.ComplaintId, x.OriginalFileName,
                        x.ContentType, x.FileSizeBytes, x.UploadedAtUtc,
                        Convert.ToHexString(x.Sha256Checksum)))
                    .ToArray());

        public Task<ComplaintDocument?> GetComplaintDocumentAsync(
            int complaintId, int documentId, CancellationToken ct) =>
            Task.FromResult(Stored.SingleOrDefault(x =>
                x.ComplaintId == complaintId && x.ComplaintDocumentId == documentId));

        public Task AddComplaintDocumentAsync(ComplaintDocument document, CancellationToken ct)
        {
            document.ComplaintDocumentId = Stored.Count + 1;
            Stored.Add(document);
            return Task.CompletedTask;
        }

    }

    private sealed class FakeWorkflowRepository : IRepairWorkflowRepository
    {
        public User Actor { get; } = new() { UserId = 7, Role = UserRole.Customer, IsActive = true };
        public Complaint Complaint { get; } = new()
        {
            ComplaintId = 101, CustomerId = 7, AssignedTechnicianId = 20,
            TicketNumber = "TKT-101"
        };

        public Task<User?> GetUserAsync(int userId, CancellationToken ct) =>
            Task.FromResult<User?>(userId == Actor.UserId ? Actor : null);

        public Task<Complaint?> GetComplaintAsync(int complaintId, CancellationToken ct, bool track = true) =>
            Task.FromResult<Complaint?>(complaintId == Complaint.ComplaintId ? Complaint : null);

        public Task<Quote?> GetQuoteAsync(int complaintId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<Attachment>> GetAttachmentsAsync(int complaintId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Attachment?> GetAttachmentAsync(int complaintId, int attachmentId, CancellationToken ct) => throw new NotSupportedException();
        public Task SaveQuoteChangeAsync(Quote quote, bool isNew, ComplaintStatusHistory history,
            BusinessActivityEvent activity, CancellationToken ct) => throw new NotSupportedException();
        public Task ExecuteAttachmentWriteAsync(Func<Task> operation, CancellationToken ct) => operation();
        public Task AddAttachmentAsync(Attachment attachment, CancellationToken ct) => throw new NotSupportedException();
    }
}
