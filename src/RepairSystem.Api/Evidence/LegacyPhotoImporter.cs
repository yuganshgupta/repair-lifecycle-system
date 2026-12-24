using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using RepairSystem.Infrastructure.Data;

namespace RepairSystem.Api.Evidence;

// Explicit offline maintenance command. Never deletes source photographs.
internal static class LegacyPhotoImporter
{
    public static async Task<int> RunAsync(RepairDbContext db, string directory)
    {
        var legacy = await db.Attachments.AsNoTracking()
            .Where(x => x.ImageData == null)
            .OrderBy(x => x.AttachmentId)
            .Select(x => new { x.AttachmentId, x.FilePath, x.FileSizeBytes, x.ContentType })
            .ToListAsync();

        var imported = 0;
        var failed = 0;
        foreach (var item in legacy)
        {
            try
            {
                var key = item.FilePath;
                if (Path.GetFileName(key) != key ||
                    !Guid.TryParseExact(Path.GetFileNameWithoutExtension(key), "N", out _) ||
                    Path.GetExtension(key) is not (".png" or ".jpg") ||
                    item.FileSizeBytes is < 8 or > 20L * 1024 * 1024)
                    throw new InvalidDataException("Invalid legacy file metadata.");

                var path = Path.Combine(directory, key);
                await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (input.Length != item.FileSizeBytes)
                    throw new InvalidDataException("File length differs from recorded metadata.");

                var bytes = new byte[(int)item.FileSizeBytes];
                await input.ReadExactlyAsync(bytes);
                if (await input.ReadAsync(new byte[1]) != 0 ||
                    PhotoFile.DetectContentType(bytes) != item.ContentType ||
                    Path.GetExtension(key) != (item.ContentType == "image/png" ? ".png" : ".jpg"))
                    throw new InvalidDataException("File signature or length differs from recorded metadata.");

                var metadata = await PhotoFile.InspectAsync(bytes, item.ContentType, CancellationToken.None);
                if (metadata is null)
                    throw new InvalidDataException("Legacy photograph failed image decoding or dimensions validation. Original retained.");

                var checksum = SHA256.HashData(bytes);

                // Update only the intended row, and never overwrite a previously imported BLOB.
                var rows = await db.Attachments.Where(x => x.AttachmentId == item.AttachmentId &&
                    x.ImageData == null && x.FilePath == key && x.FileSizeBytes == item.FileSizeBytes &&
                    x.ContentType == item.ContentType)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.ImageData, bytes)
                        .SetProperty(x => x.ImageWidth, metadata.Width)
                        .SetProperty(x => x.ImageHeight, metadata.Height)
                        .SetProperty(x => x.ImageOrientation, metadata.Orientation)
                        .SetProperty(x => x.Sha256Checksum, checksum));

                if (rows != 1)
                    throw new InvalidDataException("Attachment changed during import. Re-run after checking the database.");

                var stored = await db.Attachments.AsNoTracking()
                    .Where(x => x.AttachmentId == item.AttachmentId)
                    .Select(x => new { x.ImageData, x.Sha256Checksum }).SingleAsync();
                if (stored.ImageData is null || !stored.ImageData.AsSpan().SequenceEqual(bytes) ||
                    !checksum.AsSpan().SequenceEqual(stored.Sha256Checksum))
                    throw new InvalidDataException("Stored bytes could not be verified.");

                imported++;
                Console.WriteLine($"Imported and verified attachment {item.AttachmentId}.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                failed++;
                Console.Error.WriteLine($"Attachment {item.AttachmentId}: {ex.Message}");
            }
        }

        var remaining = await db.Attachments.CountAsync(x => x.ImageData == null);
        Console.WriteLine($"Imported: {imported}; failed: {failed}; legacy rows remaining: {remaining}. Original files retained.");
        return failed == 0 && remaining == 0 ? 0 : 1;
    }
}
