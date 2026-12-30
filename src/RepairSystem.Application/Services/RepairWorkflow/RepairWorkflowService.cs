using System.Security.Cryptography;

using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Application.Interfaces.RepairWorkflow;
using RepairSystem.Domain.Constants;
using RepairSystem.Domain.Entities;
using RepairSystem.Domain.Enums;

namespace RepairSystem.Application.Services.RepairWorkflow;

public sealed class RepairWorkflowService
{

    private readonly IRepairWorkflowRepository _repository;

    public RepairWorkflowService(
        IRepairWorkflowRepository repository)
    {
        _repository = repository;
    }

    public async Task<RepairWorkflowDto> GetAsync(
        int complaintId,
        int userId,
        decimal inspectionFee,
        CancellationToken ct,
        decimal? configuredLaborRate = null)
    {
        var (_, complaint) = await GetContextAsync(
            complaintId, userId, ct);

        var quote = await _repository.GetQuoteAsync(
            complaintId, ct);

        var attachments = await _repository
            .GetAttachmentsAsync(complaintId, ct);

        return new RepairWorkflowDto(
            complaintId,
            complaint.TicketNumber,
            complaint.Status.ToString(),
            inspectionFee,
            quote is null ? null : MapQuote(quote),
            attachments.Select(MapEvidence).ToList(), configuredLaborRate, complaint.ClaimedWarranty);
    }

    public async Task<QuoteDto> SubmitQuoteAsync(
        int complaintId,
        int userId,
        SubmitQuoteRequest request,
        decimal configuredInspectionFee,
        CancellationToken ct,
        decimal? configuredLaborRate = null)
    {
        var (actor, complaint) = await GetContextAsync(
            complaintId, userId, ct);

        RequireRole(actor, UserRole.Technician);

        if (complaint.Status != ComplaintStatus.InDiagnosis)
        {
            throw new WorkflowException(
                WorkflowError.Conflict,
                "A quotation can only be submitted during diagnosis.");
        }

        if (await _repository.GetQuoteAsync(complaintId, ct)
            is not null)
        {
            throw new WorkflowException(
                WorkflowError.Conflict,
                "This complaint already has a quotation.");
        }

        if (complaint.ClaimedWarranty && request.IsWarrantyValid is null)
        {
            throw new WorkflowException(WorkflowError.Invalid,
                "An explicit warranty assessment is required.");
        }

        if (!complaint.ClaimedWarranty &&
            (request.IsWarrantyValid == true || !string.IsNullOrWhiteSpace(request.WarrantyRejectionReason)))
        {
            throw new WorkflowException(WorkflowError.Invalid,
                "This complaint has no warranty claim to approve or reject.");
        }

        var isWarrantyValid = request.IsWarrantyValid == true;

        if (request.Items is null ||
            request.Items.Count is < 1 or > 100 ||
            request.Items.Any(x => x is null))
        {
            throw new WorkflowException(
                WorkflowError.Invalid,
                "Provide between 1 and 100 valid quotation items.");
        }

        if (!isWarrantyValid && request.ExpectedInspectionFee is decimal expected && expected != configuredInspectionFee)
            throw new WorkflowException(WorkflowError.Conflict, "Inspection fee changed. Refresh repair details before submitting.");

        if (!isWarrantyValid && configuredLaborRate is decimal rate &&
            request.Items.Any(x => x.ItemType == (int)QuoteItemType.Labor && x.UnitPrice != rate))
        {
            throw new WorkflowException(WorkflowError.Conflict,
                "Labour rates have changed or do not match the standard rate. Refresh repair details and update labour prices.");
        }

        if (complaint.ClaimedWarranty && !isWarrantyValid)
        {
            var attachments = await _repository
                .GetAttachmentsAsync(complaintId, ct);

            // Evidence belongs to the complaint, not its current assignee.
            // Upload authorization already restricts this purpose to the
            // assigned technician during diagnosis. Keep original authorship.
            var hasProof = attachments.Any(x =>
                x.ComplaintId == complaintId &&
                x.Purpose == AttachmentPurpose.WarrantyRejectionProof);

            if (!hasProof)
            {
                throw new WorkflowException(
                    WorkflowError.Invalid,
                    "Upload warranty rejection evidence before submitting.");
            }

            if (string.IsNullOrWhiteSpace(request.WarrantyRejectionReason))
            {
                throw new WorkflowException(WorkflowError.Invalid,
                    "Enter a reason for rejecting the warranty claim.");
            }
        }

        if (!isWarrantyValid && configuredInspectionFee <= 0m)
        {
            throw new WorkflowException(WorkflowError.Conflict,
                "An inspection fee must be configured first.");
        }

        var quote = Quote.Create(
            complaintId,
            userId,
            isWarrantyValid,
            request.WarrantyRejectionReason,
            isWarrantyValid
                ? 0m
                : configuredInspectionFee,
            request.DiagnosticFindings,
            request.Items.Select(x => (
                (QuoteItemType)x.ItemType,
                x.Description,
                x.Quantity,
                x.UnitPrice)),
            claimedWarranty: complaint.ClaimedWarranty);

        var history = ChangeStatus(
            complaint,
            actor.UserId,
            ComplaintStatus.QuotePending);

        var activity = CreateActivity(
            complaint,
            actor,
            BusinessActivityType.QuotationSubmitted,
            "Quotation submitted");

        await _repository.SaveQuoteChangeAsync(
            quote,
            true,
            history,
            activity,
            ct);

        return MapQuote(quote);
    }

