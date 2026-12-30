using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Application.Interfaces.RepairWorkflow;
using RepairSystem.Application.Services.RepairWorkflow;
using RepairSystem.Domain.Constants;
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

    [TestMethod]
    public async Task Quote_NullWarrantyAssessment_IsRejectedEvenWithProof()
    {
        var repo = new FakeRepository();
        repo.AddProof(20);
        var request = new SubmitQuoteRequest("Damaged connector", null, "Physical damage",
            new List<QuoteLineRequest> { new(0, "Connector", 1, 500m) });

        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() =>
            new RepairWorkflowService(repo).SubmitQuoteAsync(101, 20, request, 300m, Ct));

        Assert.AreEqual(WorkflowError.Invalid, error.Error);
        Assert.AreEqual("An explicit warranty assessment is required.", error.Message);
        Assert.AreEqual(ComplaintStatus.InDiagnosis, repo.Ticket.Status);
        Assert.AreEqual(0, repo.SaveCount);
    }

    [TestMethod]
    public async Task Quote_OmittedWarrantyAssessment_IsRejected()
    {
        var repo = new FakeRepository();
        repo.AddProof(20);
        var request = System.Text.Json.JsonSerializer.Deserialize<SubmitQuoteRequest>(
            """
            {"DiagnosticFindings":"Damaged connector","WarrantyRejectionReason":"Physical damage",
             "Items":[{"ItemType":0,"Description":"Connector","Quantity":1,"UnitPrice":500}]}
            """)!;
        Assert.IsNull(request.IsWarrantyValid);

        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() =>
            new RepairWorkflowService(repo).SubmitQuoteAsync(101, 20, request, 300m, Ct));
        Assert.AreEqual(WorkflowError.Invalid, error.Error);
        Assert.AreEqual(0, repo.SaveCount);
    }

    [TestMethod]
    public async Task Quote_ExplicitValidWarranty_DoesNotRequireRejectionProof()
    {
        var repo = new FakeRepository();
        var request = new SubmitQuoteRequest("Covered repair", true, null,
            new List<QuoteLineRequest> { new(1, "Labour", 1, 0m) });

        var result = await new RepairWorkflowService(repo).SubmitQuoteAsync(101, 20, request, 300m, Ct);
        Assert.IsTrue(result.IsWarrantyValid);
        Assert.AreEqual(0m, result.EstimatedTotalCost);
        Assert.AreEqual(0m, result.InspectionFee);
        Assert.AreEqual(1, repo.SaveCount);
    }

    [TestMethod]
    public async Task Quote_ExplicitInvalidWarranty_StillRequiresProofAndFee()
    {
        var repo = new FakeRepository();
        repo.AddProof(20);
        var request = new SubmitQuoteRequest("Damaged connector", false, "Physical damage",
            new List<QuoteLineRequest> { new(0, "Connector", 1, 500m) });
        var result = await new RepairWorkflowService(repo).SubmitQuoteAsync(101, 20, request, 300m, Ct);
        Assert.IsFalse(result.IsWarrantyValid);
        Assert.AreEqual(300m, result.InspectionFee);
        Assert.AreEqual(500m, result.EstimatedTotalCost);
        Assert.AreEqual(1, repo.SaveCount);
    }

    [TestMethod]
    public async Task Quote_StandardLaborRateAndInspectionFeeAreCaptured()
    {
        var repo = new FakeRepository();
        repo.AddProof(20);
        var request = new SubmitQuoteRequest("Damaged connector", false, "Physical damage",
            new List<QuoteLineRequest> { new(1, "Labour", 2, 450m) }, 350m);
        var result = await new RepairWorkflowService(repo).SubmitQuoteAsync(101, 20, request, 350m, Ct, 450m);
        Assert.AreEqual(350m, result.InspectionFee);
        Assert.AreEqual(900m, result.EstimatedTotalCost);
    }

    [TestMethod]
    public async Task Quote_StaleLaborRateRejected()
    {
        var repo = new FakeRepository();
        repo.AddProof(20);
        var request = new SubmitQuoteRequest("Damaged connector", false, "Physical damage",
            new List<QuoteLineRequest> { new(1, "Labour", 1, 400m) });
        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() =>
            new RepairWorkflowService(repo).SubmitQuoteAsync(101, 20, request, 350m, Ct, 450m));
        Assert.AreEqual(WorkflowError.Conflict, error.Error);
        Assert.AreEqual(0, repo.SaveCount);
    }

    [TestMethod]
    public async Task Quote_StaleInspectionFeeRejected()
    {
        var repo = new FakeRepository();
        repo.AddProof(20);
        var request = new SubmitQuoteRequest("Damaged connector", false, "Physical damage",
            new List<QuoteLineRequest> { new(0, "Connector", 1, 500m) }, 300m);
        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() =>
            new RepairWorkflowService(repo).SubmitQuoteAsync(101, 20, request, 350m, Ct, 450m));
        Assert.AreEqual(WorkflowError.Conflict, error.Error);
        Assert.AreEqual(0, repo.SaveCount);
    }

    [TestMethod]
    public async Task Quote_NoWarrantyClaimNeedsNoAssessmentOrProof()
    {
        var repo = new FakeRepository();
        repo.Ticket.ClaimedWarranty = false;
        var request = new SubmitQuoteRequest("Damaged connector", null, null,
            new List<QuoteLineRequest> { new(0, "Connector", 1, 500m) });

        var quote = await new RepairWorkflowService(repo).SubmitQuoteAsync(101, 20, request, 300m, Ct);

        Assert.IsFalse(quote.IsWarrantyValid);
        Assert.IsNull(quote.WarrantyRejectionReason);
        Assert.AreEqual(300m, quote.InspectionFee);
        Assert.AreEqual(ComplaintStatus.QuotePending, repo.Ticket.Status);
    }

    [TestMethod]
    public async Task Quote_NoWarrantyClaimCannotBeApprovedOrRejected()
    {
        var repo = new FakeRepository();
        repo.Ticket.ClaimedWarranty = false;
        var service = new RepairWorkflowService(repo);
        var request = new SubmitQuoteRequest("Damaged connector", true, null,
            new List<QuoteLineRequest> { new(0, "Connector", 1, 0m) });

        foreach (var invalid in new[] { request, request with
            { IsWarrantyValid = false, WarrantyRejectionReason = "No receipt" } })
        {
            var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() =>
                service.SubmitQuoteAsync(101, 20, invalid, 300m, Ct));
            Assert.AreEqual(WorkflowError.Invalid, error.Error);
        }

        Assert.AreEqual(0, repo.SaveCount);
    }

    [TestMethod]
    public async Task Upload_NoWarrantyClaimCannotHaveRejectionProof()
    {
        var repo = new FakeRepository();
        repo.Ticket.ClaimedWarranty = false;
        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() =>
            new RepairWorkflowService(repo).PrepareAttachmentAsync(101, 20,
                (int)AttachmentPurpose.WarrantyRejectionProof, "proof.png", "image/png", 100, Ct));
        Assert.AreEqual(WorkflowError.Conflict, error.Error);
    }

    [TestMethod]
    public async Task Upload_EnforcesSharedFiveMegabyteLimit()
    {
        var repo = new FakeRepository();
        var service = new RepairWorkflowService(repo);

        var accepted = await service.PrepareAttachmentAsync(
            101, 20, (int)AttachmentPurpose.RepairProgressProof,
            "valid.png", "image/png", UploadLimits.MaxFileBytes, Ct);
        Assert.AreEqual(UploadLimits.MaxFileBytes, accepted.FileSizeBytes);

        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() =>
            service.PrepareAttachmentAsync(101, 20,
                (int)AttachmentPurpose.RepairProgressProof,
                "too-large.png", "image/png", UploadLimits.MaxFileBytes + 1, Ct));

        Assert.AreEqual(WorkflowError.Invalid, error.Error);
    }

    [TestMethod]
    public async Task Upload_SaveRejectsImageAboveSharedFiveMegabyteLimit()
    {
        var repo = new FakeRepository();
        var attachment = new Attachment
        {
            ComplaintId = 101,
            UploadedByUserId = 20,
            Purpose = AttachmentPurpose.RepairProgressProof,
            FilePath = "oversized.png",
            ContentType = "image/png",
            FileSizeBytes = UploadLimits.MaxFileBytes + 1,
            ImageData = new byte[(int)UploadLimits.MaxFileBytes + 1]
        };

        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() =>
            new RepairWorkflowService(repo).SaveAttachmentAsync(attachment, Ct));

        Assert.AreEqual(WorkflowError.Invalid, error.Error);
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
            Status = ComplaintStatus.InDiagnosis, TicketNumber = "TKT-101", ClaimedWarranty = true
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
        public Task<Complaint?> GetComplaintAsync(int complaintId, CancellationToken ct, bool track = true) =>
            Task.FromResult<Complaint?>(complaintId == Ticket.ComplaintId ? Ticket : null);
        public Task<Quote?> GetQuoteAsync(int complaintId, CancellationToken ct) => Task.FromResult(SavedQuote);
        public Task<IReadOnlyList<Attachment>> GetAttachmentsAsync(int complaintId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Attachment>>(Attachments);
        public Task<Attachment?> GetAttachmentAsync(int complaintId, int attachmentId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task ExecuteAttachmentWriteAsync(Func<Task> operation, CancellationToken ct) => operation();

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
