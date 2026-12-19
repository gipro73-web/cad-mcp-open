using System.Globalization;
using System.Text.Json.Nodes;
using CadMcp.Validation.Common;
using CadMcp.Validation.Pdf.Core;
using PDFtoImage;
using SkiaSharp;

namespace CadMcp.Validation.Pdf.Rules;

/// <summary>
/// Native .NET 10 port of <c>tools/live/regression_compare.py</c> (<c>pdf_facts</c> / <c>compare_pdf</c>):
/// compares two PDFs by page size, multiset of quantized text spans (0.05 mm), multiset of quantized
/// vector segments, and 100-dpi grayscale raster pixel diff share (threshold &gt; 32/255) rendered
/// cross-platform via PDFtoImage (MIT; PDFium Apache-2.0 + SkiaSharp MIT).
/// </summary>
public static class PdfRegressionComparer
{
    public const int RasterDpi = 100;
    public const int GrayDiffThreshold = 32;

    private static double QuantizeMm(double pt) =>
        ValidationJson.RoundEven(ValidationJson.RoundEven(PdfUnits.ToMm(pt) / 0.05, 0) * 0.05, 2);

    private static string Fmt(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    public sealed record PdfFacts(
        string Sha256,
        double[] SizeMm,
        Dictionary<string, int> Texts,
        Dictionary<string, int> Segments,
        int RasterWidth,
        int RasterHeight,
        byte[] GrayPixels);

    public static PdfFacts ExtractFacts(string pdfPath, string runId = "")
    {
        var doc = PdfDocumentInspector.InspectFile(pdfPath);
        if (doc.Pages.Count != 1)
        {
            throw new InvalidDataException(
                $"Single-sheet PDF regression comparison requires exactly 1 page, but '{Path.GetFileName(pdfPath)}' has {doc.Pages.Count} page(s).");
        }
        var page = doc.Pages[0];
        var texts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var sp in page.Spans)
        {
            var t = sp.Text.Trim();
            if (t.Length == 0) continue;
            if (!string.IsNullOrEmpty(runId))
                t = t.Replace(runId, "<run>", StringComparison.Ordinal);
            var key = $"{t}|{Fmt(QuantizeMm(sp.LooseBox.X0))},{Fmt(QuantizeMm(sp.LooseBox.Y0))},{Fmt(QuantizeMm(sp.LooseBox.X1))},{Fmt(QuantizeMm(sp.LooseBox.Y1))}";
            texts[key] = texts.GetValueOrDefault(key) + 1;
        }

        var segs = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var dr in page.Drawings)
        {
            var w = ValidationJson.RoundEven(PdfUnits.ToMm(dr.WidthPt), 3);
            foreach (var ln in dr.LineItems)
            {
                var p0 = (X: QuantizeMm(ln.X0), Y: QuantizeMm(ln.Y0));
                var p1 = (X: QuantizeMm(ln.X1), Y: QuantizeMm(ln.Y1));
                if (p1.X < p0.X || (p1.X == p0.X && p1.Y < p0.Y))
                    (p0, p1) = (p1, p0);
                var key = $"l|({Fmt(p0.X)},{Fmt(p0.Y)})-({Fmt(p1.X)},{Fmt(p1.Y)})|w={Fmt(w)}";
                segs[key] = segs.GetValueOrDefault(key) + 1;
            }
            foreach (var cb in dr.CurveItems)
            {
                var key = $"c|({Fmt(QuantizeMm(cb.X0))},{Fmt(QuantizeMm(cb.Y0))})-({Fmt(QuantizeMm(cb.X1))},{Fmt(QuantizeMm(cb.Y1))})|w={Fmt(w)}";
                segs[key] = segs.GetValueOrDefault(key) + 1;
            }
        }

