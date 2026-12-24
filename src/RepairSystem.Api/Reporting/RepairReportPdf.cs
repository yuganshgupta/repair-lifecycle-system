using System.Globalization;
using RepairSystem.Application.Contracts.Reporting;
using SkiaSharp;

namespace RepairSystem.Api.Reporting;

// Generates an on-demand A4 document; no temporary or publicly accessible files.
public sealed class RepairReportPdf
{
    public byte[] Render(RepairReport report, CancellationToken ct)
    {
        using var stream = new MemoryStream();
        using var document = SKDocument.CreatePdf(stream)
            ?? throw new InvalidOperationException("PDF creation is unavailable.");
        using var layout = new Layout(document, ct);
        var h = report.Header;

        layout.Heading("Repair report");
        layout.Line($"Ticket: {h.TicketNumber}  |  Complaint #{h.ComplaintId}");
        layout.Line($"Status: {h.Status}  |  Generated: {Stamp(report.GeneratedAtUtc)}");
        layout.Section("Complaint and product");
        layout.Line($"Customer: {h.CustomerName}");
        layout.Line($"Assigned technician: {h.TechnicianName ?? "Unassigned"}");
        layout.Line($"Device: {h.DeviceType} / {h.DeviceBrand} / {h.DeviceModel}");
        layout.Line($"Serial number: {h.SerialNumber ?? "Not supplied"}");
        layout.Line($"Registered: {Stamp(h.CreatedAt)}  |  Updated: {Stamp(h.UpdatedAt)}");
        layout.Line($"Customer claims warranty: {(h.ClaimedWarranty ? "Yes" : "No")}");
        layout.Line($"Reported issue: {h.IssueDescription}");

        layout.Section("Diagnosis and quotation");
        if (report.Quote is not { } quote)
        {
            layout.Line("No quotation has been submitted.");
        }
        else
        {
            layout.Line($"Quotation #{quote.QuoteId} | Technician: {report.QuotedBy ?? "Unknown"}");
            layout.Line($"Submitted: {Stamp(report.QuoteCreatedAt)}");
            layout.Line($"Diagnostic findings: {quote.DiagnosticFindings}");
            var warrantyAssessment = quote.IsWarrantyValid ? "Covered"
                : h.ClaimedWarranty ? "Claim rejected" : "No warranty claimed";
            layout.Line($"Warranty assessment: {warrantyAssessment}");
            if (h.ClaimedWarranty && !string.IsNullOrWhiteSpace(quote.WarrantyRejectionReason))
                layout.Line($"Warranty rejection reason: {quote.WarrantyRejectionReason}");
            layout.Line("Itemized repair charges (INR)");
            foreach (var item in quote.Items)
                layout.Line($"{item.ItemType}: {item.Description} | {item.Quantity} x {Money(item.UnitPrice)} = {Money(item.TotalPrice)}");
            layout.Line($"Estimated repair total: {Money(quote.EstimatedTotalCost)}");
            layout.Line($"Inspection fee recorded: {Money(quote.InspectionFee)}");
            layout.Line($"Inspection fee due: {Money(quote.InspectionFeeDue)}");
            layout.Line($"Customer decision: {quote.CustomerDecision} | {Stamp(quote.DecisionTimestamp)}");
            if (!string.IsNullOrWhiteSpace(quote.DecisionReason))
                layout.Line($"Customer decision reason: {quote.DecisionReason}");
        }

        layout.Section("Repair status history");
        if (report.History.Count == 0) layout.Line("No recorded status history.");
        if (report.HistoryCount > report.History.Count)
            layout.Line($"Showing the latest {report.History.Count} of {report.HistoryCount} status events.");
        foreach (var change in report.History)
            layout.Line($"{Stamp(change.ChangedAt)} | {change.PreviousStatus ?? "Initial"} -> {change.NewStatus} | {change.ChangedBy}");

        layout.Section("Photographic evidence");
        layout.Line($"{report.EvidenceCount} attachment(s). Showing up to 100 recent records and up to four selected stored photographs.");
        foreach (var evidence in report.Evidence)
            layout.Line($"#{evidence.AttachmentId} | {evidence.Purpose} | {evidence.UploadedBy} | {Stamp(evidence.UploadedAt)} | {evidence.FileSizeBytes:N0} bytes{(evidence.HasStoredImage ? "" : " | Legacy file")}");

        foreach (var photo in report.Photos)
        {
            ct.ThrowIfCancellationRequested();
            using var thumbnail = DecodeThumbnail(photo, ct);
            // Keep the photograph caption with its preview when changing pages.
            layout.Reserve(thumbnail is null ? 52 : 350);
            layout.Line($"Selected photograph #{photo.AttachmentId} | {photo.Purpose} | {Stamp(photo.UploadedAt)}");
            if (thumbnail is null)
                layout.Line("Preview unavailable. Refer to the original evidence in the application.");
            else
                layout.Image(thumbnail);
        }
        if (report.Photos.Count == 0) layout.Line("No database-stored photograph previews available.");
        layout.Section("Report information");
        layout.Line("Generated from current repair records. This is a repair summary, not a payment receipt. Photographs are reduced previews; original evidence remains in the application.");
        layout.Finish();
        document.Close();
        ct.ThrowIfCancellationRequested();
        if (stream.Length > 20L * 1024 * 1024)
            throw new InvalidOperationException("Generated report exceeds the supported download size.");
        return stream.ToArray();
    }

