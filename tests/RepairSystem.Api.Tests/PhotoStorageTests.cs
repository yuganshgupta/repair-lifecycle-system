using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using RepairSystem.Api.Controllers;
using RepairSystem.Application.Contracts.RepairWorkflow;
using RepairSystem.Application.Interfaces.RepairWorkflow;
using RepairSystem.Application.Services.RepairWorkflow;
using RepairSystem.Domain.Constants;
using RepairSystem.Domain.Entities;
using RepairSystem.Domain.Enums;
using RepairSystem.Infrastructure.Data;

namespace RepairSystem.Api.Tests;

[TestClass]
public sealed class PhotoStorageTests
{
    // Known-good PNG fixture for full decoding.
    private static byte[] Png() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAFklEQVR4nGOUS9nHwMDAxMDAwMDAAAAOigFEJGMdqgAAAABJRU5ErkJggg==");

    [TestMethod]
    public async Task Upload_SavesExactBytesAndMetadataWithoutCreatingFile()
    {
        var repository = new EvidenceRepository();
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var controller = CreateController(repository, root);
        var bytes = Png();
        using var input = new MemoryStream(bytes);
        var result = await controller.UploadAttachment(10, 0,
            new FormFile(input, 0, bytes.Length, "file", "evidence.png"), default);

        Assert.AreEqual(201, ((ObjectResult)result).StatusCode.GetValueOrDefault());
        var attachment = repository.Saved!;
        CollectionAssert.AreEqual(bytes, attachment.ImageData!);
        Assert.AreEqual((long)bytes.Length, attachment.FileSizeBytes);
        Assert.AreEqual("image/png", attachment.ContentType);
        Assert.AreEqual((int?)2, attachment.ImageWidth);
        Assert.AreEqual((int?)2, attachment.ImageHeight);
        Assert.AreEqual("TopLeft", attachment.ImageOrientation);
        CollectionAssert.AreEqual(SHA256.HashData(bytes), attachment.Sha256Checksum!);
        Assert.AreEqual(10, attachment.ComplaintId);
        Assert.AreEqual(7, attachment.UploadedByUserId);
        Assert.IsFalse(Directory.Exists(root));
    }

    [TestMethod]
    public async Task Upload_RejectsUnsupportedSignature()
    {
        var repository = new EvidenceRepository();
        var controller = CreateController(repository, Path.GetTempPath());
        var bytes = new byte[16];
        using var input = new MemoryStream(bytes);
        var result = await controller.UploadAttachment(10, 0,
            new FormFile(input, 0, bytes.Length, "file", "fake.png"), default);
        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        Assert.IsNull(repository.Saved);
    }

    [TestMethod]
    public async Task Upload_RejectsSignatureOnlyPng()
    {
        var bytes = Png()[..8];
        await AssertRejectedImageAsync(bytes);
    }

    [TestMethod]
    public async Task Upload_RejectsTruncatedPng()
    {
        await AssertRejectedImageAsync(Png()[..^12]);
    }

    [TestMethod]
    public async Task Upload_RejectsPngWithInvalidCompressedData()
    {
        var bytes = Png();
        // Keep signature and IEND, destroy the IDAT zlib header.
        var idat = bytes.AsSpan().IndexOf(new byte[] { 73, 68, 65, 84 });
        bytes[idat + 4] = 0;
        bytes[idat + 5] = 0;
        await AssertRejectedImageAsync(bytes);
    }

