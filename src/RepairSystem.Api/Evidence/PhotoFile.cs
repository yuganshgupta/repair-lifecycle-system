namespace RepairSystem.Api.Evidence;

internal static class PhotoFile
{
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
