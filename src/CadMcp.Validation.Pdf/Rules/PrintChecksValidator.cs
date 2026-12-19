using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CadMcp.Validation.Common;
using CadMcp.Validation.Footing;
using CadMcp.Validation.Pdf.Core;

namespace CadMcp.Validation.Pdf.Rules;

/// <summary>
/// Pure .NET 10 port of <c>core/cadmcp/validation/print_checks.py</c>:
/// format- and scale-independent checks of a printed PDF sheet (<c>PDF-008..PDF-011</c>,
/// vector segments, monochrome colour check, text crossings, concentric squares, font findings,
/// and GOST 2.304 capital text heights).
/// </summary>
public static class PrintChecksValidator
{
    public static readonly double[] GostTextHeightsMm = [1.8, 2.5, 3.5, 5.0, 7.0, 10.0, 14.0];
    public const string CombiningUnderline = "\u0332";

    private static readonly Regex CapitalLabelRegex =
        new(@"^[0-9A-ZА-ЯЁ]+([-.=x×][0-9A-ZА-ЯЁ]+)*$", RegexOptions.Compiled);

    public static List<PdfSegment> Segments(InspectedPdfPage page)
    {
        var outList = new List<PdfSegment>();
        foreach (var dr in page.Drawings)
        {
            var w = PdfUnits.ToMm(dr.WidthPt);
            var col = dr.StrokeRgb;
            if (dr.Type == "f")
            {
                if (dr.FillRgb is null || dr.FillRgb.Value.MinChannel > 0.5)
                    continue;
                col = dr.FillRgb;
            }
            foreach (var ln in dr.LineItems)
                outList.Add(new PdfSegment(ln.X0, ln.Y0, ln.X1, ln.Y1, w, col, dr.SeqNo));
        }
        return outList;
    }

    public static List<JsonObject> ColourViolations(InspectedPdfPage page, double tol = 0.02)
    {
        var bad = new List<JsonObject>();
        foreach (var dr in page.Drawings)
        {
            if (dr.StrokeRgb is PdfRgb sc && sc.Spread > tol)
            {
                bad.Add(new JsonObject
                {
                    ["kind"] = "vector_color",
                    ["rgb"] = sc.ToRoundedJsonArray(3),
                    ["at_mm"] = new JsonArray
                    {
                        ValidationJson.RoundEven(PdfUnits.ToMm(dr.Rect.X0), 1),
                        ValidationJson.RoundEven(PdfUnits.ToMm(dr.Rect.Y0), 1),
                    },
                });
            }
            if (dr.FillRgb is PdfRgb fc && fc.Spread > tol)
            {
                bad.Add(new JsonObject
                {
                    ["kind"] = "vector_fill",
                    ["rgb"] = fc.ToRoundedJsonArray(3),
                    ["at_mm"] = new JsonArray
                    {
                        ValidationJson.RoundEven(PdfUnits.ToMm(dr.Rect.X0), 1),
                        ValidationJson.RoundEven(PdfUnits.ToMm(dr.Rect.Y0), 1),
                    },
                });
            }
        }

        foreach (var sp in page.Spans)
        {
            var t = sp.Text.Trim();
            if (t.Length == 0) continue;
            if (sp.Color.Spread > tol)
            {
                bad.Add(new JsonObject
                {
                    ["kind"] = "text",
                    ["text"] = t,
                    ["rgb"] = sp.Color.ToRoundedJsonArray(3),
                });
            }
        }
        return bad;
    }

    internal static bool SegmentHitsRect(
        double x0, double y0, double x1, double y1,
        double rx0, double ry0, double rx1, double ry1)
    {
        var t0 = 0.0;
        var t1 = 1.0;
        var dx = x1 - x0;
        var dy = y1 - y0;
        ReadOnlySpan<(double P, double Q)> edges =
        [
            (-dx, x0 - rx0),
            (dx, rx1 - x0),
            (-dy, y0 - ry0),
            (dy, ry1 - y0),
        ];
        foreach (var (p, q) in edges)
        {
            if (Math.Abs(p) < 1e-12)
            {
                if (q <= 0.0) return false;
                continue;
            }
            var t = q / p;
            if (p < 0.0)
            {
                if (t > t1) return false;
                if (t > t0) t0 = t;
            }
            else
            {
                if (t < t0) return false;
                if (t < t1) t1 = t;
            }
        }
        return t1 - t0 > 1e-6;
    }

