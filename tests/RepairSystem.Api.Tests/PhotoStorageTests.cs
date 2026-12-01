using System.Security.Claims;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using RepairSystem.Api.Controllers;
using RepairSystem.Application.Interfaces.RepairWorkflow;
using RepairSystem.Application.Services.RepairWorkflow;
using RepairSystem.Domain.Entities;
using RepairSystem.Domain.Enums;
using RepairSystem.Infrastructure.Data;

namespace RepairSystem.Api.Tests;

[TestClass]
public sealed class PhotoStorageTests
{
    // A real tiny PNG. Uploads still use signature validation, not full decoding.
    private static byte[] Png() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/Z1sAAAAASUVORK5CYII=");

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
    public async Task Upload_RejectsOtherCustomersComplaint()
    {
        var repository = new EvidenceRepository();
        repository.Complaint.CustomerId = 8;
        var controller = CreateController(repository, Path.GetTempPath());
        var bytes = Png();
        using var input = new MemoryStream(bytes);
        var result = await controller.UploadAttachment(10, 0,
            new FormFile(input, 0, bytes.Length, "file", "evidence.png"), default);
        Assert.IsInstanceOfType<NotFoundObjectResult>(result);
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
    public async Task Download_RejectsUnrelatedCustomerBeforeReadingBytes()
    {
        var repository = new EvidenceRepository { Saved = NewAttachment(Png()) };
        repository.Complaint.CustomerId = 8;
        var controller = CreateController(repository, Path.GetTempPath());
        var result = await controller.DownloadAttachment(10, 50, default);
        Assert.IsInstanceOfType<NotFoundObjectResult>(result);
        Assert.AreEqual(0, repository.SingleReads);
    }

    [TestMethod]
    public async Task Download_RejectsAttachmentFromDifferentComplaint()
    {
        var repository = new EvidenceRepository { Saved = NewAttachment(Png()) };
        repository.Saved!.ComplaintId = 11;
        var controller = CreateController(repository, Path.GetTempPath());
        Assert.IsInstanceOfType<NotFoundObjectResult>(
            await controller.DownloadAttachment(10, 50, default));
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
            new ConfigurationBuilder().Build(), new TestEnvironment { ContentRootPath = root });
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
        public Task<Complaint?> GetComplaintAsync(int complaintId, CancellationToken ct) =>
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