    [TestMethod]
    public async Task Upload_RejectsExcessiveDimensions()
    {
        await AssertRejectedImageAsync(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAIAEAAAABCAIAAAAW69wJAAAAL0lEQVR4nO3BMQEAAADCoPVPbQlPoAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAgIcBYAQAAbvwGlEAAAAASUVORK5CYII="));
    }

    [TestMethod]
    public async Task Upload_RejectsAnimatedPng()
    {
        await AssertRejectedImageAsync(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAACGFjVEwAAAACAAAAAPONk3AAAAAaZmNUTAAAAAAAAAACAAAAAgAAAAAAAAAAAAEACgAA6FTcAAAAABZJREFUeJxj/M/AwMDAwMTAwMDAwAAADR0BA2rCm+kAAAAaZmNUTAAAAAEAAAACAAAAAgAAAAAAAAAAAAEACgAAcyc21AAAABpmZEFUAAAAAnicY2Rg+M/AwMDEwMDAwMAAAAsfAQM5oA0PAAAAAElFTkSuQmCC"));
    }

    [TestMethod]
    public async Task Upload_RejectsTrailingData()
    {
        await AssertRejectedImageAsync(Png().Concat(new byte[] { 1, 2, 3 }).ToArray());
    }

    [TestMethod]
    public async Task Upload_AcceptsRealJpeg()
    {
        var repository = new EvidenceRepository();
        var controller = CreateController(repository, Path.GetTempPath());
        var bytes = Convert.FromBase64String("/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/2wBDAQkJCQwLDBgNDRgyIRwhMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjL/wAARCAACAAIDASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwDmKKKK+zPmj//Z");
        using var input = new MemoryStream(bytes);
        var result = await controller.UploadAttachment(10, 0,
            new FormFile(input, 0, bytes.Length, "file", "evidence.jpg"), default);
        Assert.AreEqual(201, ((ObjectResult)result).StatusCode.GetValueOrDefault());
        Assert.AreEqual("image/jpeg", repository.Saved!.ContentType);
        CollectionAssert.AreEqual(bytes, repository.Saved.ImageData!);
    }

    [TestMethod]
    public async Task Upload_RejectsFilesAboveFiveMegabytesBeforeReadingContent()
    {
        var repository = new EvidenceRepository();
        var controller = CreateController(repository, Path.GetTempPath());
        using var input = new MemoryStream(new byte[8]);
        var oversized = new FormFile(input, 0, UploadLimits.MaxFileBytes + 1,
            "file", "oversized.png");

        var result = await controller.UploadAttachment(10, 0, oversized, default);

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        Assert.IsNull(repository.Saved);
    }

    [TestMethod]
    public void Upload_UsesSharedMultipartRequestLimit()
    {
        var method = typeof(RepairWorkflowController)
            .GetMethod(nameof(RepairWorkflowController.UploadAttachment))!;
        var requestLimit = method.GetCustomAttributes(typeof(RequestSizeLimitAttribute), true)
            .Cast<RequestSizeLimitAttribute>().Single();
        var formLimit = method.GetCustomAttributes(typeof(RequestFormLimitsAttribute), true)
            .Cast<RequestFormLimitsAttribute>().Single();

        var requestLimitBytes = ((Microsoft.AspNetCore.Http.Metadata.IRequestSizeLimitMetadata)requestLimit)
            .MaxRequestBodySize.GetValueOrDefault();

        Assert.AreEqual(UploadLimits.MaxMultipartRequestBytes, requestLimitBytes);
        Assert.AreEqual(UploadLimits.MaxMultipartRequestBytes, formLimit.MultipartBodyLengthLimit);
        Assert.AreEqual(5_000_000L, requestLimitBytes - UploadLimits.MultipartOverheadBytes);
    }
    private static async Task AssertRejectedImageAsync(byte[] bytes)
    {
        var repository = new EvidenceRepository();
        var controller = CreateController(repository, Path.GetTempPath());
        using var input = new MemoryStream(bytes);
        var result = await controller.UploadAttachment(10, 0,
            new FormFile(input, 0, bytes.Length, "file", "evidence.png"), default);
        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        Assert.IsNull(repository.Saved);
    }

    [TestMethod]
    public async Task Upload_RejectsOtherCustomersComplaint()
    {
        var repository = new EvidenceRepository();
        repository.Complaint.CustomerId = 8;
        var controller = CreateController(repository, Path.GetTempPath());
        var bytes = Png();
        using var input = new MemoryStream(bytes);
        var ex = await Assert.ThrowsExactlyAsync<WorkflowException>(() =>
            controller.UploadAttachment(10, 0,
                new FormFile(input, 0, bytes.Length, "file", "evidence.png"), default));
        Assert.AreEqual(WorkflowError.NotFound, ex.Error);
        Assert.IsNull(repository.Saved);
    }

    [TestMethod]
    public async Task Download_ReturnsExactDatabaseBytesAndDoesNotListAttachments()
    {
        var repository = new EvidenceRepository { Saved = NewAttachment(Png()) };
        var controller = CreateController(repository, Path.GetTempPath());
        var result = (FileContentResult)await controller.DownloadAttachment(10, 50, default);
        CollectionAssert.AreEqual(repository.Saved!.ImageData!, result.FileContents);
        Assert.AreEqual("image/png", result.ContentType);
        Assert.AreEqual("no-store", controller.Response.Headers.CacheControl.ToString());
        Assert.AreEqual("nosniff", controller.Response.Headers["X-Content-Type-Options"].ToString());
        Assert.AreEqual(1, repository.SingleReads);
        Assert.AreEqual(0, repository.ListReads);
    }

    [TestMethod]
    public async Task Save_RechecksOwnershipAfterPreparingUpload()
    {
        var repository = new EvidenceRepository();
        var service = new RepairWorkflowService(repository);
        var bytes = Png();
        var attachment = await service.PrepareAttachmentAsync(
            10, 7, (int)AttachmentPurpose.CustomerIssueProof, "proof.png", "image/png", bytes.Length, default);
        attachment.ImageData = bytes;
        repository.Complaint.CustomerId = 8;

        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() =>
            service.SaveAttachmentAsync(attachment, default));

        Assert.AreEqual(WorkflowError.NotFound, error.Error);
        Assert.IsNull(repository.Saved);
    }

    [TestMethod]
    public async Task Workflow_RejectsUnrelatedCustomerBeforeListingMetadata()
    {
        var repository = new EvidenceRepository();
        repository.Complaint.CustomerId = 8;

        var error = await Assert.ThrowsExactlyAsync<WorkflowException>(() =>
            new RepairWorkflowService(repository).GetAsync(10, 7, 300m, default));

        Assert.AreEqual(WorkflowError.NotFound, error.Error);
        Assert.AreEqual(0, repository.ListReads);
    }

    [TestMethod]
    public async Task Download_RejectsModifiedBytesEvenWhenLengthMatches()
    {
        var bytes = Png();
        var repository = new EvidenceRepository { Saved = NewAttachment(bytes) };
        repository.Saved.Sha256Checksum = SHA256.HashData(bytes);
        bytes[20] ^= 1;
        var controller = CreateController(repository, Path.GetTempPath());

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            controller.DownloadAttachment(10, 50, default));
    }