    private static string Money(decimal amount) => "INR " + amount.ToString("N2", CultureInfo.InvariantCulture);
    private static string Stamp(DateTime? date) => date.HasValue
        ? date.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC"
        : "Not recorded";

    // Only database photographs already accepted by the evidence workflow are considered.
    // Still bound byte length and dimensions, require a full successful decode, and shrink
    // to a small preview so the PDF never needs to retain full-size pixel buffers.
    private static SKBitmap? DecodeThumbnail(ReportPhoto photo, CancellationToken ct)
    {
        if (photo.Bytes.Length is < 8 or > 20 * 1024 * 1024 ||
            photo.ContentType is not ("image/jpeg" or "image/png")) return null;
        try
        {
            using var input = new MemoryStream(photo.Bytes, writable: false);
            using var codec = SKCodec.Create(input);
            if (codec is null || codec.Info.Width is <= 0 or > 8192 ||
                codec.Info.Height is <= 0 or > 8192 ||
                (long)codec.Info.Width * codec.Info.Height > 24_000_000 ||
                codec.EncodedFormat != (photo.ContentType == "image/png" ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg))
                return null;
            ct.ThrowIfCancellationRequested();
            var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var original = new SKBitmap(info);
            if (original.GetPixels() == IntPtr.Zero ||
                codec.GetPixels(info, original.GetPixels()) != SKCodecResult.Success) return null;
            ct.ThrowIfCancellationRequested();
            var factor = Math.Min(1f, 900f / Math.Max(info.Width, info.Height));
            var target = new SKImageInfo(Math.Max(1, (int)(info.Width * factor)),
                Math.Max(1, (int)(info.Height * factor)), SKColorType.Rgba8888, SKAlphaType.Premul);
            // Do not return the disposable original bitmap even for already-small photos.
            var resized = new SKBitmap(target);
            var success = false;
            try
            {
                success = resized.GetPixels() != IntPtr.Zero &&
                    original.ScalePixels(resized, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
                return success ? resized : null;
            }
            finally
            {
                if (!success) resized.Dispose();
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    private sealed class Layout : IDisposable
    {
        private const float Width = 595, Height = 842, Left = 42, Right = Width - 42, Bottom = Height - 45;
        private static readonly SKColor Ink = new(29, 44, 64), Accent = new(19, 78, 107);
        private readonly SKDocument _document;
        private readonly CancellationToken _ct;
        private readonly SKTypeface _typeface = SKTypeface.FromFamilyName("Segoe UI") ??
            SKTypeface.FromFamilyName("Arial") ?? throw new InvalidOperationException("A report font is unavailable.");
        private readonly SKFont _font;
        private readonly SKPaint _paint = new() { IsAntialias = true };
        private SKCanvas? _canvas;
        private float _y;
        private int _page;

        public Layout(SKDocument document, CancellationToken ct)
        {
            _document = document;
            _ct = ct;
            _font = new SKFont(_typeface, 11);
            NewPage();
        }

        private void Draw(string text, float x, float baseline, float size, SKColor color)
        {
            _font.Size = size;
            _paint.Color = color;
            _canvas!.DrawText(text, x, baseline, SKTextAlign.Left, _font, _paint);
        }

        private void NewPage()
        {
            _ct.ThrowIfCancellationRequested();
            EndPage();
            _canvas = _document.BeginPage(Width, Height);
            _page++;
            _paint.Color = Accent;
            _canvas.DrawRect(0, 0, Width, 8, _paint);
            Draw("REPAIR LIFECYCLE SYSTEM", Left, 32, 10, Accent);
            _y = 55;
        }

        private void EndPage()
        {
            if (_canvas is null) return;
            Draw($"Repair report | Page {_page}", Left, Height - 22, 9, Accent);
            _document.EndPage();
            _canvas = null;
        }

        public void Reserve(float height)
        {
            _ct.ThrowIfCancellationRequested();
            if (_y + height > Bottom) NewPage();
        }

        public void Heading(string text)
        {
            Reserve(36);
            Draw(text, Left, _y + 24, 24, Accent);
            _y += 36;
        }

        public void Section(string text)
        {
            Reserve(48);
            _y += 10;
            _paint.Color = new SKColor(232, 239, 244);
            _canvas!.DrawRect(Left, _y, Right - Left, 23, _paint);
            Draw(text, Left + 7, _y + 16, 13, Accent);
            _y += 32;
        }

        public void Line(string value)
        {
            foreach (var paragraph in value.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                _font.Size = 11;
                var words = paragraph.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                var line = "";
                foreach (var word in words)
                {
                    if (Fits(line.Length == 0 ? word : line + " " + word))
                    {
                        line = line.Length == 0 ? word : line + " " + word;
                        continue;
                    }
                    if (line.Length > 0) { TextLine(line); line = ""; }
                    if (Fits(word)) { line = word; continue; }
                    // Long identifiers must wrap rather than extend beyond the right margin.
                    var elements = StringInfo.GetTextElementEnumerator(word);
                    while (elements.MoveNext())
                    {
                        var element = elements.GetTextElement();
                        if (line.Length > 0 && !Fits(line + element)) { TextLine(line); line = ""; }
                        line += element;
                    }
                }
                TextLine(line);
            }
            _y += 4;
        }

        private bool Fits(string line)
        {
            _font.Size = 11;
            return _font.MeasureText(line, out _) <= Right - Left;
        }

        private void TextLine(string line)
        {
            Reserve(16);
            Draw(line, Left, _y + 12, 11, Ink);
            _y += 16;
        }

        public void Image(SKBitmap bitmap)
        {
            var scale = Math.Min(1f, Math.Min((Right - Left) / bitmap.Width, 300f / bitmap.Height));
            var w = bitmap.Width * scale;
            var h = bitmap.Height * scale;
            Reserve(h + 12);
            using var image = SKImage.FromBitmap(bitmap);
            _canvas!.DrawImage(image, new SKRect(Left, _y, Left + w, _y + h),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
            _y += h + 12;
        }

        public void Finish() => EndPage();
        public void Dispose()
        {
            _font.Dispose();
            _paint.Dispose();
            _typeface.Dispose();
        }
    }
}
