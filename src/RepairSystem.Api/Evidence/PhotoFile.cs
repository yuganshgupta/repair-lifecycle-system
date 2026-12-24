using System.Buffers.Binary;
using SkiaSharp;

namespace RepairSystem.Api.Evidence;

internal static class PhotoFile
{
    private const int MaxDimension = 8192;
    private const long MaxPixels = 24_000_000;
    private static readonly SemaphoreSlim DecodeSlots = new(2, 2);

    internal sealed record ImageMetadata(int Width, int Height, string Orientation);

    public static async Task<ImageMetadata?> InspectAsync(byte[] bytes, string contentType, CancellationToken ct)
    {
        if (DetectContentType(bytes) != contentType || !HasEndMarker(bytes, contentType) ||
            (contentType == "image/png" && !IsStaticPng(bytes)))
            return null;

        await DecodeSlots.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            using var input = new MemoryStream(bytes, writable: false);
            using var codec = SKCodec.Create(input);
            if (codec is null || !AllowedSize(codec.Info.Width, codec.Info.Height))
                return null;

            var expectedFormat = contentType == "image/png"
                ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg;
            if (codec.EncodedFormat != expectedFormat)
                return null;

            // Fix the output format to four bytes per pixel, bounded by MaxPixels.
            var info = new SKImageInfo(codec.Info.Width, codec.Info.Height,
                SKColorType.Rgba8888, SKAlphaType.Premul);
            using var bitmap = new SKBitmap(info);
            var pixels = bitmap.GetPixels();
            if (pixels == IntPtr.Zero)
                return null;

            // Require explicit successful decoding; reject incomplete input.
            var result = codec.GetPixels(info, pixels);
            ct.ThrowIfCancellationRequested();
            return result == SKCodecResult.Success ? new ImageMetadata(info.Width, info.Height, codec.EncodedOrigin.ToString())
                : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or
            EndOfStreamException or NotSupportedException)
        {
            return null;
        }
        finally
        {
            DecodeSlots.Release();
        }
    }

    // APNG is signalled by actual chunk types, not the decoder's reported frame count.
    // Walk bounded chunk lengths rather than searching arbitrary compressed bytes.
    private static bool IsStaticPng(ReadOnlySpan<byte> bytes)
    {
        var offset = 8;
        var sawData = false;
        while (bytes.Length - offset >= 12)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(offset, 4));
            if (length > (uint)(bytes.Length - offset - 12))
                return false;

            var type = bytes.Slice(offset + 4, 4);
            if (offset == 8 && (!type.SequenceEqual("IHDR"u8) || length != 13))
                return false;
            if (type.SequenceEqual("acTL"u8) || type.SequenceEqual("fcTL"u8) ||
                type.SequenceEqual("fdAT"u8))
                return false;
            if (type.SequenceEqual("IDAT"u8))
                sawData = true;

            offset += 12 + (int)length;
            if (type.SequenceEqual("IEND"u8))
                return sawData && length == 0 && offset == bytes.Length;
        }
        return false;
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