    private static List<PdfWhiteMask> WhiteMasks(InspectedPdfPage page)
    {
        var masks = new List<PdfWhiteMask>();
        foreach (var dr in page.Drawings)
        {
            if (dr.FillRgb is PdfRgb fc && fc.MinChannel > 0.95 && (dr.Type == "f" || dr.Type == "fs"))
                masks.Add(new PdfWhiteMask(dr.SeqNo, dr.Rect));
        }
        return masks;
    }

    public static List<JsonObject> TextCrossings(InspectedPdfPage page, double insetRatio = 0.18, double minLenMm = 0.6)
    {
        var minLenPt = minLenMm * PdfUnits.PtPerMm;
        var segs = Segments(page).Where(s => double.Hypot(s.X1 - s.X0, s.Y1 - s.Y0) >= minLenPt).ToList();
        var masks = WhiteMasks(page);
        var hits = new List<JsonObject>();

        foreach (var sp in page.Spans)
        {
            var t = sp.Text.Trim();
            if (t.Length == 0) continue;

            var x0 = sp.AccurateBox.X0;
            var y0 = sp.AccurateBox.Y0;
            var x1 = sp.AccurateBox.X1;
            var y1 = sp.AccurateBox.Y1;
            var h = Math.Min(x1 - x0, y1 - y0);
            var ins = h * insetRatio;
            var rx0 = x0 + ins;
            var ry0 = y0 + ins;
            var rx1 = x1 - ins;
            var ry1 = y1 - ins;
            if (rx1 <= rx0 || ry1 <= ry0) continue;

            var horizontalText = (x1 - x0) >= (y1 - y0);
            foreach (var s in segs)
            {
                if (!SegmentHitsRect(s.X0, s.Y0, s.X1, s.Y1, rx0, ry0, rx1, ry1))
                    continue;

                // Interrupted by a white mask drawn after the line (opaque text background, GOST 2.307)
                var masked = false;
                foreach (var m in masks)
                {
                    if (m.SeqNo > s.SeqNo &&
                        m.Rect.X0 <= rx0 && m.Rect.Y0 <= ry0 &&
                        m.Rect.X1 >= rx1 && m.Rect.Y1 >= ry1)
                    {
                        masked = true;
                        break;
                    }
                }
                if (masked) continue;

                // Own underline (horizontal text) / its rotated equivalent (vertical text)
                if (horizontalText &&
                    Math.Abs(s.Y1 - s.Y0) < 0.1 * PdfUnits.PtPerMm &&
                    Math.Min(s.Y0, s.Y1) > y1 - (y1 - y0) * 0.25 &&
                    Math.Abs(s.X1 - s.X0) >= 0.8 * (x1 - x0))
                {
                    continue;
                }
                if (!horizontalText &&
                    Math.Abs(s.X1 - s.X0) < 0.1 * PdfUnits.PtPerMm &&
                    Math.Max(s.X0, s.X1) < x0 + (x1 - x0) * 0.25 &&
                    Math.Abs(s.Y1 - s.Y0) >= 0.8 * (y1 - y0))
                {
                    continue;
                }

                hits.Add(new JsonObject
                {
                    ["text"] = t,
                    ["at_mm"] = new JsonArray
                    {
                        ValidationJson.RoundEven(PdfUnits.ToMm(x0), 1),
                        ValidationJson.RoundEven(PdfUnits.ToMm(y0), 1),
                    },
                    ["line_width_mm"] = ValidationJson.RoundEven(s.WidthMm, 2),
                });
                break;
            }
        }
        return hits;
    }