    [TestMethod]
    public async Task Download_RejectsUnrelatedCustomerBeforeReadingBytes()
    {
        var repository = new EvidenceRepository { Saved = NewAttachment(Png()) };
        repository.Complaint.CustomerId = 8;
        var controller = CreateController(repository, Path.GetTempPath());
        var ex = await Assert.ThrowsExactlyAsync<WorkflowException>(() =>
            controller.DownloadAttachment(10, 50, default));
        Assert.AreEqual(WorkflowError.NotFound, ex.Error);
        Assert.AreEqual(0, repository.SingleReads);
    }

    [TestMethod]
    public async Task Download_RejectsAttachmentFromDifferentComplaint()
    {
        var repository = new EvidenceRepository { Saved = NewAttachment(Png()) };
        repository.Saved!.ComplaintId = 11;
        var controller = CreateController(repository, Path.GetTempPath());
        var ex = await Assert.ThrowsExactlyAsync<WorkflowException>(() =>
            controller.DownloadAttachment(10, 50, default));
        Assert.AreEqual(WorkflowError.NotFound, ex.Error);
    }

    [TestMethod]
    public async Task Download_LegacyFileRemainsAccessible()
    {
        var repository = new EvidenceRepository { Saved = NewAttachment(null) };
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, "App_Data", "attachments");
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, repository.Saved!.FilePath);
            await File.WriteAllBytesAsync(path, Png());
            var controller = CreateController(repository, root);
            var result = (PhysicalFileResult)await controller.DownloadAttachment(10, 50, default);
            Assert.AreEqual(path, result.FileName);
            Assert.AreEqual("image/png", result.ContentType);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task Save_RejectsMismatchedBinaryLength()
    {
        var repository = new EvidenceRepository();
        var attachment = NewAttachment(Png());
        attachment.FileSizeBytes++;
        try
        {
            await new RepairWorkflowService(repository).SaveAttachmentAsync(attachment, default);
            Assert.Fail("Expected invalid image data to be rejected.");
        }
        catch (RepairSystem.Application.Contracts.RepairWorkflow.WorkflowException ex)
        {
            Assert.AreEqual(RepairSystem.Application.Contracts.RepairWorkflow.WorkflowError.Invalid, ex.Error);
        }
        Assert.IsNull(repository.Saved);
    }

    [TestMethod]
    public void Model_MapsNullableBinaryColumnAndRegistersMigration()
    {
        using var context = new RepairDbContext(new DbContextOptionsBuilder<RepairDbContext>()
            .UseSqlServer("Server=localhost;Database=UnusedPhotoModelTest;Integrated Security=True;TrustServerCertificate=True")
            .Options);
        var property = context.Model.FindEntityType(typeof(Attachment))!.FindProperty(nameof(Attachment.ImageData))!;
        Assert.AreEqual("varbinary(max)", property.GetColumnType());
        Assert.IsTrue(property.IsNullable);
        CollectionAssert.Contains(context.Database.GetMigrations().ToArray(), "20261202040000_AddAttachmentImageData");
    }

    private static Attachment NewAttachment(byte[]? bytes) => new()
    {
        AttachmentId = 50, ComplaintId = 10, UploadedByUserId = 7,
        Purpose = AttachmentPurpose.CustomerIssueProof, ImageData = bytes,
        FilePath = Guid.NewGuid().ToString("N") + ".png", ContentType = "image/png",
        FileSizeBytes = Png().Length
    };

    private static RepairWorkflowController CreateController(EvidenceRepository repository, string root)
    {
        var controller = new RepairWorkflowController(new RepairWorkflowService(repository),
            new TestEnvironment { ContentRootPath = root });
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    new[] { new Claim(ClaimTypes.NameIdentifier, "7") }, "test"))
            }
        };
        return controller;
    }

    private sealed class EvidenceRepository : IRepairWorkflowRepository
    {
        public Complaint Complaint { get; } = new() { ComplaintId = 10, CustomerId = 7, Status = ComplaintStatus.Submitted };
        public Attachment? Saved { get; set; }
        public int SingleReads { get; private set; }
        public int ListReads { get; private set; }
        public Task<User?> GetUserAsync(int userId, CancellationToken ct) =>
            Task.FromResult<User?>(new User { UserId = userId, IsActive = true, Role = UserRole.Customer });
        public Task<Complaint?> GetComplaintAsync(int complaintId, CancellationToken ct, bool track = true) =>
            Task.FromResult<Complaint?>(complaintId == Complaint.ComplaintId ? Complaint : null);
        public Task<Quote?> GetQuoteAsync(int complaintId, CancellationToken ct) => Task.FromResult<Quote?>(null);
        public Task<IReadOnlyList<Attachment>> GetAttachmentsAsync(int complaintId, CancellationToken ct)
        {
            ListReads++;
            return Task.FromResult<IReadOnlyList<Attachment>>(Array.Empty<Attachment>());
        }
        public Task<Attachment?> GetAttachmentAsync(int complaintId, int attachmentId, CancellationToken ct)
        {
            SingleReads++;
            return Task.FromResult(Saved is not null && Saved.ComplaintId == complaintId &&
                Saved.AttachmentId == attachmentId ? Saved : null);
        }
        public Task SaveQuoteChangeAsync(Quote quote, bool isNew, ComplaintStatusHistory history,
            BusinessActivityEvent activity, CancellationToken ct) => throw new NotSupportedException();
        public Task ExecuteAttachmentWriteAsync(Func<Task> operation, CancellationToken ct) => operation();

        public Task AddAttachmentAsync(Attachment attachment, CancellationToken ct)
        {
            attachment.AttachmentId = 50;
            Saved = attachment;
            return Task.CompletedTask;
        }
    }

    private sealed class TestEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Tests";
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = string.Empty;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
