using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using CadMcp.Validation.Common;
using CadMcp.Validation.Pdf.Core;
using CadMcp.Validation.Pdf.Rules;
using Xunit;

namespace CadMcp.Validation.Pdf.Tests;

public sealed class PdfBoundaryAndSyntheticTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CadMcp.Server.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate repository root.");
    }

    [Fact]
    public void Independence_Boundary_ValidationRemainsPdfFree_And_ValidationPdfHasNoEngineeringOrRevitRefs()
    {
        var root = FindRepoRoot();

        // 1. CadMcp.Validation.csproj must remain strictly free of PDF packages, Engineering, Server, RevitAPI
        var valDoc = XDocument.Load(Path.Combine(root, "src", "CadMcp.Validation", "CadMcp.Validation.csproj"));
        var valPkgs = valDoc.Descendants("PackageReference").Select(e => e.Attribute("Include")?.Value ?? "").ToList();
        var valRefs = valDoc.Descendants("ProjectReference").Select(e => e.Attribute("Include")?.Value ?? "").ToList();
        Assert.Empty(valPkgs);
        Assert.DoesNotContain(valRefs, r => r.Contains("Validation.Pdf", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(valRefs, r => r.Contains("CadMcp.Engineering", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(valRefs, r => r.Contains("CadMcp.Server", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(valRefs, r => r.Contains("RevitHost", StringComparison.OrdinalIgnoreCase));

        // 2. CadMcp.Validation.Pdf.csproj must not reference Engineering, Server, RevitHost, RevitAPI, or AGPL packages
        var pdfDoc = XDocument.Load(Path.Combine(root, "src", "CadMcp.Validation.Pdf", "CadMcp.Validation.Pdf.csproj"));
        var pdfPkgs = pdfDoc.Descendants("PackageReference").Select(e => e.Attribute("Include")?.Value ?? "").ToList();
        var pdfRefs = pdfDoc.Descendants("ProjectReference").Select(e => e.Attribute("Include")?.Value ?? "").ToList();
        Assert.Contains("PdfPig", pdfPkgs);
        Assert.Contains("PDFtoImage", pdfPkgs);
        Assert.DoesNotContain(pdfPkgs, p => p.Contains("MuPDF", StringComparison.OrdinalIgnoreCase) || p.Contains("iText", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(pdfRefs, r => r.Contains("CadMcp.Engineering", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(pdfRefs, r => r.Contains("CadMcp.Server", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(pdfRefs, r => r.Contains("RevitHost", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(pdfDoc.Descendants("Reference").Select(e => e.Attribute("Include")?.Value ?? ""), r => r.Contains("Revit", StringComparison.OrdinalIgnoreCase));

        // 3. No Python subprocess calls anywhere in src/CadMcp.Validation.Pdf
        var pdfSrcDir = Path.Combine(root, "src", "CadMcp.Validation.Pdf");
        foreach (var cs in Directory.EnumerateFiles(pdfSrcDir, "*.cs", SearchOption.AllDirectories))
        {
            var src = File.ReadAllText(cs);
            Assert.DoesNotContain("Process.Start", src, StringComparison.Ordinal);
            Assert.DoesNotContain("ProcessStartInfo", src, StringComparison.Ordinal);
            Assert.DoesNotContain("python.exe", src, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("python3", src, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("import fitz", src, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void FailClosed_OnMissingEmptyCorruptPdf()
    {
        Assert.Throws<FileNotFoundException>(() => PdfDocumentInspector.InspectFile(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".pdf")));
        Assert.Throws<InvalidDataException>(() => PdfDocumentInspector.InspectBytes([]));
        Assert.Throws<InvalidDataException>(() => PdfDocumentInspector.InspectBytes(Encoding.ASCII.GetBytes("not a pdf at all")));
        Assert.Throws<InvalidDataException>(() => PdfDocumentInspector.InspectBytes(Encoding.ASCII.GetBytes("%PDF-1.4\ntruncated")));
    }

    [Fact]
    public void Synthetic_Pdf008_Monochrome_And_ColouredStrokeFillText()
    {
        // Monochrome clean PDF: PASS
        var clean = BuildMinimalPdf(200, 150,
            "0 0 0 RG 0.567 w 20 50 m 120 50 l S\n" +
            "BT /F1 10 Tf 0 0 0 rg 40 90 Td (1350) Tj ET\n");
        var pClean = PdfDocumentInspector.InspectBytes(clean).Pages[0];
        Assert.Empty(PrintChecksValidator.ColourViolations(pClean));

        // Coloured stroke: FAIL
        var colStroke = BuildMinimalPdf(200, 150,
            "1 0 0 RG 0.567 w 20 50 m 120 50 l S\n");
        var vStroke = PrintChecksValidator.ColourViolations(PdfDocumentInspector.InspectBytes(colStroke).Pages[0]);
        Assert.Single(vStroke);
        Assert.Equal("vector_color", ValidationJson.GetOptionalString(vStroke[0], "kind"));

        // Coloured fill: FAIL
        var colFill = BuildMinimalPdf(200, 150,
            "0 0.5 1 rg 20 50 40 20 re f\n");
        var vFill = PrintChecksValidator.ColourViolations(PdfDocumentInspector.InspectBytes(colFill).Pages[0]);
        Assert.Single(vFill);
        Assert.Equal("vector_fill", ValidationJson.GetOptionalString(vFill[0], "kind"));

        // Coloured text: FAIL
        var colText = BuildMinimalPdf(200, 150,
            "BT /F1 10 Tf 0 0.6 0 rg 40 90 Td (2700) Tj ET\n");
        var vText = PrintChecksValidator.ColourViolations(PdfDocumentInspector.InspectBytes(colText).Pages[0]);
        Assert.Single(vText);
        Assert.Equal("text", ValidationJson.GetOptionalString(vText[0], "kind"));
        Assert.Equal("2700", ValidationJson.GetOptionalString(vText[0], "text"));
    }

    [Fact]
    public void Synthetic_Pdf009_Crossing_Underline_WhiteMaskOrder_And_Touching()
    {
        const double mm = PdfUnits.PtPerMm;
        // Page 100mm x 100mm: PDF y=0 at bottom, y=100*mm at top.
        // Place "1350" baseline at pdfY = 70*mm (approx top-left y = 26.5..30mm, height ~3.5mm at 14pt Helvetica)
        var textCmd = FormattableString.Invariant($"BT /F1 14 Tf 0 0 0 rg {20 * mm:F2} {70 * mm:F2} Td (1350) Tj ET\n");

        // 1. Vertical line crossing through center of "1350" -> FAIL
        var crossPdf = BuildMinimalPdf(100 * mm, 100 * mm,
            textCmd +
            FormattableString.Invariant($"0 0 0 RG 0.57 w {24 * mm:F2} {65 * mm:F2} m {24 * mm:F2} {80 * mm:F2} l S\n"));
        var cCross = PrintChecksValidator.TextCrossings(PdfDocumentInspector.InspectBytes(crossPdf).Pages[0]);
        Assert.Single(cCross);
        Assert.Equal("1350", ValidationJson.GetOptionalString(cCross[0], "text"));

        // 2. White mask drawn AFTER the crossing line covers text interior -> PASS
        var maskedAfter = BuildMinimalPdf(100 * mm, 100 * mm,
            FormattableString.Invariant($"0 0 0 RG 0.57 w {24 * mm:F2} {65 * mm:F2} m {24 * mm:F2} {80 * mm:F2} l S\n") +
            FormattableString.Invariant($"1 1 1 rg {18 * mm:F2} {68 * mm:F2} {16 * mm:F2} {8 * mm:F2} re f\n") +
            textCmd);
        Assert.Empty(PrintChecksValidator.TextCrossings(PdfDocumentInspector.InspectBytes(maskedAfter).Pages[0]));

        // 3. White mask drawn BEFORE the crossing line does NOT interrupt the line -> FAIL
        var maskedBefore = BuildMinimalPdf(100 * mm, 100 * mm,
            FormattableString.Invariant($"1 1 1 rg {18 * mm:F2} {68 * mm:F2} {16 * mm:F2} {8 * mm:F2} re f\n") +
            FormattableString.Invariant($"0 0 0 RG 0.57 w {24 * mm:F2} {65 * mm:F2} m {24 * mm:F2} {80 * mm:F2} l S\n") +
            textCmd);
        Assert.Single(PrintChecksValidator.TextCrossings(PdfDocumentInspector.InspectBytes(maskedBefore).Pages[0]));

        // 4. Own underline at baseline bottom covering >= 80% of width -> PASS
        var underline = BuildMinimalPdf(100 * mm, 100 * mm,
            textCmd +
            FormattableString.Invariant($"0 0 0 RG 0.57 w {19 * mm:F2} {70.3 * mm:F2} m {32 * mm:F2} {70.3 * mm:F2} l S\n"));
        Assert.Empty(PrintChecksValidator.TextCrossings(PdfDocumentInspector.InspectBytes(underline).Pages[0]));

        // 5. Line touching well below baseline (outside inset box) -> PASS
        var touchingBelow = BuildMinimalPdf(100 * mm, 100 * mm,
            textCmd +
            FormattableString.Invariant($"0 0 0 RG 0.57 w {18 * mm:F2} {68.5 * mm:F2} m {34 * mm:F2} {68.5 * mm:F2} l S\n"));
        Assert.Empty(PrintChecksValidator.TextCrossings(PdfDocumentInspector.InspectBytes(touchingBelow).Pages[0]));
    }

    [Fact]
    public void Synthetic_Pdf010_NonGostFont_And_Pdf011_OffSeriesHeight()
    {
        const double mm = PdfUnits.PtPerMm;
        // Font is Helvetica (not GOST), height at 17pt Helvetica cap (~4.3mm, off GOST series 3.5 / 5.0 by > 0.15mm)
        var pdf = BuildMinimalPdf(100 * mm, 100 * mm,
            FormattableString.Invariant($"BT /F1 17 Tf 0 0 0 rg {20 * mm:F2} {50 * mm:F2} Td (2700) Tj ET\n"));
        var page = PdfDocumentInspector.InspectBytes(pdf).Pages[0];
        var rules = PrintChecksValidator.PrintQualityRules(page).ToDictionary(r => ValidationJson.RequireString(r["rule"], "rule"));
        Assert.Equal("FAIL", ValidationJson.GetOptionalString(rules["PDF-010"], "status"));
        Assert.Equal("FAIL", ValidationJson.GetOptionalString(rules["PDF-011"], "status"));

        // Non-embedded standard font -> EmbeddedFonts["Helvetica"] == false
        Assert.True(page.EmbeddedFonts.ContainsKey("Helvetica"));
        Assert.False(page.EmbeddedFonts["Helvetica"]);
    }

    [Fact]
    public void Synthetic_ConcentricSquares_And_PenWidths()
    {
        const double mm = PdfUnits.PtPerMm;
        // Draw a 20mm x 20mm square centered at (40mm, 40mm) in top-left coords -> pdfY = 60mm
        // Square pdfX: 30..50mm, pdfY: 50..70mm; red stroke width 0.50mm
        var wPt = 0.50 * mm;
        var pdf = BuildMinimalPdf(100 * mm, 100 * mm,
            FormattableString.Invariant($"0.8 0.1 0.1 RG {wPt:F4} w {30 * mm:F2} {50 * mm:F2} {20 * mm:F2} {20 * mm:F2} re S\n"));
        var page = PdfDocumentInspector.InspectBytes(pdf).Pages[0];

        var centers = PrintChecksValidator.ConcentricSquares(page, new PdfRect(0, 0, 100 * mm, 100 * mm), sideMm: 20.0, tolMm: 0.6);
        Assert.Single(centers);
        Assert.InRange(Math.Abs(centers[0].CxMm - 40.0), 0, 0.1);
        Assert.InRange(Math.Abs(centers[0].CyMm - 40.0), 0, 0.1);

        var widths = PenWidthMeasurer.WidthsByColour(page);
        var matched = PenWidthMeasurer.Match(widths, (204, 26, 26), tol: 2);
        Assert.Single(matched);
        Assert.Equal(0.5, matched.Keys.Single(), precision: 3);
    }

    [Fact]
    public void Synthetic_PdfRegressionComparer_IdenticalAndModified_At100Dpi()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "cadmcp-pdf-cmp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            const double mm = PdfUnits.PtPerMm;
            var pdfA = Path.Combine(tmpDir, "a.pdf");
            var pdfB = Path.Combine(tmpDir, "b.pdf");
            var bytesA = BuildMinimalPdf(100 * mm, 80 * mm,
                FormattableString.Invariant($"0 0 0 RG 1 w {10 * mm:F2} {20 * mm:F2} m {90 * mm:F2} {20 * mm:F2} l S\n") +
                FormattableString.Invariant($"BT /F1 12 Tf 0 0 0 rg {15 * mm:F2} {50 * mm:F2} Td (RUN1) Tj ET\n"));
            var bytesB = BuildMinimalPdf(100 * mm, 80 * mm,
                FormattableString.Invariant($"0 0 0 RG 1 w {10 * mm:F2} {20 * mm:F2} m {90 * mm:F2} {20 * mm:F2} l S\n") +
                FormattableString.Invariant($"0 0 0 rg {30 * mm:F2} {30 * mm:F2} {40 * mm:F2} {20 * mm:F2} re f\n") +
                FormattableString.Invariant($"BT /F1 12 Tf 0 0 0 rg {15 * mm:F2} {50 * mm:F2} Td (RUN2) Tj ET\n"));
            File.WriteAllBytes(pdfA, bytesA);
            File.WriteAllBytes(pdfB, bytesB);

            var same = PdfRegressionComparer.ComparePdf(pdfA, pdfA);
            Assert.Equal(0, ValidationJson.GetOptionalInt64(same["texts"] as JsonObject, "only_a"));
            Assert.Equal(0, ValidationJson.GetOptionalInt64(same["segments"] as JsonObject, "only_a"));
            Assert.Equal(0, ValidationJson.GetOptionalInt64(same["pixels"] as JsonObject, "differing"));
            Assert.Equal(0.0, ValidationJson.GetOptionalDouble(same["pixels"] as JsonObject, "share"));

            var diff = PdfRegressionComparer.ComparePdf(pdfA, pdfB, "RUN1", "RUN2");
            // Run id normalized -> text matches, segment & raster differ
            Assert.Equal(0, ValidationJson.GetOptionalInt64(diff["texts"] as JsonObject, "only_a"));
            Assert.True(ValidationJson.GetOptionalInt64(diff["segments"] as JsonObject, "only_b") > 0);
            Assert.True(ValidationJson.GetOptionalInt64(diff["pixels"] as JsonObject, "differing") > 0);
            Assert.True(ValidationJson.GetOptionalDouble(diff["pixels"] as JsonObject, "share") > 0.05);
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    private static byte[] BuildMinimalPdf(double widthPt, double heightPt, string contentStream)
    {
        var contentBytes = Encoding.ASCII.GetBytes(contentStream);
        var objects = new List<byte[]>
        {
            Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            Encoding.ASCII.GetBytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            Encoding.ASCII.GetBytes(string.Format(
                CultureInfo.InvariantCulture,
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {0:F3} {1:F3}] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
                widthPt, heightPt)),
            Encoding.ASCII.GetBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
            Concat(
                Encoding.ASCII.GetBytes($"<< /Length {contentBytes.Length} >>\nstream\n"),
                contentBytes,
                Encoding.ASCII.GetBytes("\nendstream")),
        };

        using var ms = new MemoryStream();
        void WriteAscii(string s) => ms.Write(Encoding.ASCII.GetBytes(s));

        WriteAscii("%PDF-1.4\n");
        var offsets = new List<long> { 0 };
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(ms.Position);
            WriteAscii($"{i + 1} 0 obj\n");
            ms.Write(objects[i]);
            WriteAscii("\nendobj\n");
        }
        var xrefPos = ms.Position;
        WriteAscii($"xref\n0 {objects.Count + 1}\n");
        WriteAscii("0000000000 65535 f \n");
        for (var i = 1; i < offsets.Count; i++)
            WriteAscii($"{offsets[i]:D10} 00000 n \n");
        WriteAscii($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xrefPos}\n%%EOF\n");
        return ms.ToArray();
    }

    private static byte[] Concat(params byte[][] arrays)
    {
        var total = arrays.Sum(a => a.Length);
        var buf = new byte[total];
        var pos = 0;
        foreach (var a in arrays)
        {
            Buffer.BlockCopy(a, 0, buf, pos, a.Length);
            pos += a.Length;
        }
        return buf;
    }
}