    public static List<(double CxMm, double CyMm)> ConcentricSquares(
        InspectedPdfPage page,
        PdfRect region,
        double sideMm,
        double tolMm = 0.6)
    {
        var side = sideMm * PdfUnits.PtPerMm;
        var tol = tolMm * PdfUnits.PtPerMm;
        var hs = new List<(double Cx, double Y)>();
        var vs = new List<(double X, double Cy)>();

        foreach (var s in Segments(page))
        {
            if (!(region.X0 <= Math.Min(s.X0, s.X1) && Math.Max(s.X0, s.X1) <= region.X1 &&
                  region.Y0 <= Math.Min(s.Y0, s.Y1) && Math.Max(s.Y0, s.Y1) <= region.Y1))
            {
                continue;
            }
            if (Math.Abs(s.Y1 - s.Y0) < 0.05 * PdfUnits.PtPerMm && Math.Abs(Math.Abs(s.X1 - s.X0) - side) <= tol)
                hs.Add(((s.X0 + s.X1) * 0.5, s.Y0));
            else if (Math.Abs(s.X1 - s.X0) < 0.05 * PdfUnits.PtPerMm && Math.Abs(Math.Abs(s.Y1 - s.Y0) - side) <= tol)
                vs.Add((s.X0, (s.Y0 + s.Y1) * 0.5));
        }

        var found = new List<(double CxMm, double CyMm)>();
        foreach (var (cx, top) in hs)
        {
            foreach (var (cx2, bot) in hs)
            {
                if (Math.Abs(cx - cx2) <= tol && Math.Abs((bot - top) - side) <= tol)
                {
                    var cy = (top + bot) * 0.5;
                    var left = vs.Any(v => Math.Abs(v.X - (cx - side * 0.5)) <= tol && Math.Abs(v.Cy - cy) <= tol);
                    var right = vs.Any(v => Math.Abs(v.X - (cx + side * 0.5)) <= tol && Math.Abs(v.Cy - cy) <= tol);
                    if (left && right)
                    {
                        var c = (ValidationJson.RoundEven(PdfUnits.ToMm(cx), 1), ValidationJson.RoundEven(PdfUnits.ToMm(cy), 1));
                        if (!found.Contains(c))
                            found.Add(c);
                    }
                }
            }
        }
        return found;
    }

    public static (List<JsonObject> Other, List<JsonObject> AdskUnderline) FontFindings(
        InspectedPdfPage page,
        string fontPart = "GOST")
    {
        var other = new List<JsonObject>();
        var adskUnderline = new List<JsonObject>();

        foreach (var sp in page.Spans)
        {
            if (string.IsNullOrWhiteSpace(sp.Text)) continue;
            if (sp.Font.Contains(fontPart, StringComparison.Ordinal)) continue;

            var item = new JsonObject
            {
                ["text"] = sp.Text.Trim().Replace(CombiningUnderline, "", StringComparison.Ordinal),
                ["font"] = sp.Font,
                ["at_mm"] = new JsonArray
                {
                    ValidationJson.RoundEven(PdfUnits.ToMm(sp.AccurateBox.X0), 1),
                    ValidationJson.RoundEven(PdfUnits.ToMm(sp.AccurateBox.Y0), 1),
                },
            };
            if (sp.Text.Contains(CombiningUnderline, StringComparison.Ordinal))
                adskUnderline.Add(item);
            else
                other.Add(item);
        }
        return (other, adskUnderline);
    }

    public static List<(string Text, double HeightMm, double AtXMm, double AtYMm)> TextHeights(InspectedPdfPage page)
    {
        var outList = new List<(string, double, double, double)>();
        foreach (var sp in page.Spans)
        {
            var t = sp.Text.Trim();
            if (t.Length == 0 || !CapitalLabelRegex.IsMatch(t))
                continue;
            var spanH = Math.Abs(sp.DirX) >= Math.Abs(sp.DirY)
                ? sp.AccurateBox.Height
                : sp.AccurateBox.Width;
            outList.Add((
                t,
                ValidationJson.RoundEven(PdfUnits.ToMm(spanH), 2),
                ValidationJson.RoundEven(PdfUnits.ToMm(sp.AccurateBox.X0), 1),
                ValidationJson.RoundEven(PdfUnits.ToMm(sp.AccurateBox.Y0), 1)));
        }
        return outList;
    }

