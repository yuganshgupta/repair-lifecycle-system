using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Application.Interfaces.RepairWorkflow;
using RepairSystem.Application.Services.RepairWorkflow;
using RepairSystem.Domain.Constants;
using RepairSystem.Domain.Entities;
using RepairSystem.Domain.Enums;

namespace RepairSystem.Application.Tests;

[TestClass]
public sealed class ComplaintDocumentServiceTests
{
    private static readonly byte[] SamplePdf =
        Encoding.ASCII.GetBytes("%PDF-1.7\nunit-test-document\n%%EOF");

    [TestMethod]
    public async Task UploadPurchaseInvoice_StoresExactBytesAndSha256()
    {
        var (service, _, documents) = CreateService(UserRole.Customer, userId: 7);

        var result = await service.UploadPurchaseInvoiceAsync(
            101, 7, "purchase-invoice.pdf", SamplePdf, default);

        Assert.HasCount(1, documents.Stored);
        var saved = documents.Stored[0];
        CollectionAssert.AreEqual(SamplePdf, saved.FileData);
        CollectionAssert.AreEqual(SHA256.HashData(SamplePdf), saved.Sha256Checksum);
        Assert.AreEqual("application/pdf", saved.ContentType);
        Assert.AreEqual(ComplaintDocumentType.PurchaseInvoice, saved.DocumentType);
        Assert.AreEqual(SamplePdf.LongLength, saved.FileSizeBytes);
        Assert.AreEqual(7, saved.UploadedByUserId);
        Assert.AreEqual("purchase-invoice.pdf", result.OriginalFileName);
    }

    [TestMethod]
    public async Task UploadPurchaseInvoice_AllowsMultipleSupplementaryDocuments()
    {
        var (service, _, documents) = CreateService(UserRole.Customer, userId: 7);

        await service.UploadPurchaseInvoiceAsync(101, 7, "invoice-original.pdf", SamplePdf, default);
        await service.UploadPurchaseInvoiceAsync(101, 7, "invoice-corrected.pdf", SamplePdf, default);

        Assert.HasCount(2, documents.Stored);
    }

    [TestMethod]
    public async Task UploadPurchaseInvoice_RejectsNonCustomerUploader()
    {
        var (service, _, documents) = CreateService(UserRole.Technician, userId: 20);

        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() =>
            service.UploadPurchaseInvoiceAsync(101, 20, "invoice.pdf", SamplePdf, default));