    public async Task<QuoteDto> DecideQuoteAsync(
        int complaintId,
        int userId,
        QuoteDecisionRequest request,
        CancellationToken ct)
    {
        var (actor, complaint) = await GetContextAsync(
            complaintId, userId, ct);

        RequireRole(actor, UserRole.Customer);

        if (request.Accept is null)
        {
            throw new WorkflowException(
                WorkflowError.Invalid,
                "An explicit acceptance or rejection is required.");
        }

        if (complaint.Status != ComplaintStatus.QuotePending)
        {
            throw new WorkflowException(
                WorkflowError.Conflict,
                "This complaint is not awaiting a quotation decision.");
        }

        var quote = await _repository.GetQuoteAsync(
            complaintId, ct);

        if (quote is null)
        {
            throw new WorkflowException(
                WorkflowError.NotFound,
                "Quotation not found.");
        }

        if (quote.CustomerDecision != QuoteDecision.Pending)
        {
            throw new WorkflowException(
                WorkflowError.Conflict,
                "A decision has already been recorded.");
        }

        var accepted = request.Accept.Value;

        quote.RecordDecision(
            accepted
                ? QuoteDecision.Accepted
                : QuoteDecision.Rejected,
            request.Reason);

        var history = ChangeStatus(
            complaint,
            userId,
            accepted
                ? ComplaintStatus.Approved
                : ComplaintStatus.Cancelled);

        var activity = CreateActivity(
            complaint,
            actor,
            accepted
                ? BusinessActivityType.QuotationAccepted
                : BusinessActivityType.QuotationRejected,
            accepted
                ? "Quotation accepted"
                : "Quotation rejected");

        await _repository.SaveQuoteChangeAsync(
            quote,
            false,
            history,
            activity,
            ct);

        return MapQuote(quote);
    }

    public async Task<Attachment> PrepareAttachmentAsync(
        int complaintId,
        int userId,
        int purpose,
        string fileKey,
        string contentType,
        long size,
        CancellationToken ct)
    {
        var (actor, complaint) = await GetContextAsync(
            complaintId, userId, ct, trackComplaint: false);

        if (!Enum.IsDefined((AttachmentPurpose)purpose))
        {
            throw new WorkflowException(
                WorkflowError.Invalid,
                "Invalid attachment purpose.");
        }

        if (size <= 0 || size > UploadLimits.MaxFileBytes)
        {
            throw new WorkflowException(
                WorkflowError.Invalid,
                "The file must be no larger than 5 MB (5,000,000 bytes).");
        }

        if (contentType is not ("image/jpeg" or "image/png"))
        {
            throw new WorkflowException(
                WorkflowError.Invalid,
                "Only JPEG and PNG images are supported.");
        }

        var attachmentPurpose = (AttachmentPurpose)purpose;

        RequireAttachmentPurpose(actor, complaint, attachmentPurpose);

        return new Attachment
        {
            ComplaintId = complaintId,
            UploadedByUserId = userId,
            Purpose = attachmentPurpose,
            FilePath = fileKey,
            FileSizeBytes = size,
            ContentType = contentType,
            UploadedAt = DateTime.UtcNow
        };
    }

    private static void RequireAttachmentPurpose(User actor, Complaint complaint, AttachmentPurpose attachmentPurpose)
    {
        var allowed = attachmentPurpose switch
        {
            AttachmentPurpose.CustomerIssueProof =>
                actor.Role == UserRole.Customer &&
                complaint.Status is
                    ComplaintStatus.Submitted or
                    ComplaintStatus.Assigned or
                    ComplaintStatus.InDiagnosis,

            AttachmentPurpose.WarrantyRejectionProof =>
                actor.Role == UserRole.Technician && complaint.ClaimedWarranty &&
                complaint.Status == ComplaintStatus.InDiagnosis,

            AttachmentPurpose.RepairProgressProof =>
                actor.Role == UserRole.Technician &&
                complaint.Status is
                    ComplaintStatus.InDiagnosis or
                    ComplaintStatus.Approved or
                    ComplaintStatus.InRepair or
                    ComplaintStatus.Completed,

            _ => false
        };

        if (!allowed)
        {
            throw new WorkflowException(
                WorkflowError.Conflict,
                "This attachment type is not allowed at the current stage.");
        }
    }

