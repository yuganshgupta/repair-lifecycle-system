using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Application.Interfaces.RepairWorkflow;
using RepairSystem.Application.Services.RepairWorkflow;
using RepairSystem.Domain.Entities;
using RepairSystem.Domain.Enums;

namespace RepairSystem.Application.Tests;

[TestClass]
public sealed class RepairWorkflowServiceTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [TestMethod]
    public async Task Quote_AfterTransfer_AcceptsPreviousTechnicianEvidence()
    {
        var repo = new FakeRepository();
        var proof = repo.AddProof(20);
        repo.Ticket.ReassignToTechnician(21);

        var result = await Submit(repo, 21);

        Assert.AreEqual(ComplaintStatus.QuotePending, repo.Ticket.Status);
        Assert.AreEqual(21, repo.SavedQuote!.TechnicianId);
        Assert.AreEqual(20, proof.UploadedByUserId);
        Assert.AreEqual(ComplaintStatus.QuotePending, repo.History!.NewStatus);
        Assert.AreEqual(21, repo.History.ChangedByUserId);
        Assert.AreEqual(BusinessActivityType.QuotationSubmitted, repo.Activity!.EventType);
        Assert.AreEqual(300m, result.InspectionFee);
        Assert.AreEqual(0m, result.InspectionFeeDue);
        Assert.AreEqual(1, repo.SaveCount);
    }

    [TestMethod]
    public async Task Quote_CurrentTechnicianEvidence_RemainsAccepted()
    {
        var repo = new FakeRepository();
        repo.AddProof(20);
        await Submit(repo, 20);
        Assert.AreEqual(1, repo.SaveCount);
    }

    [TestMethod]
    public async Task Quote_WithoutWarrantyProof_IsRejected()
    {
        var repo = new FakeRepository();
        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() => Submit(repo, 20));
        Assert.AreEqual(WorkflowError.Invalid, error.Error);
        Assert.AreEqual(ComplaintStatus.InDiagnosis, repo.Ticket.Status);
        Assert.AreEqual(0, repo.SaveCount);
    }

    [TestMethod]
    public async Task Quote_OtherEvidencePurpose_DoesNotSatisfyWarrantyProof()
    {
        var repo = new FakeRepository();
        repo.AddProof(20).Purpose = AttachmentPurpose.RepairProgressProof;
        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() => Submit(repo, 20));
        Assert.AreEqual(WorkflowError.Invalid, error.Error);
        Assert.AreEqual(0, repo.SaveCount);
    }

    [TestMethod]
    public async Task Quote_OtherComplaintProof_DoesNotSatisfyWarrantyProof()
    {
        var repo = new FakeRepository();
        repo.AddProof(20).ComplaintId = 102;
        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() => Submit(repo, 20));
        Assert.AreEqual(WorkflowError.Invalid, error.Error);
        Assert.AreEqual(0, repo.SaveCount);
    }

    [TestMethod]
    public async Task Quote_FormerTechnician_CannotSubmitAfterTransfer()
    {
        var repo = new FakeRepository();
        repo.AddProof(20);
        repo.Ticket.ReassignToTechnician(21);
        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() => Submit(repo, 20));
        Assert.AreEqual(WorkflowError.NotFound, error.Error);
        Assert.AreEqual(0, repo.SaveCount);
    }

    private static Task<QuoteDto> Submit(FakeRepository repo, int actorId) =>
        new RepairWorkflowService(repo).SubmitQuoteAsync(101, actorId,
            new SubmitQuoteRequest("Damaged connector", false, "Physical damage",
                new List<QuoteLineRequest> { new(0, "Connector", 1, 500m) }), 300m, Ct);

    private sealed class FakeRepository : IRepairWorkflowRepository
    {
        public Complaint Ticket { get; } = new()
        {
            ComplaintId = 101, CustomerId = 7, AssignedTechnicianId = 20,
            Status = ComplaintStatus.InDiagnosis, TicketNumber = "TKT-101"
        };
        public List<Attachment> Attachments { get; } = new();
        public Quote? SavedQuote { get; private set; }
        public ComplaintStatusHistory? History { get; private set; }
        public BusinessActivityEvent? Activity { get; private set; }
        public int SaveCount { get; private set; }

        public Attachment AddProof(int uploader)
        {
            var attachment = new Attachment
            {
                ComplaintId = 101, UploadedByUserId = uploader,
                Purpose = AttachmentPurpose.WarrantyRejectionProof
            };
            Attachments.Add(attachment);
            return attachment;
        }

        public Task<User?> GetUserAsync(int userId, CancellationToken ct) =>
            Task.FromResult<User?>(new User { UserId = userId, Role = UserRole.Technician,
                IsActive = true, FullName = $"Technician {userId}" });
        public Task<Complaint?> GetComplaintAsync(int complaintId, CancellationToken ct) =>
            Task.FromResult<Complaint?>(complaintId == Ticket.ComplaintId ? Ticket : null);
        public Task<Quote?> GetQuoteAsync(int complaintId, CancellationToken ct) => Task.FromResult(SavedQuote);
        public Task<IReadOnlyList<Attachment>> GetAttachmentsAsync(int complaintId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Attachment>>(Attachments);
        public Task<Attachment?> GetAttachmentAsync(int complaintId, int attachmentId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task AddAttachmentAsync(Attachment attachment, CancellationToken ct) => throw new NotSupportedException();
        public Task SaveQuoteChangeAsync(Quote quote, bool isNew, ComplaintStatusHistory history,
            BusinessActivityEvent activity, CancellationToken ct)
        {
            SavedQuote = quote;
            History = history;
            Activity = activity;
            SaveCount++;
            return Task.CompletedTask;
        }
    }
}