    public static List<JsonObject> PrintQualityRules(InspectedPdfPage page, JsonObject? profile = null)
    {
        var docObj = profile?["documentation"] as JsonObject;
        var pcfg = docObj?["print_checks"] as JsonObject;

        var colourTol = ValidationJson.GetOptionalDouble(pcfg, "colour_tolerance") ?? 0.02;
        var insetRatio = ValidationJson.GetOptionalDouble(pcfg, "crossing_inset_ratio") ?? 0.18;
        var minLenMm = ValidationJson.GetOptionalDouble(pcfg, "crossing_min_len_mm") ?? 0.6;
        var fontPart = ValidationJson.GetOptionalString(pcfg, "font_family_part") ?? "GOST";
        var hTol = ValidationJson.GetOptionalDouble(pcfg, "text_height_tolerance_mm") ?? 0.15;

        double[] series = GostTextHeightsMm;
        if (pcfg?["text_heights_mm"] is JsonArray arr && arr.Count > 0)
        {
            var parsed = new List<double>(arr.Count);
            foreach (var n in arr)
            {
                if (ValidationJson.TryGetDouble(n, out var v))
                    parsed.Add(v);
            }
            if (parsed.Count > 0) series = [.. parsed];
        }

        var outRules = new List<JsonObject>(4);

        var col = ColourViolations(page, colourTol);
        var colActual = new JsonArray();
        foreach (var item in col.Take(10)) colActual.Add(item);
        outRules.Add(KzhPadFootingValidator.MakeRule(
            "PDF-008",
            "monochrome print: every stroke, fill and text is black/grey",
            col.Count == 0 ? "PASS" : "FAIL",
            "no coloured vectors or texts",
            colActual,
            "PdfPig drawings + span colours"));

        var cross = TextCrossings(page, insetRatio, minLenMm);
        var crossActual = new JsonArray();
        foreach (var item in cross.Take(20)) crossActual.Add(item);
        outRules.Add(KzhPadFootingValidator.MakeRule(
            "PDF-009",
            "no printed text is crossed by a line (own underline excepted)",
            cross.Count == 0 ? "PASS" : "FAIL",
            new JsonArray(),
            crossActual,
            "glyph-accurate boxes shrunk by the inset ratio vs visible vector segments (white masks excluded)"));

        var (other, adskU) = FontFindings(page, fontPart);
        var otherArr = new JsonArray();
        foreach (var item in other.Take(10)) otherArr.Add(item);
        var adskArr = new JsonArray();
        foreach (var item in adskU.Take(10)) adskArr.Add(item);
        outRules.Add(KzhPadFootingValidator.MakeRule(
            "PDF-010",
            "all texts in the GOST font (ADSK combining-underline headers reported separately)",
            other.Count == 0 ? "PASS" : "FAIL",
            fontPart,
            new JsonObject
            {
                ["other_fonts"] = otherArr,
                ["adsk_combining_underline_fallback"] = adskArr,
            },
            "PdfPig span fonts"));

        var hs = TextHeights(page);
        var off = new JsonArray();
        var hist = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (text, hMm, xMm, yMm) in hs)
        {
            var nearest = series[0];
            var minDist = Math.Abs(hMm - nearest);
            for (var i = 1; i < series.Length; i++)
            {
                var d = Math.Abs(hMm - series[i]);
                if (d < minDist)
                {
                    minDist = d;
                    nearest = series[i];
                }
            }
            var key = FormatDecimalFloat(nearest);
            hist[key] = hist.GetValueOrDefault(key) + 1;
            if (minDist > hTol && off.Count < 10)
            {
                off.Add(new JsonObject
                {
                    ["text"] = text,
                    ["height_mm"] = hMm,
                    ["at_mm"] = new JsonArray { xMm, yMm },
                });
            }
        }
        var histObj = new JsonObject();
        foreach (var kv in hist) histObj[kv.Key] = kv.Value;

        var seriesArr = new JsonArray();
        foreach (var g in series) seriesArr.Add(g);

        var hStatus = hs.Count == 0 ? "UNKNOWN" : (off.Count == 0 ? "PASS" : "FAIL");
        outRules.Add(KzhPadFootingValidator.MakeRule(
            "PDF-011",
            $"capital heights of labels on the GOST 2.304 series (+-{FormatDecimalFloat(hTol)} mm)",
            hStatus,
            seriesArr,
            new JsonObject
            {
                ["histogram"] = histObj,
                ["off_series"] = off,
            },
            "glyph-accurate boxes across the text direction"));

        return outRules;
    }

    private static string FormatDecimalFloat(double v)
    {
        if (Math.Abs(v - Math.Round(v)) < 1e-12)
            return Math.Round(v).ToString("0.0", CultureInfo.InvariantCulture);
        return v.ToString("G", CultureInfo.InvariantCulture);
    }
}
