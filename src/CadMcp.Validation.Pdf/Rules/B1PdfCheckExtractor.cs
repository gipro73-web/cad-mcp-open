using System.Text.Json.Nodes;
using CadMcp.Validation.Common;
using CadMcp.Validation.Pdf.Core;

namespace CadMcp.Validation.Pdf.Rules;

/// <summary>
/// Extracts a <c>pdf_check</c> JSON structure directly from a raw PDF for B1
/// <see cref="CadMcp.Validation.Footing.KzhDrawingValidator"/>, replacing PyMuPDF extraction.
/// </summary>
public static class B1PdfCheckExtractor
{
    public static JsonObject Extract(string pdfPath)
    {
        var doc = PdfDocumentInspector.InspectFile(pdfPath);
        return FromInspected(doc);
    }

    public static JsonObject FromInspected(InspectedPdfDocument doc)
    {
        var pagesArr = new JsonArray();
        foreach (var p in doc.Pages)
        {
            var fontsArr = new JsonArray();
            foreach (var f in p.EmbeddedFonts.Keys)
                fontsArr.Add(f);

            var spansArr = new JsonArray();
            foreach (var sp in p.Spans)
            {
                var t = sp.Text.Trim();
                if (t.Length == 0) continue;
                spansArr.Add(new JsonObject
                {
                    ["text"] = t,
                    ["font"] = sp.Font,
                    ["size"] = ValidationJson.RoundEven(sp.SizePt, 2),
                    ["bbox_mm"] = new JsonArray
                    {
                        ValidationJson.RoundEven(PdfUnits.ToMm(sp.AccurateBox.X0), 1),
                        ValidationJson.RoundEven(PdfUnits.ToMm(sp.AccurateBox.Y0), 1),
                        ValidationJson.RoundEven(PdfUnits.ToMm(sp.AccurateBox.X1), 1),
                        ValidationJson.RoundEven(PdfUnits.ToMm(sp.AccurateBox.Y1), 1),
                    },
                });
            }

            pagesArr.Add(new JsonObject
            {
                ["page"] = p.PageNumber,
                ["size_mm"] = new JsonArray
                {
                    ValidationJson.RoundEven(p.WidthMm, 3),
                    ValidationJson.RoundEven(p.HeightMm, 3),
                },
                ["fonts"] = fontsArr,
                ["span_count"] = spansArr.Count,
                ["spans"] = spansArr,
            });
        }

        return new JsonObject
        {
            ["file"] = doc.FileName,
            ["sha256"] = doc.Sha256Hex,
            ["engine"] = "CadMcp.Validation.Pdf/PdfPig",
            ["pages"] = pagesArr,
        };
    }
}