    public async Task<EvidenceDto> SaveAttachmentAsync(
        Attachment attachment,
        CancellationToken ct)
    {
        if (attachment.ImageData is null ||
            attachment.ImageData.LongLength != attachment.FileSizeBytes ||
            attachment.FileSizeBytes <= 0 || attachment.FileSizeBytes > UploadLimits.MaxFileBytes)
        {
            throw new WorkflowException(WorkflowError.Invalid,
                "Image data does not match the declared file size or exceeds the 5 MB upload limit.");
        }

        attachment.Sha256Checksum = SHA256.HashData(attachment.ImageData);

        // Decoding takes place outside the transaction. Recheck current access
        // and stage immediately before writing to cover reassignment during upload.
        await _repository.ExecuteAttachmentWriteAsync(async () =>
        {
            var (actor, complaint) = await GetContextAsync(attachment.ComplaintId,
                attachment.UploadedByUserId, ct, trackComplaint: false);
            RequireAttachmentPurpose(actor, complaint, attachment.Purpose);
            await _repository.AddAttachmentAsync(attachment, ct);
        }, ct);

        return MapEvidence(attachment);
    }

    public async Task<Attachment> GetAttachmentAsync(
        int complaintId,
        int attachmentId,
        int userId,
        CancellationToken ct)
    {
        await GetContextAsync(complaintId, userId, ct);

        var attachment = await _repository.GetAttachmentAsync(complaintId, attachmentId, ct)
            ?? throw new WorkflowException(
                WorkflowError.NotFound,
                "Attachment not found.");

        if (attachment.Sha256Checksum is { } checksum &&
            (attachment.ImageData is not { } bytes || !checksum.AsSpan().SequenceEqual(SHA256.HashData(bytes))))
        {
            throw new InvalidDataException($"Stored photograph {attachmentId} failed its integrity check.");
        }

        return attachment;
    }

    private async Task<(User Actor, Complaint Complaint)>
        GetContextAsync(
            int complaintId,
            int userId,
            CancellationToken ct,
            bool trackComplaint = true)
    {
        var actor = await _repository.GetUserAsync(userId, ct);

        if (actor is null || !actor.IsActive)
        {
            throw new WorkflowException(
                WorkflowError.Forbidden,
                "Your account is not active.");
        }

        var complaint = await _repository.GetComplaintAsync(
            complaintId, ct, trackComplaint);

        if (complaint is null)
        {
            throw new WorkflowException(
                WorkflowError.NotFound,
                "Complaint not found.");
        }

        var allowed = actor.Role switch
        {
            UserRole.Admin => true,

            UserRole.Customer =>
                complaint.CustomerId == userId,

            UserRole.Technician =>
                complaint.AssignedTechnicianId == userId,

            _ => false
        };

        if (!allowed)
        {
            throw new WorkflowException(
                WorkflowError.NotFound,
                "Complaint not found.");
        }

        return (actor, complaint);
    }

    private static void RequireRole(
        User actor, UserRole requiredRole)
    {
        if (actor.Role != requiredRole)
        {
            throw new WorkflowException(
                WorkflowError.Forbidden,
                "You cannot perform this operation.");
        }
    }

    private static ComplaintStatusHistory ChangeStatus(
        Complaint complaint,
        int actorId,
        ComplaintStatus newStatus)
    {
        var previousStatus = complaint.Status;

        complaint.ChangeStatus(newStatus);

        return new ComplaintStatusHistory
        {
            ComplaintId = complaint.ComplaintId,
            PreviousStatus = previousStatus,
            NewStatus = newStatus,
            ChangedByUserId = actorId,
            ChangedAt = complaint.UpdatedAt
        };
    }

    private static BusinessActivityEvent CreateActivity(
        Complaint complaint,
        User actor,
        BusinessActivityType eventType,
        string title)
    {
        var actorName = string.IsNullOrWhiteSpace(actor.FullName)
            ? $"User #{actor.UserId}"
            : actor.FullName.Trim();

        actorName = actorName[..Math.Min(actorName.Length, 120)];

        return BusinessActivityEvent.Create(
            eventType: eventType,
            actorName: actorName,
            actorRole: actor.Role.ToString(),
            title: title,
            description: $"{title} for {complaint.TicketNumber}.",
            actorUserId: actor.UserId,
            customerId: complaint.CustomerId,
            complaintId: complaint.ComplaintId,
            ticketNumber: complaint.TicketNumber);
    }

    private static EvidenceDto MapEvidence(Attachment x)
    {
        return new EvidenceDto(
            x.AttachmentId,
            x.Purpose.ToString(),
            x.FileSizeBytes,
            x.UploadedAt,
            x.ContentType,
            x.ImageWidth,
            x.ImageHeight,
            x.Sha256Checksum is null ? null : Convert.ToHexString(x.Sha256Checksum),
            x.ImageOrientation);
    }

    private static QuoteDto MapQuote(Quote quote)
    {
        return new QuoteDto(
            quote.QuoteId,
            quote.DiagnosticFindings,
            quote.IsWarrantyValid,
            quote.WarrantyRejectionReason,
            quote.InspectionFee,
            quote.InspectionFeeDue,
            quote.EstimatedTotalCost,
            quote.CustomerDecision.ToString(),
            quote.DecisionReason,
            quote.DecisionTimestamp,
            quote.Items.Select(x => new QuoteLineDto(
                x.ItemType.ToString(),
                x.Description,
                x.Quantity,
                x.UnitPrice,
                x.TotalPrice)).ToList());
    }
}
