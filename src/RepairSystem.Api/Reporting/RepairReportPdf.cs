using System.Globalization;
using System.Text;
using RepairSystem.Application.Contracts.Reporting;
using SkiaSharp;

namespace RepairSystem.Api.Reporting;

// Generates a polished A4 repair summary entirely in memory. Original invoice PDFs remain separate.
public sealed class RepairReportPdf
{
    private const long MaximumReportBytes = 20L * 1024 * 1024;

    public byte[] Render(RepairReport report, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(report);
        ct.ThrowIfCancellationRequested();

        using var stream = new MemoryStream();
        using var document = SKDocument.CreatePdf(stream)
            ?? throw new InvalidOperationException("PDF creation is unavailable.");
        using var layout = new Layout(document, report.Header, report.GeneratedAtUtc, ct);
        // Start only after the Layout instance is owned by a using declaration. If cancellation
        // occurs while opening/drawing the first page, Dispose still releases every Skia handle.
        layout.Start();
        var h = report.Header;

        layout.DrawReportSummary();
        // Keep the complete ticket identifier in the body as well as the branded header;
        // exceptionally long ticket values are wrapped rather than clipped.
        layout.KeyValueLine("TICKET NUMBER", Safe(h.TicketNumber, "Not assigned"));
        var customerFields = new (string Label, string Value)[]
        {
            ("CUSTOMER", Safe(h.CustomerName, "Not recorded")),
            ("ASSIGNED TECHNICIAN", Safe(h.TechnicianName, "Unassigned"))
        };
        var deviceFields = new (string Label, string Value)[]
        {
            ("DEVICE", Safe(string.Join(" / ", new[] { h.DeviceType, h.DeviceBrand, h.DeviceModel }
                .Where(value => !string.IsNullOrWhiteSpace(value))), "Not recorded")),
            ("SERIAL NUMBER", Safe(h.SerialNumber, "Not supplied")),
            ("REGISTERED", Stamp(h.CreatedAt)),
            ("LAST UPDATED", Stamp(h.UpdatedAt))
        };
        layout.MetadataColumns("CUSTOMER AND DEVICE DETAILS", customerFields, deviceFields);

        layout.Section("REPORTED ISSUE");
        layout.Paragraph(Safe(h.IssueDescription, "No issue description was recorded."), 10.5f, 14f);
        layout.WarrantyClaim(h.ClaimedWarranty);

        layout.Section("DIAGNOSIS AND QUOTATION", 52f);
        if (report.Quote is not { } quote)
        {
            layout.Notice("No quotation has been submitted for this repair.");
        }
        else
        {
            layout.KeyValueLine("QUOTE REFERENCE", $"#{quote.QuoteId}  \u2022  {Safe(report.QuotedBy, "Unknown technician")}");
            layout.KeyValueLine("SUBMITTED", Stamp(report.QuoteCreatedAt));
            layout.Subheading("Diagnostic findings");
            layout.Paragraph(Safe(quote.DiagnosticFindings, "No diagnostic findings recorded."), 10f, 13f);

            var warrantyAssessment = quote.IsWarrantyValid ? "COVERED"
                : h.ClaimedWarranty ? "WARRANTY CLAIM REJECTED" : "NO WARRANTY CLAIM";
            layout.WarrantyAssessment(warrantyAssessment, quote.WarrantyRejectionReason, h.ClaimedWarranty);
            layout.QuoteTable(quote.Items);
            layout.QuoteTotals(quote.EstimatedTotalCost, quote.InspectionFee, quote.InspectionFeeDue);
            layout.KeyValueLine("CUSTOMER DECISION", $"{quote.CustomerDecision}  \u2022  {Stamp(quote.DecisionTimestamp)}");
            if (!string.IsNullOrWhiteSpace(quote.DecisionReason))
            {
                layout.Subheading("Customer decision note");
                layout.Paragraph(quote.DecisionReason, 9.5f, 12.5f);
            }
        }

        layout.Section("REPAIR STATUS TIMELINE", 48f);
        if (report.History.Count == 0)
            layout.Notice("No status-history events have been recorded.");
        else
        {
            if (report.HistoryCount > report.History.Count)
                layout.MutedLine($"Latest {report.History.Count} of {report.HistoryCount} recorded events.");
            layout.HistoryTable(report.History);
        }

        layout.Section("PHOTOGRAPHIC EVIDENCE");
        layout.MutedLine($"{report.EvidenceCount:N0} evidence attachment(s). Showing up to {report.Evidence.Count:N0} recent records and {report.Photos.Count:N0} selected photo preview(s).");
        if (report.Evidence.Count == 0)
            layout.Notice("No photographic evidence has been attached to this complaint.");
        else
            layout.EvidenceTable(report.Evidence);

        foreach (var photo in report.Photos)
        {
            ct.ThrowIfCancellationRequested();
            using var thumbnail = DecodeThumbnail(photo, ct);
            layout.Photo(photo, thumbnail);
        }

        layout.Section("REPORT NOTES", 44f);
        layout.Notice("This document is a summary of repair records available at the time of generation. It is not a payment receipt, tax invoice or proof of payment. Photographs are reduced previews; original evidence remains available in the application.");
        layout.MutedLine("Customer-uploaded purchase invoices are maintained as separate original documents and are not embedded in this report.");

        layout.Finish();
        document.Close();
        ct.ThrowIfCancellationRequested();
        if (stream.Length > MaximumReportBytes)
            throw new InvalidOperationException("Generated report exceeds the supported download size.");
        return stream.ToArray();
    }