        Assert.AreEqual(WorkflowError.Forbidden, error.Error);
        Assert.IsEmpty(documents.Stored);
    }

    [TestMethod]
    public async Task UploadPurchaseInvoice_RejectsDifferentCustomer()
    {
        var (service, workflow, documents) = CreateService(UserRole.Customer, userId: 8);
        workflow.Ticket.CustomerId = 7;

        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() =>
            service.UploadPurchaseInvoiceAsync(101, 8, "invoice.pdf", SamplePdf, default));

        Assert.AreEqual(WorkflowError.NotFound, error.Error);
        Assert.IsEmpty(documents.Stored);
    }

    [TestMethod]
    public async Task UploadPurchaseInvoice_RejectsOversizedData()
    {
        var (service, _, documents) = CreateService(UserRole.Customer, userId: 7);
        var oversized = new byte[(int)UploadLimits.MaxFileBytes + 1];
        "%PDF-"u8.CopyTo(oversized);

        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() =>
            service.UploadPurchaseInvoiceAsync(101, 7, "invoice.pdf", oversized, default));

        Assert.AreEqual(WorkflowError.Invalid, error.Error);
        Assert.IsEmpty(documents.Stored);
    }

    [TestMethod]
    public async Task UploadPurchaseInvoice_RejectsInactiveCustomer()
    {
        var (service, workflow, documents) = CreateService(UserRole.Customer, userId: 7);
        workflow.Actor.IsActive = false;

        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() =>
            service.UploadPurchaseInvoiceAsync(101, 7, "invoice.pdf", SamplePdf, default));

        Assert.AreEqual(WorkflowError.Forbidden, error.Error);
        Assert.IsEmpty(documents.Stored);
    }

    [TestMethod]
    public async Task UploadPurchaseInvoice_RejectsAdminUploader()
    {
        var (service, _, documents) = CreateService(UserRole.Admin, userId: 1);

        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() =>
            service.UploadPurchaseInvoiceAsync(101, 1, "invoice.pdf", SamplePdf, default));

        Assert.AreEqual(WorkflowError.Forbidden, error.Error);
        Assert.IsEmpty(documents.Stored);
    }

    [TestMethod]
    public async Task UploadPurchaseInvoice_RechecksActiveAccountInsideWriteTransaction()
    {
        var (service, workflow, documents) = CreateService(UserRole.Customer, userId: 7);
        workflow.ActorOnSecondRead = new User
        {
            UserId = 7, Role = UserRole.Customer, IsActive = false
        };

        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() =>
            service.UploadPurchaseInvoiceAsync(101, 7, "invoice.pdf", SamplePdf, default));

        Assert.AreEqual(WorkflowError.Forbidden, error.Error);
        Assert.AreEqual(2, workflow.UserReadCount);
        Assert.IsEmpty(documents.Stored);
    }

    [TestMethod]
    public async Task UploadPurchaseInvoice_RechecksComplaintOwnershipInsideWriteTransaction()
    {
        var (service, workflow, documents) = CreateService(UserRole.Customer, userId: 7);
        workflow.TicketOnSecondRead = new Complaint
        {
            ComplaintId = 101, CustomerId = 99, AssignedTechnicianId = 20,
            TicketNumber = "TKT-101"
        };

        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() =>
            service.UploadPurchaseInvoiceAsync(101, 7, "invoice.pdf", SamplePdf, default));

        Assert.AreEqual(WorkflowError.NotFound, error.Error);
        Assert.AreEqual(2, workflow.ComplaintReadCount);
        Assert.IsEmpty(documents.Stored);
    }

    [TestMethod]
    public async Task UploadPurchaseInvoice_RejectsStemlessAndControlCharacterNames()
    {
        var (service, _, documents) = CreateService(UserRole.Customer, userId: 7);

        await Assert.ThrowsExactlyAsync<WorkflowException>(() =>
            service.UploadPurchaseInvoiceAsync(101, 7, ".pdf", SamplePdf, default));
        await Assert.ThrowsExactlyAsync<WorkflowException>(() =>
            service.UploadPurchaseInvoiceAsync(101, 7, "invoice\0.pdf", SamplePdf, default));

        Assert.IsEmpty(documents.Stored);
    }

    [TestMethod]
    public async Task GetDocuments_AllowsAdminAndReturnsMetadata()
    {
        var (service, _, documents) = CreateService(UserRole.Admin, userId: 1);
        documents.Stored.Add(NewDocument(101, "invoice.pdf", SamplePdf));

        var result = await service.GetDocumentsAsync(101, 1, default);

        Assert.HasCount(1, result);
        Assert.AreEqual("invoice.pdf", result[0].OriginalFileName);
        Assert.AreEqual("application/pdf", result[0].ContentType);
    }

    [TestMethod]
    public async Task GetDocuments_AllowsOnlyCurrentlyAssignedTechnician()
    {
        var (service, workflow, _) = CreateService(UserRole.Technician, userId: 20);
        workflow.Ticket.AssignedTechnicianId = 20;
        await service.GetDocumentsAsync(101, 20, default);

        workflow.Ticket.AssignedTechnicianId = 21;
        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() =>
            service.GetDocumentsAsync(101, 20, default));

        Assert.AreEqual(WorkflowError.NotFound, error.Error);
    }

    [TestMethod]
    public async Task GetDocument_RejectsTamperedStoredBytes()
    {
        var (service, _, documents) = CreateService(UserRole.Customer, userId: 7);
        var document = NewDocument(101, "invoice.pdf", SamplePdf);
        documents.Stored.Add(document);
        document.FileData[10] ^= 0x01;

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            service.GetDocumentAsync(101, document.ComplaintDocumentId, 7, default));
    }

    [TestMethod]
    public async Task GetDocument_RejectsDifferentComplaintDocumentId()
    {
        var (service, _, documents) = CreateService(UserRole.Customer, userId: 7);
        documents.Stored.Add(NewDocument(102, "other.pdf", SamplePdf));

        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() =>
            service.GetDocumentAsync(101, 1, 7, default));

        Assert.AreEqual(WorkflowError.NotFound, error.Error);
    }

    private static (ComplaintDocumentService Service, FakeWorkflowRepository Workflow,
        FakeDocumentRepository Documents) CreateService(UserRole role, int userId)
    {
        var workflow = new FakeWorkflowRepository
        {
            Actor = new User { UserId = userId, Role = role, IsActive = true },
            Ticket = new Complaint
            {
                ComplaintId = 101,
                CustomerId = 7,
                AssignedTechnicianId = 20,
                TicketNumber = "TKT-101"
            }
        };
        var documents = new FakeDocumentRepository();
        return (new ComplaintDocumentService(workflow, documents), workflow, documents);
    }

    private static ComplaintDocument NewDocument(int complaintId, string fileName, byte[] bytes) => new()
    {
        ComplaintDocumentId = 1,
        ComplaintId = complaintId,
        UploadedByUserId = 7,
        DocumentType = ComplaintDocumentType.PurchaseInvoice,
        OriginalFileName = fileName,
        ContentType = "application/pdf",
        FileSizeBytes = bytes.LongLength,
        FileData = bytes.ToArray(),
        Sha256Checksum = SHA256.HashData(bytes),
        UploadedAtUtc = DateTime.UtcNow
    };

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
        public User Actor { get; set; } = null!;
        public User? ActorOnSecondRead { get; set; }
        public Complaint Ticket { get; set; } = null!;
        public Complaint? TicketOnSecondRead { get; set; }
        public int UserReadCount { get; private set; }
        public int ComplaintReadCount { get; private set; }

        public Task<User?> GetUserAsync(int userId, CancellationToken ct)
        {
            UserReadCount++;
            var current = UserReadCount >= 2 ? ActorOnSecondRead ?? Actor : Actor;
            return Task.FromResult<User?>(current.UserId == userId ? current : null);
        }

        public Task<Complaint?> GetComplaintAsync(int complaintId, CancellationToken ct, bool track = true)
        {
            ComplaintReadCount++;
            var current = ComplaintReadCount >= 2 ? TicketOnSecondRead ?? Ticket : Ticket;
            return Task.FromResult<Complaint?>(current.ComplaintId == complaintId ? current : null);
        }

        public Task<Quote?> GetQuoteAsync(int complaintId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<Attachment>> GetAttachmentsAsync(int complaintId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Attachment?> GetAttachmentAsync(int complaintId, int attachmentId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task SaveQuoteChangeAsync(Quote quote, bool isNew, ComplaintStatusHistory history,
            BusinessActivityEvent activity, CancellationToken ct) => throw new NotSupportedException();

        public Task ExecuteAttachmentWriteAsync(Func<Task> operation, CancellationToken ct) => operation();

        public Task AddAttachmentAsync(Attachment attachment, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
