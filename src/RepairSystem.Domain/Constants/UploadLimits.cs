namespace RepairSystem.Domain.Constants;

/// <summary>
/// Shared upload limits used by the browser, API and application validation.
/// The limit is expressed in decimal megabytes: 5 MB = 5,000,000 bytes.
/// </summary>
public static class UploadLimits
{
    public const long MaxFileBytes = 5_000_000;

    // Allows multipart boundaries and form headers without increasing the file-byte limit.
    public const long MultipartOverheadBytes = 64 * 1024;
    public const long MaxMultipartRequestBytes = MaxFileBytes + MultipartOverheadBytes;
}
