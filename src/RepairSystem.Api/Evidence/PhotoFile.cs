using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;

namespace RepairSystem.Api.Evidence;

internal static class PhotoFile
{
    private const int MaxDimension = 8192;
    private const long MaxPixels = 24_000_000;
    private static readonly SemaphoreSlim DecodeSlots = new(2, 2);

    public static async Task<bool> IsDecodableAsync(byte[] bytes, string contentType, CancellationToken ct)
    {
        if (DetectContentType(bytes) != contentType || !HasEndMarker(bytes, contentType))
            return false;

        await DecodeSlots.WaitAsync(ct);
        try
        {
            var options = new DecoderOptions { SkipMetadata = true, MaxFrames = 2 };
            using var input = new MemoryStream(bytes, writable: false);
            var info = await Image.IdentifyAsync(options, input, ct);
            if (!AllowedSize(info.Width, info.Height))
                return false;

            input.Position = 0;
            using var image = await Image.LoadAsync(options, input, ct);
            return image.Frames.Count == 1 && AllowedSize(image.Width, image.Height);
        }
        catch (Exception ex) when (ex is InvalidImageContentException or
            UnknownImageFormatException or NotSupportedException or InvalidDataException or
            ArgumentException or EndOfStreamException)
        {
            return false;
        }
        finally
        {
            DecodeSlots.Release();
        }
    }

    private static bool AllowedSize(int width, int height) =>
        width > 0 && height > 0 && width <= MaxDimension && height <= MaxDimension &&
        (long)width * height <= MaxPixels;

    // Reject missing terminal markers and trailing content. The decoder then checks pixels.
    private static bool HasEndMarker(ReadOnlySpan<byte> bytes, string contentType) =>
        contentType == "image/png"
            ? bytes.EndsWith(new byte[] { 0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130 })
            : bytes.EndsWith(new byte[] { 255, 217 });

    public static string? DetectContentType(ReadOnlySpan<byte> header)
    {
        if (header.Length < 8)
            return null;

        if (header[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            return "image/png";

        return header[0] == 255 && header[1] == 216 && header[2] == 255
            ? "image/jpeg" : null;
    }
}
