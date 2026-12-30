using UglyToad.PdfPig;

namespace RepairSystem.Api.Validation;

/// <summary>
/// Validates that an upload can be parsed as a non-encrypted PDF with at least
/// one readable page. A filename, MIME type or PDF signature alone is not enough.
/// </summary>
public sealed class PurchaseInvoicePdfValidator : IPurchaseInvoicePdfValidator
{
    private const int MaximumInvoicePages = 100;

    private readonly ILogger<PurchaseInvoicePdfValidator> _logger;

    public PurchaseInvoicePdfValidator(
        ILogger<PurchaseInvoicePdfValidator> logger)
    {
        _logger = logger;
    }

    public bool IsValidPdf(byte[] fileData)
    {
        if (fileData is null || fileData.Length < 16 || !HasPdfHeader(fileData))
            return false;

        try
        {
            using var document = PdfDocument.Open(
                fileData, ParsingOptions.LenientParsingOff);

            if (document.IsEncrypted || document.NumberOfPages is < 1 or > MaximumInvoicePages)
                return false;

            // Force PdfPig to resolve each page instead of accepting a header-only
            // or truncated file whose page tree cannot actually be traversed. GetPage
            // can also decode content streams even without reading Page.Text; the page
            // count bounds iteration but cannot bound decompressed stream expansion.
            for (var pageNumber = 1; pageNumber <= document.NumberOfPages; pageNumber++)
            {
                var page = document.GetPage(pageNumber);
                if (!double.IsFinite(page.Width) || !double.IsFinite(page.Height) ||
                    page.Width <= 0 || page.Height <= 0)
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // Do not expose parser diagnostics or uploaded content to the caller.
            _logger.LogWarning(
                "Purchase invoice PDF validation failed ({ExceptionType}).",
                ex.GetType().Name);
            return false;
        }
    }

    private static bool HasPdfHeader(byte[] bytes)
    {
        ReadOnlySpan<byte> marker = "%PDF-"u8;
        return bytes.AsSpan(0, Math.Min(bytes.Length, 1024)).IndexOf(marker) >= 0;
    }
}
