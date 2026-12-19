using System.Globalization;
using System.Text.Json.Nodes;
using CadMcp.Validation.Common;
using CadMcp.Validation.Pdf.Core;

namespace CadMcp.Validation.Pdf.Rules;

/// <summary>
/// Native .NET 10 port of <c>tools/live/b21_pens.py</c> (<c>widths_by_colour</c> and <c>match</c>)
/// for measuring Revit calibration PDF stroke widths grouped by stroke RGB colour (length-weighted).
/// </summary>
public static class PenWidthMeasurer
{
    public static Dictionary<(int R, int G, int B), Dictionary<double, double>> WidthsByColour(string pdfPath)
    {
        var doc = PdfDocumentInspector.InspectFile(pdfPath);
        return WidthsByColour(doc.Pages[0]);
    }

    public static Dictionary<(int R, int G, int B), Dictionary<double, double>> WidthsByColour(InspectedPdfPage page)
    {
        var acc = new Dictionary<(int R, int G, int B), Dictionary<double, double>>();
        foreach (var dr in page.Drawings)
        {
            if (dr.StrokeRgb is null) continue;
            var key = dr.StrokeRgb.Value.ToByteTuple();
            var wMm = ValidationJson.RoundEven(PdfUnits.ToMm(dr.WidthPt), 3);

            double len = 0.0;
            foreach (var ln in dr.LineItems) len += ln.LengthPt;
            foreach (var cb in dr.CurveItems) len += cb.ChordLengthPt;

            if (!acc.TryGetValue(key, out var widths))
            {
                widths = new Dictionary<double, double>();
                acc[key] = widths;
            }
            widths[wMm] = widths.GetValueOrDefault(wMm) + len;
        }
        return acc;
    }

    public static Dictionary<double, double> Match(
        IReadOnlyDictionary<(int R, int G, int B), Dictionary<double, double>> acc,
        (int R, int G, int B) rgb,
        int tol = 2)
    {
        var hits = new Dictionary<double, double>();
        foreach (var (k, widths) in acc)
        {
            if (Math.Abs(k.R - rgb.R) <= tol &&
                Math.Abs(k.G - rgb.G) <= tol &&
                Math.Abs(k.B - rgb.B) <= tol)
            {
                foreach (var (w, len) in widths)
                    hits[w] = hits.GetValueOrDefault(w) + len;
            }
        }
        return hits;
    }

    public static JsonObject ToJsonReport(string pdfPath)
    {
        var acc = WidthsByColour(pdfPath);
        var colors = new JsonArray();
        foreach (var kv in acc.OrderByDescending(x => x.Value.Values.Sum()))
        {
            var widthsObj = new JsonObject();
            double? dominant = null;
            foreach (var wv in kv.Value.OrderByDescending(x => x.Value))
            {
                dominant ??= wv.Key;
                widthsObj[wv.Key.ToString("G", CultureInfo.InvariantCulture)] = ValidationJson.RoundEven(wv.Value, 1);
            }
            colors.Add(new JsonObject
            {
                ["rgb"] = new JsonArray { kv.Key.R, kv.Key.G, kv.Key.B },
                ["dominant_width_mm"] = dominant,
                ["length_by_width"] = widthsObj,
            });
        }
        return new JsonObject
        {
            ["file"] = Path.GetFileName(pdfPath),
            ["colours"] = colors,
        };
    }
}
