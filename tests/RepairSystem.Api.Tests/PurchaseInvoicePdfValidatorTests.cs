using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RepairSystem.Api.Validation;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Exceptions;

namespace RepairSystem.Api.Tests;

[TestClass]
public sealed class PurchaseInvoicePdfValidatorTests
{
    private readonly PurchaseInvoicePdfValidator _validator =
        new(NullLogger<PurchaseInvoicePdfValidator>.Instance);

    [TestMethod]
    public void IsValidPdf_AcceptsReadableSinglePagePdf()
    {
        var bytes = CreateMinimalPdf();

        Assert.IsTrue(_validator.IsValidPdf(bytes));
    }

    [TestMethod]
    public void IsValidPdf_RejectsRandomBytes()
    {
        Assert.IsFalse(_validator.IsValidPdf("not a PDF"u8.ToArray()));
    }

    [TestMethod]
    public void IsValidPdf_RejectsHeaderOnlyTruncatedDocument()
    {
        Assert.IsFalse(_validator.IsValidPdf("%PDF-1.7\n"u8.ToArray()));
    }

    [TestMethod]
    public void IsValidPdf_RejectsMoreThanOneHundredPages()
    {
        Assert.IsFalse(_validator.IsValidPdf(CreateMinimalPdf(pageCount: 101)));
    }

    [TestMethod]
    public void IsValidPdf_RejectsCorruptPageTreeReference()
    {
        var bytes = CreateMinimalPdf();
        var text = Encoding.ASCII.GetString(bytes);
        text = text.Replace("/Kids [3 0 R]", "/Kids [9 0 R]", StringComparison.Ordinal);
        Assert.IsFalse(_validator.IsValidPdf(Encoding.ASCII.GetBytes(text)));
    }

    [TestMethod]
    public void IsValidPdf_RejectsEncryptedDocument()
    {
        var encryptedPdf = CreateMinimalPdf(encrypted: true);

        Assert.IsFalse(_validator.IsValidPdf(encryptedPdf));
        Assert.ThrowsExactly<PdfDocumentEncryptedException>(() =>
        {
            using var document = PdfDocument.Open(
                encryptedPdf, ParsingOptions.LenientParsingOff);
        });
    }

    private static byte[] CreateMinimalPdf(int pageCount = 1, bool encrypted = false)
    {
        var builder = new StringBuilder("%PDF-1.4\n");
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            $"<< /Type /Pages /Kids [{string.Join(" ", Enumerable.Range(3, pageCount).Select(id => $"{id} 0 R"))}] /Count {pageCount} >>"
        };

        for (var page = 0; page < pageCount; page++)
        {
            objects.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << >> >>");
        }

        if (encrypted)
        {
            // Standard security handler dictionary. The validator must reject any
            // encrypted document rather than attempting password handling.
            objects.Add("<< /Filter /Standard /V 1 /R 2 /O <0000000000000000000000000000000000000000000000000000000000000000> /U <0000000000000000000000000000000000000000000000000000000000000000> /P -4 >>");
        }

        var offsets = new List<int> { 0 };
        for (var index = 0; index < objects.Count; index++)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(builder.ToString()));
            builder.Append(index + 1).Append(" 0 obj\n")
                .Append(objects[index]).Append("\nendobj\n");
        }

        var xrefOffset = Encoding.ASCII.GetByteCount(builder.ToString());
        var size = objects.Count + 1;
        builder.Append("xref\n0 ").Append(size).Append("\n")
            .Append("0000000000 65535 f \n");

        for (var index = 1; index < offsets.Count; index++)
        {
            builder.Append(offsets[index].ToString("D10", CultureInfo.InvariantCulture))
                .Append(" 00000 n \n");
        }

        var id = "0123456789ABCDEF0123456789ABCDEF";
        builder.Append("trailer\n<< /Size ").Append(size).Append(" /Root 1 0 R");
        if (encrypted)
            builder.Append(" /Encrypt ").Append(size - 1).Append(" 0 R /ID [<").Append(id).Append("><").Append(id).Append(">]");
        builder.Append(" >>\nstartxref\n")
            .Append(xrefOffset.ToString(CultureInfo.InvariantCulture))
            .Append("\n%%EOF\n");

        return Encoding.ASCII.GetBytes(builder.ToString());
    }
}