        var (rw, rh, gray) = RenderGrayscalePage(pdfPath, pageIndex: 0, dpi: RasterDpi);
        return new PdfFacts(
            doc.Sha256Hex,
            [QuantizeMm(page.WidthPt), QuantizeMm(page.HeightPt)],
            texts,
            segs,
            rw,
            rh,
            gray);
    }

    public static (int Width, int Height, byte[] GrayPixels) RenderGrayscalePage(
        string pdfPath,
        int pageIndex = 0,
        int dpi = RasterDpi)
    {
        if (string.IsNullOrWhiteSpace(pdfPath) || !File.Exists(pdfPath))
            throw new FileNotFoundException($"PDF file not found: {pdfPath}", pdfPath);

        using var stream = File.OpenRead(pdfPath);
#pragma warning disable CA1416 // PDFtoImage supports Windows, Linux, and macOS (verified on win-x64 and linux-x64)
        using SKBitmap bmp = Conversion.ToImage(stream, page: pageIndex, options: new RenderOptions(Dpi: dpi));
#pragma warning restore CA1416
        var gray = new byte[bmp.Width * bmp.Height];
        var bytes = bmp.Bytes;
        var outIdx = 0;
        var isBgra = bmp.ColorType == SKColorType.Bgra8888;
        for (var i = 0; i + 3 < bytes.Length && outIdx < gray.Length; i += 4)
        {
            byte r, g, b;
            if (isBgra)
            {
                b = bytes[i];
                g = bytes[i + 1];
                r = bytes[i + 2];
            }
            else
            {
                r = bytes[i];
                g = bytes[i + 1];
                b = bytes[i + 2];
            }
            // Rec.601 luminance matching MuPDF csGRAY
            gray[outIdx++] = (byte)((77 * r + 150 * g + 29 * b) >> 8);
        }
        return (bmp.Width, bmp.Height, gray);
    }

    public static JsonObject ComparePdf(string pdfA, string pdfB, string runA = "", string runB = "")
    {
        var a = ExtractFacts(pdfA, runA);
        var b = ExtractFacts(pdfB, runB);

        static JsonObject DiffCounters(Dictionary<string, int> ca, Dictionary<string, int> cb)
        {
            var onlyA = new Dictionary<string, int>(StringComparer.Ordinal);
            var onlyB = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (k, va) in ca)
            {
                var diff = va - cb.GetValueOrDefault(k);
                if (diff > 0) onlyA[k] = diff;
            }
            foreach (var (k, vb) in cb)
            {
                var diff = vb - ca.GetValueOrDefault(k);
                if (diff > 0) onlyB[k] = diff;
            }

            var exA = new JsonArray();
            foreach (var k in onlyA.Keys.Take(8)) exA.Add(k);
            var exB = new JsonArray();
            foreach (var k in onlyB.Keys.Take(8)) exB.Add(k);

            return new JsonObject
            {
                ["count_a"] = ca.Values.Sum(),
                ["count_b"] = cb.Values.Sum(),
                ["only_a"] = onlyA.Values.Sum(),
                ["only_b"] = onlyB.Values.Sum(),
                ["examples_only_a"] = exA,
                ["examples_only_b"] = exB,
            };
        }

        JsonObject pixelsObj;
        if (a.RasterWidth == b.RasterWidth && a.RasterHeight == b.RasterHeight)
        {
            var diffPx = 0;
            var total = a.GrayPixels.Length;
            for (var i = 0; i < total; i++)
            {
                if (Math.Abs(a.GrayPixels[i] - b.GrayPixels[i]) > GrayDiffThreshold)
                    diffPx++;
            }
            pixelsObj = new JsonObject
            {
                ["size"] = new JsonArray { a.RasterWidth, a.RasterHeight },
                ["differing"] = diffPx,
                ["share"] = total > 0 ? ValidationJson.RoundEven((double)diffPx / total, 6) : 0.0,
                ["dpi"] = RasterDpi,
                ["threshold"] = GrayDiffThreshold,
            };
        }
        else
        {
            pixelsObj = new JsonObject
            {
                ["size_a"] = new JsonArray { a.RasterWidth, a.RasterHeight },
                ["size_b"] = new JsonArray { b.RasterWidth, b.RasterHeight },
                ["dpi"] = RasterDpi,
            };
        }

        return new JsonObject
        {
            ["sha256_a"] = a.Sha256,
            ["sha256_b"] = b.Sha256,
            ["size_mm_a"] = new JsonArray { a.SizeMm[0], a.SizeMm[1] },
            ["size_mm_b"] = new JsonArray { b.SizeMm[0], b.SizeMm[1] },
            ["texts"] = DiffCounters(a.Texts, b.Texts),
            ["segments"] = DiffCounters(a.Segments, b.Segments),
            ["pixels"] = pixelsObj,
            ["engine"] = "CadMcp.Validation.Pdf/PdfPig+PDFtoImage",
            ["comparison_note"] = "Exit 0 means comparison completed and produced a report; it does not mean drawings are identical or approved.",
        };
    }
}