    private static string Safe(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static string Stamp(DateTime? date) => date.HasValue
        ? date.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC"
        : "Not recorded";

    private static string Money(decimal amount) => "INR " + amount.ToString("N2", CultureInfo.InvariantCulture);

    // Keep the existing bounded image decode policy: byte-size, MIME, dimensions, pixel count,
    // complete codec decode and a 900px maximum edge before a preview reaches the PDF canvas.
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
        private const float PageWidth = 595f;
        private const float PageHeight = 842f;
        private const float Left = 42f;
        private const float Right = PageWidth - Left;
        private const float ContentBottom = 785f;
        private const float ContentWidth = Right - Left;

        private static readonly SKColor Navy = new(23, 43, 67);
        private static readonly SKColor Blue = new(34, 93, 128);
        private static readonly SKColor Teal = new(28, 129, 132);
        private static readonly SKColor Ink = new(36, 49, 63);
        private static readonly SKColor Muted = new(102, 116, 130);
        private static readonly SKColor Border = new(220, 228, 234);
        private static readonly SKColor Panel = new(246, 249, 251);
        private static readonly SKColor PaleBlue = new(235, 243, 248);
        private static readonly SKColor PaleTeal = new(232, 246, 244);
        private static readonly SKColor PaleAmber = new(251, 245, 230);
        private static readonly SKColor White = SKColors.White;

        // Read raw font bytes once so each render can materialize an isolated memory-backed
        // SKTypeface instead of sharing a Windows DirectWrite system typeface across threads.
        private static readonly Lazy<(byte[] Bytes, int TtcIndex)> CachedRegularFontData =
            new(() => LoadSystemFontData(SKFontStyle.Normal));

        private static readonly Lazy<(byte[] Bytes, int TtcIndex)> CachedBoldFontData =
            new(() => LoadSystemFontData(SKFontStyle.Bold));

        private readonly SKDocument _document;
        private readonly ReportHeader _header;
        private readonly DateTime _generatedAtUtc;
        private readonly CancellationToken _ct;
        private readonly SKTypeface _regularTypeface;
        private readonly SKTypeface _boldTypeface;
        private readonly SKFont _regularFont;
        private readonly SKFont _boldFont;
        private readonly SKPaint _paint = new() { IsAntialias = true };
        private SKCanvas? _canvas;
        private float _y;
        private int _page;

        public Layout(SKDocument document, ReportHeader header, DateTime generatedAtUtc, CancellationToken ct)
        {
            _document = document;
            _header = header;
            _generatedAtUtc = generatedAtUtc;
            _ct = ct;

            SKTypeface? regularTypeface = null;
            SKTypeface? boldTypeface = null;
            SKFont? regularFont = null;
            SKFont? boldFont = null;
            try
            {
                var (regularBytes, regularIndex) = CachedRegularFontData.Value;
                using (var regularData = SKData.CreateCopy(regularBytes))
                    regularTypeface = SKTypeface.FromData(regularData, regularIndex)
                        ?? throw new InvalidOperationException("A report font could not be loaded.");

                var (boldBytes, boldIndex) = CachedBoldFontData.Value;
                using (var boldData = SKData.CreateCopy(boldBytes))
                    boldTypeface = SKTypeface.FromData(boldData, boldIndex)
                        ?? throw new InvalidOperationException("A bold report font could not be loaded.");

                regularFont = new SKFont(regularTypeface, 10);
                boldFont = new SKFont(boldTypeface, 10);
            }
            catch
            {
                boldFont?.Dispose();
                regularFont?.Dispose();
                boldTypeface?.Dispose();
                regularTypeface?.Dispose();
                _paint.Dispose();
                throw;
            }

            _regularTypeface = regularTypeface;
            _boldTypeface = boldTypeface;
            _regularFont = regularFont;
            _boldFont = boldFont;
            // Do not open a page here. Render() calls Start() only after the Layout has
            // entered its using scope, so cancellation during initial drawing is cleaned up.
        }

        private static (byte[] Bytes, int TtcIndex) LoadSystemFontData(SKFontStyle style)
        {
            using var typeface = SKTypeface.FromFamilyName("Arial", style)
                ?? SKTypeface.FromFamilyName("Segoe UI", style)
                ?? (style == SKFontStyle.Normal
                    ? null
                    : SKTypeface.FromFamilyName("Arial") ?? SKTypeface.FromFamilyName("Segoe UI"))
                ?? throw new InvalidOperationException("A report font is unavailable.");

            using var asset = typeface.OpenStream(out var ttcIndex)
                ?? throw new InvalidOperationException("A report font stream is unavailable.");

            using var copy = new MemoryStream(asset.Length > 0 ? asset.Length : 65_536);
            var buffer = new byte[8192];
            int read;
            while ((read = asset.Read(buffer, buffer.Length)) > 0)
            {
                copy.Write(buffer, 0, read);
            }

            return (copy.ToArray(), ttcIndex);
        }

        public void Start() => NewPage();

        public void DrawReportSummary()
        {
            EnsureSpace(79);
            FillRound(new SKRect(Left, _y, Right, _y + 68), 9, PaleBlue);
            Text("CURRENT TICKET STATUS", Left + 14, _y + 18, 8, Muted, true);
            var status = Safe(_header.Status, "Unknown").ToUpperInvariant();
            var statusWidth = Math.Min(180, Math.Max(72, Measure(status, 10, true) + 22));
            FillRound(new SKRect(Left + 12, _y + 26, Left + 12 + statusWidth, _y + 49), 11, Blue);
            Text(status, Left + 12 + statusWidth / 2, _y + 41.5f, 9.5f, White, true, SKTextAlign.Center);

            var x = Left + 235;
            DrawSummaryValue("COMPLAINT ID", $"#{_header.ComplaintId}", x, _y + 19);
            DrawSummaryValue("GENERATED", Stamp(_generatedAtUtc), x + 150, _y + 19);
            _y += 78;
        }

        public void Section(string title, float nextContentHeight = 27f)
        {
            // The section marker/rule is 39pt high. Reserve the actual next block too,
            // so table headers and their first rows cannot be pushed onto a later page.
            EnsureSpace(39f + nextContentHeight);
            _y += 4;
            FillRound(new SKRect(Left, _y, Left + 4, _y + 18), 2, Teal);
            Text(title, Left + 12, _y + 13, 10, Navy, true);
            _y += 25;
            StrokeLine(Left + 12, _y, Right, _y, Border, 0.7f);
            _y += 10;
        }

        public void MetadataColumns(string sectionTitle,
            (string Label, string Value)[] first, (string Label, string Value)[] second)
        {
            var gap = 12f;
            var columnWidth = (ContentWidth - gap) / 2f;
            var firstHeight = MeasureMetadata(first, columnWidth - 24);
            var secondHeight = MeasureMetadata(second, columnWidth - 24);
            var cardHeight = Math.Max(firstHeight, secondHeight) + 44;
            Section(sectionTitle, cardHeight + 10);
            EnsureSpace(cardHeight + 10);
            DrawMetadataCard(Left, _y, columnWidth, cardHeight, "CUSTOMER", first);
            DrawMetadataCard(Left + columnWidth + gap, _y, columnWidth, cardHeight, "DEVICE", second);
            _y += cardHeight + 10;
        }

        private float MeasureMetadata((string Label, string Value)[] fields, float width)
        {
            var height = 0f;
            foreach (var field in fields)
            {
                var lines = Wrap(field.Value, _regularFont, 9.4f, width);
                height += 11 + Math.Max(1, lines.Count) * 11.5f + 7;
            }
            return height;
        }

        private void DrawMetadataCard(float x, float y, float width, float height,
            string title, (string Label, string Value)[] fields)
        {
            FillRound(new SKRect(x, y, x + width, y + height), 7, Panel);
            StrokeRound(new SKRect(x, y, x + width, y + height), 7, Border, 0.8f);
            Text(title, x + 12, y + 17, 8, Blue, true);
            var cursor = y + 34;
            foreach (var field in fields)
            {
                _ct.ThrowIfCancellationRequested();
                Text(field.Label, x + 12, cursor, 6.8f, Muted, true);
                cursor += 11;
                var lines = Wrap(field.Value, _regularFont, 9.4f, width - 24);
                if (lines.Count == 0) lines = ["Not recorded"];
                foreach (var line in lines)
                {
                    Text(line, x + 12, cursor, 9.4f, Ink);
                    cursor += 11.5f;
                }
                cursor += 7;
            }
        }

        public void Paragraph(string value, float size = 10, float lineHeight = 13, SKColor? color = null)
        {
            var textColor = color ?? Ink;
            foreach (var line in Wrap(value, _regularFont, size, ContentWidth - 8))
            {
                EnsureSpace(lineHeight + 1);
                Text(line, Left + 4, _y + size, size, textColor);
                _y += lineHeight;
            }
            _y += 4;
        }

        public void KeyValueLine(string label, string value)
        {
            EnsureSpace(18);
            Text(label, Left + 4, _y + 9, 7.2f, Muted, true);
            var labelWidth = Math.Min(130, Measure(label, 7.2f, true) + 14);
            var lines = Wrap(value, _regularFont, 9.3f, ContentWidth - labelWidth - 10);
            if (lines.Count <= 1)
            {
                Text(lines.FirstOrDefault() ?? "Not recorded", Left + labelWidth, _y + 10, 9.3f, Ink);
                _y += 17;
            }
            else
            {
                Text(lines[0], Left + labelWidth, _y + 10, 9.3f, Ink);
                _y += 15;
                foreach (var line in lines.Skip(1))
                {
                    EnsureSpace(13);
                    Text(line, Left + labelWidth, _y + 9, 9.3f, Ink);
                    _y += 13;
                }
                _y += 2;
            }
        }

        public void Subheading(string value)
        {
            EnsureSpace(19);
            Text(value, Left + 4, _y + 11, 9.2f, Blue, true);
            _y += 17;
        }

        public void WarrantyClaim(bool claimed)
        {
            EnsureSpace(30);
            var text = claimed ? "CUSTOMER DECLARED A WARRANTY CLAIM" : "CUSTOMER DID NOT CLAIM WARRANTY";
            var background = claimed ? PaleAmber : PaleBlue;
            FillRound(new SKRect(Left, _y, Right, _y + 23), 5, background);
            Text(text, Left + 10, _y + 15, 8.2f, claimed ? new SKColor(130, 87, 19) : Blue, true);
            _y += 30;
        }

        public void WarrantyAssessment(string assessment, string? rejectionReason, bool claimedWarranty)
        {
            EnsureSpace(30);
            var rejected = assessment.Contains("REJECTED", StringComparison.Ordinal);
            FillRound(new SKRect(Left, _y, Right, _y + 23), 5, rejected ? PaleAmber : PaleTeal);
            Text("WARRANTY ASSESSMENT", Left + 10, _y + 15, 7.2f, Muted, true);
            Text(assessment, Left + 150, _y + 15, 8.4f, rejected ? new SKColor(130, 87, 19) : Teal, true);
            _y += 30;
            if (claimedWarranty && !string.IsNullOrWhiteSpace(rejectionReason))
            {
                KeyValueLine("REJECTION REASON", rejectionReason);
            }
        }

        public void QuoteTable(IReadOnlyList<RepairSystem.Application.Contracts.RepairWorkflow.QuoteLineDto> items)
        {
            const float typeX = 42f, typeW = 64f, descX = 110f, descW = 207f;
            const float qtyX = 323f, qtyW = 34f, unitX = 363f, unitW = 84f, totalX = 453f, totalW = 100f;
            DrawQuoteHeader(typeX, typeW, descX, descW, qtyX, qtyW, unitX, unitW, totalX, totalW);
            if (items.Count == 0)
            {
                Notice("No repair line items were included in this quotation.");
                return;
            }

            foreach (var item in items)
            {
                _ct.ThrowIfCancellationRequested();
                var typeLines = Wrap(item.ItemType.ToString(), _regularFont, 8.2f, typeW - 8);
                var descLines = Wrap(item.Description, _regularFont, 8.2f, descW - 8);
                var qtyLines = Wrap(item.Quantity.ToString(CultureInfo.InvariantCulture), _regularFont, 8.2f, qtyW - 4);
                var unitLines = Wrap(Money(item.UnitPrice), _regularFont, 8.2f, unitW - 4);
                var totalLines = Wrap(Money(item.TotalPrice), _regularFont, 8.2f, totalW - 4);
                var lineCount = new[] { typeLines.Count, descLines.Count, qtyLines.Count, unitLines.Count, totalLines.Count }.Max();
                lineCount = Math.Max(1, lineCount);
                var offset = 0;
                while (offset < lineCount)
                {
                    var availableLines = (int)Math.Floor((ContentBottom - _y - 12) / 11.5f);
                    const int maximumWholeRowLines = 56;
                    if (offset == 0 && lineCount > availableLines && lineCount <= maximumWholeRowLines)
                    {
                        // Move a row intact when it can fit on a fresh page.
                        NewPage();
                        DrawQuoteHeader(typeX, typeW, descX, descW, qtyX, qtyW, unitX, unitW, totalX, totalW);
                        continue;
                    }
                    if (availableLines < 1)
                    {
                        NewPage();
                        DrawQuoteHeader(typeX, typeW, descX, descW, qtyX, qtyW, unitX, unitW, totalX, totalW);
                        continue;
                    }
                    var chunk = Math.Min(lineCount - offset, availableLines);
                    var rowHeight = chunk * 11.5f + 8;
                    FillRect(new SKRect(Left, _y, Right, _y + rowHeight), offset == 0 ? White : Panel);
                    for (var line = 0; line < chunk; line++)
                    {
                        var idx = offset + line;
                        var baseline = _y + 12 + line * 11.5f;
                        DrawWrappedCell(typeLines, idx, typeX + 4, baseline);
                        DrawWrappedCell(descLines, idx, descX + 4, baseline);
                        DrawWrappedCell(qtyLines, idx, qtyX + qtyW - 4, baseline, SKTextAlign.Right);
                        DrawWrappedCell(unitLines, idx, unitX + unitW - 4, baseline, SKTextAlign.Right);
                        DrawWrappedCell(totalLines, idx, totalX + totalW - 4, baseline, SKTextAlign.Right);
                    }
                    StrokeLine(Left, _y + rowHeight, Right, _y + rowHeight, Border, 0.6f);
                    _y += rowHeight;
                    offset += chunk;
                    if (offset < lineCount)
                    {
                        NewPage();
                        DrawQuoteHeader(typeX, typeW, descX, descW, qtyX, qtyW, unitX, unitW, totalX, totalW);
                    }
                }
            }
            _y += 8;
        }

        private void DrawQuoteHeader(float typeX, float typeW, float descX, float descW,
            float qtyX, float qtyW, float unitX, float unitW, float totalX, float totalW)
        {
            // Header (27pt) plus one minimum data row (about 20pt).
            EnsureSpace(52f);
            FillRound(new SKRect(Left, _y, Right, _y + 23), 4, Navy);
            Text("TYPE", typeX + 4, _y + 15, 7, White, true);
            Text("DESCRIPTION", descX + 4, _y + 15, 7, White, true);
            Text("QTY", qtyX + qtyW - 4, _y + 15, 7, White, true, SKTextAlign.Right);
            Text("UNIT PRICE", unitX + unitW - 4, _y + 15, 7, White, true, SKTextAlign.Right);
            Text("LINE TOTAL", totalX + totalW - 4, _y + 15, 7, White, true, SKTextAlign.Right);
            _y += 27;
        }

        private void DrawWrappedCell(IReadOnlyList<string> lines, int index, float x, float baseline,
            SKTextAlign align = SKTextAlign.Left)
        {
            if (index < lines.Count) Text(lines[index], x, baseline, 8.2f, Ink, false, align);
        }

        public void QuoteTotals(decimal estimatedTotal, decimal inspectionFee, decimal inspectionFeeDue)
        {
            EnsureSpace(80);
            const float boxWidth = 245f;
            var x = Right - boxWidth;
            FillRound(new SKRect(x, _y, Right, _y + 70), 7, PaleBlue);
            Text("ESTIMATED REPAIR TOTAL", x + 12, _y + 18, 7.2f, Muted, true);
            Text(Money(estimatedTotal), Right - 12, _y + 20, 13, Navy, true, SKTextAlign.Right);
            StrokeLine(x + 12, _y + 29, Right - 12, _y + 29, Border, 0.7f);
            Text("Inspection fee recorded", x + 12, _y + 44, 8, Muted);
            Text(Money(inspectionFee), Right - 12, _y + 44, 8, Ink, false, SKTextAlign.Right);
            Text("Inspection fee due", x + 12, _y + 59, 8, Muted);
            Text(Money(inspectionFeeDue), Right - 12, _y + 59, 8, Ink, true, SKTextAlign.Right);
            _y += 78;
        }

        public void HistoryTable(IReadOnlyList<ReportHistory> history)
        {
            DrawHistoryHeader();
            var rowNumber = 0;
            foreach (var entry in history)
            {
                _ct.ThrowIfCancellationRequested();
                var transition = $"{Safe(entry.PreviousStatus, "Initial")}  \u2192  {Safe(entry.NewStatus, "Unknown")}";
                var actor = Safe(entry.ChangedBy, "Unknown actor");
                var transitionLines = Wrap(transition, _boldFont, 8.4f, 190);
                var actorLines = Wrap(actor, _regularFont, 8.1f, 124);
                var lines = Math.Max(1, Math.Max(transitionLines.Count, actorLines.Count));
                var offset = 0;
                while (offset < lines)
                {
                    var maxLines = (int)Math.Floor((ContentBottom - _y - 12) / 11f);
                    const int maximumWholeHistoryRowLines = 59;
                    if (offset == 0 && lines > maxLines && lines <= maximumWholeHistoryRowLines)
                    {
                        // Keep a normal history row together when it fits on a fresh page.
                        NewPage();
                        DrawHistoryHeader();
                        continue;
                    }
                    if (maxLines < 1 || _y + 22 > ContentBottom)
                    {
                        NewPage();
                        DrawHistoryHeader();
                        continue;
                    }
                    var chunk = Math.Min(lines - offset, maxLines);
                    var rowHeight = chunk * 11f + 7;
                    FillRect(new SKRect(Left, _y, Right, _y + rowHeight), rowNumber % 2 == 0 ? White : Panel);
                    if (offset == 0)
                        Text(Stamp(entry.ChangedAt), Left + 5, _y + 12, 7.7f, Muted);
                    for (var i = 0; i < chunk; i++)
                    {
                        var index = offset + i;
                        if (index < transitionLines.Count) Text(transitionLines[index], Left + 128, _y + 12 + i * 11, 8.4f, Ink, true);
                        if (index < actorLines.Count) Text(actorLines[index], Right - 5, _y + 12 + i * 11, 8.1f, Muted, false, SKTextAlign.Right);
                    }
                    _y += rowHeight;
                    offset += chunk;
                    if (offset < lines)
                    {
                        NewPage();
                        DrawHistoryHeader();
                    }
                }
                StrokeLine(Left, _y, Right, _y, Border, 0.5f);
                rowNumber++;
            }
            _y += 6;
        }

        private void DrawHistoryHeader()
        {
            // Header (24pt) plus one minimum history row (about 18pt).
            EnsureSpace(48f);
            FillRound(new SKRect(Left, _y, Right, _y + 21), 4, PaleBlue);
            Text("DATE / TIME", Left + 5, _y + 14, 7, Blue, true);
            Text("STATUS CHANGE", Left + 128, _y + 14, 7, Blue, true);
            Text("ACTOR", Right - 5, _y + 14, 7, Blue, true, SKTextAlign.Right);
            _y += 24;
        }

        public void EvidenceTable(IReadOnlyList<ReportEvidence> evidence)
        {
            foreach (var item in evidence)
            {
                var summary = $"#{item.AttachmentId}  \u2022  {item.Purpose}  \u2022  {item.UploadedBy}  \u2022  {Stamp(item.UploadedAt)}  \u2022  {item.FileSizeBytes:N0} bytes";
                if (!item.HasStoredImage) summary += "  \u2022  Legacy file";
                Paragraph(summary, 8.6f, 11.5f);
            }
        }

        public void Photo(ReportPhoto photo, SKBitmap? thumbnail)
        {
            const string unavailableNotice = "Preview unavailable. Refer to the original photographic evidence in the application.";
            var caption = $"SELECTED PHOTO #{photo.AttachmentId}  \u2022  {photo.Purpose}  \u2022  {Stamp(photo.UploadedAt)}";
            var captionLines = Wrap(caption, _boldFont, 8.5f, ContentWidth - 12);

            // SKImage.FromBitmap may fail for an invalid native bitmap. Decide whether the
            // fallback notice is required before reserving/drawing the caption block.
            using var image = thumbnail is null ? null : SKImage.FromBitmap(thumbnail);
            var hasPreview = image is not null;
            var scale = !hasPreview ? 0f : Math.Min(1f,
                Math.Min((ContentWidth - 24) / thumbnail!.Width, 210f / thumbnail!.Height));
            var drawWidth = !hasPreview ? 0f : thumbnail!.Width * scale;
            var drawHeight = !hasPreview ? 0f : thumbnail!.Height * scale;
            var noticeHeight = 0f;
            if (!hasPreview)
            {
                var noticeLines = Wrap(unavailableNotice, _regularFont, 9.2f, ContentWidth - 22);
                noticeHeight = noticeLines.Count * 12.5f + 14f;
            }

            // Reserve the complete caption + preview/notice block. Notice() adds 5pt after
            // its panel, so include that spacing to prevent an orphaned caption.
            var needed = captionLines.Count * 12f + (hasPreview ? drawHeight + 24f : noticeHeight + 5f);
            if (_y + needed > ContentBottom) NewPage();
            foreach (var line in captionLines)
            {
                Text(line, Left + 4, _y + 10, 8.5f, Blue, true);
                _y += 12;
            }
            if (!hasPreview)
            {
                Notice(unavailableNotice);
                return;
            }

            _y += 3;
            var x = Left + 4;
            var y = _y;
            var rect = new SKRect(x, y, x + drawWidth, y + drawHeight);
            FillRound(new SKRect(x - 4, y - 4, x + drawWidth + 4, y + drawHeight + 4), 5, Panel);
            _canvas!.DrawImage(image!, rect, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
            _y += drawHeight + 14;
        }

        public void Notice(string text)
        {
            var lines = Wrap(text, _regularFont, 9.2f, ContentWidth - 22);
            var height = lines.Count * 12.5f + 14;
            EnsureSpace(height);
            FillRound(new SKRect(Left, _y, Right, _y + height), 5, Panel);
            var baseline = _y + 17;
            foreach (var line in lines)
            {
                Text(line, Left + 10, baseline, 9.2f, Ink);
                baseline += 12.5f;
            }
            _y += height + 5;
        }

        public void MutedLine(string value)
        {
            Paragraph(value, 8.1f, 10.5f, Muted);
        }

        private void DrawSummaryValue(string label, string value, float x, float y)
        {
            Text(label, x, y, 6.5f, Muted, true);
            Text(value, x, y + 15, 8.5f, Navy, true);
        }

        private List<string> Wrap(string? value, SKFont font, float size, float maxWidth)
        {
            font.Size = size;
            var result = new List<string>();
            var paragraphs = (value ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            foreach (var paragraph in paragraphs)
            {
                _ct.ThrowIfCancellationRequested();
                var line = new StringBuilder();
                foreach (var word in paragraph.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                {
                    _ct.ThrowIfCancellationRequested();
                    var candidate = line.Length == 0 ? word : line + " " + word;
                    if (font.MeasureText(candidate.ToString(), out _) <= maxWidth)
                    {
                        if (line.Length > 0) line.Append(' ');
                        line.Append(word);
                        continue;
                    }
                    if (line.Length > 0)
                    {
                        result.Add(line.ToString());
                        line.Clear();
                    }
                    if (font.MeasureText(word, out _) <= maxWidth)
                    {
                        line.Append(word);
                        continue;
                    }
                    var elements = StringInfo.GetTextElementEnumerator(word);
                    while (elements.MoveNext())
                    {
                        _ct.ThrowIfCancellationRequested();
                        var element = elements.GetTextElement();
                        if (line.Length > 0 && font.MeasureText(line + element, out _) > maxWidth)
                        {
                            result.Add(line.ToString());
                            line.Clear();
                        }
                        line.Append(element);
                    }
                }
                if (line.Length > 0 || paragraph.Length == 0) result.Add(line.ToString());
            }
            return result;
        }

        private float Measure(string value, float size, bool bold = false)
        {
            var font = bold ? _boldFont : _regularFont;
            font.Size = size;
            return font.MeasureText(value, out _);
        }

        private void Text(string value, float x, float baseline, float size, SKColor color,
            bool bold = false, SKTextAlign align = SKTextAlign.Left)
        {
            _ct.ThrowIfCancellationRequested();
            var font = bold ? _boldFont : _regularFont;
            font.Size = size;
            _paint.Style = SKPaintStyle.Fill;
            _paint.Color = color;
            _canvas!.DrawText(value, x, baseline, align, font, _paint);
        }

        private void FillRect(SKRect rect, SKColor color)
        {
            _paint.Style = SKPaintStyle.Fill;
            _paint.Color = color;
            _canvas!.DrawRect(rect, _paint);
        }

        private void FillRound(SKRect rect, float radius, SKColor color)
        {
            _paint.Style = SKPaintStyle.Fill;
            _paint.Color = color;
            _canvas!.DrawRoundRect(rect, radius, radius, _paint);
        }

        private void StrokeRound(SKRect rect, float radius, SKColor color, float width)
        {
            _paint.Style = SKPaintStyle.Stroke;
            _paint.StrokeWidth = width;
            _paint.Color = color;
            _canvas!.DrawRoundRect(rect, radius, radius, _paint);
            _paint.Style = SKPaintStyle.Fill;
        }

        private void StrokeLine(float x1, float y1, float x2, float y2, SKColor color, float width)
        {
            _paint.Style = SKPaintStyle.Stroke;
            _paint.StrokeWidth = width;
            _paint.Color = color;
            _canvas!.DrawLine(x1, y1, x2, y2, _paint);
            _paint.Style = SKPaintStyle.Fill;
        }

        private void EnsureSpace(float height)
        {
            _ct.ThrowIfCancellationRequested();
            if (_y + height > ContentBottom) NewPage();
        }

        private void NewPage()
        {
            _ct.ThrowIfCancellationRequested();
            EndPage();
            _canvas = _document.BeginPage(PageWidth, PageHeight);
            _page++;
            FillRect(new SKRect(0, 0, PageWidth, 78), Navy);
            FillRect(new SKRect(0, 78, PageWidth, 82), Teal);
            Text("REPAIR LIFECYCLE SYSTEM", Left, 22, 8.2f, new SKColor(193, 213, 225), true);
            Text("REPAIR REPORT", Left, 52, 21, White, true);
            var ticketLines = Wrap($"TICKET  {Safe(_header.TicketNumber, "Not assigned")}", _boldFont, 7.8f, 250f);
            for (var i = 0; i < Math.Min(ticketLines.Count, 3); i++)
                Text(ticketLines[i], Right, 17 + i * 11, 7.8f, White, true, SKTextAlign.Right);
            Text($"COMPLAINT  #{_header.ComplaintId}", Right, 64, 7.8f, new SKColor(193, 213, 225), true, SKTextAlign.Right);
            _y = 99;
        }

        private void EndPage()
        {
            if (_canvas is null) return;
            StrokeLine(Left, 805, Right, 805, Border, 0.7f);
            Text($"Generated {Stamp(_generatedAtUtc)}  \u2022  Repair record", Left, 822, 7.4f, Muted);
            Text($"Page {_page}", Right, 822, 7.4f, Muted, true, SKTextAlign.Right);
            _document.EndPage();
            _canvas = null;
        }

        public void Finish() => EndPage();

        public void Dispose()
        {
            try
            {
                // End an opened page even when Start()/drawing was interrupted by cancellation.
                // Do not call the normal footer path here: it checks the canceled token.
                if (_canvas is not null)
                {
                    try { _document.EndPage(); }
                    finally { _canvas = null; }
                }
            }
            finally
            {
                _regularFont.Dispose();
                _boldFont.Dispose();
                _regularTypeface.Dispose();
                _boldTypeface.Dispose();
                _paint.Dispose();
            }
        }
    }
}