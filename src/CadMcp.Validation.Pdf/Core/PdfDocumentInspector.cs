using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CadMcp.Validation.TagParams;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Exceptions;
using UglyToad.PdfPig.Tokens;

namespace CadMcp.Validation.Pdf.Core;

public sealed record InspectedPdfPage(
    int PageNumber,
    double WidthPt,
    double HeightPt,
    IReadOnlyDictionary<string, bool> EmbeddedFonts,
    IReadOnlyList<PdfDrawing> Drawings,
    IReadOnlyList<PdfLine> Lines,
    IReadOnlyList<PdfSpan> Spans,
    IReadOnlyList<PdfLetterInfo> Letters)
{
    public double WidthMm => PdfUnits.ToMm(WidthPt);
    public double HeightMm => PdfUnits.ToMm(HeightPt);

    public string GetFullText()
    {
        var sb = new StringBuilder();
        foreach (var line in Lines)
        {
            var t = line.Text.Trim();
            if (t.Length == 0) continue;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(t);
        }
        return sb.ToString();
    }

    public string GetTextInRect(PdfRect clip)
    {
        var sb = new StringBuilder();
        foreach (var line in Lines)
        {
            var lineSb = new StringBuilder();
            foreach (var sp in line.Spans)
            {
                if (!sp.AccurateBox.Intersects(clip)) continue;
                var anyInside = false;
                var spSb = new StringBuilder();
                foreach (var ch in sp.Letters)
                {
                    // Include glyph if its center or accurate box overlaps the clip rect
                    var cx = (ch.AccurateBox.X0 + ch.AccurateBox.X1) * 0.5;
                    var cy = (ch.AccurateBox.Y0 + ch.AccurateBox.Y1) * 0.5;
                    if (clip.ContainsPoint(cx, cy) || ch.AccurateBox.Intersects(clip))
                    {
                        spSb.Append(ch.Value);
                        anyInside = true;
                    }
                }
                if (anyInside)
                {
                    lineSb.Append(spSb);
                }
            }
            var t = lineSb.ToString().Trim();
            if (t.Length > 0)
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(t);
            }
        }
        return sb.ToString();
    }

    public IReadOnlyList<PdfSpan> GetSpansInRect(PdfRect clip)
    {
        var result = new List<PdfSpan>();
        foreach (var sp in Spans)
        {
            if (!sp.AccurateBox.Intersects(clip)) continue;
            var inside = sp.Letters.Where(ch =>
            {
                var cx = (ch.AccurateBox.X0 + ch.AccurateBox.X1) * 0.5;
                var cy = (ch.AccurateBox.Y0 + ch.AccurateBox.Y1) * 0.5;
                return clip.ContainsPoint(cx, cy) || ch.AccurateBox.Intersects(clip);
            }).ToList();
            if (inside.Count == 0) continue;
            var text = string.Concat(inside.Select(x => x.Value));
            if (string.IsNullOrWhiteSpace(text)) continue;
            var acc = PdfDocumentInspector.UnionBoxes(inside, loose: false);
            var loose = PdfDocumentInspector.UnionBoxes(inside, loose: true);
            result.Add(sp with { Text = text, AccurateBox = acc, LooseBox = loose, Letters = inside });
        }
        return result;
    }
}

public sealed record InspectedPdfDocument(
    string FileName,
    string Sha256Hex,
    IReadOnlyList<InspectedPdfPage> Pages)
{
    public TagParamsValidator.WordsLinesInput ExtractWordsAndLines()
    {
        var words = new List<string>();
        var lines = new List<string>();
        foreach (var page in Pages)
        {
            foreach (var line in page.Lines)
            {
                var lineTokens = SplitWords(line.Text);
                if (lineTokens.Count == 0) continue;
                words.AddRange(lineTokens);
                lines.Add(string.Join(" ", lineTokens));
            }
        }
        return new TagParamsValidator.WordsLinesInput(words, lines);
    }

    private static List<string> SplitWords(string text)
    {
        var outList = new List<string>();
        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        foreach (var p in parts)
        {
            if (p.Length > 0)
                outList.Add(p);
        }
        return outList;
    }
}

/// <summary>
/// Cross-platform pure .NET PDF document inspector backed by PdfPig (Apache-2.0).
/// Fails closed on missing, empty, encrypted, or corrupt PDF files.
/// </summary>
public static class PdfDocumentInspector
{
    private static readonly Regex SubsetPrefixRegex = new("^[A-Z]{6}\\+", RegexOptions.Compiled);

    public static InspectedPdfDocument InspectFile(string pdfPath)
    {
        if (string.IsNullOrWhiteSpace(pdfPath) || !File.Exists(pdfPath))
            throw new FileNotFoundException($"PDF file not found: {pdfPath}", pdfPath);

        var bytes = File.ReadAllBytes(pdfPath);
        return InspectBytes(bytes, Path.GetFileName(pdfPath));
    }

    public static InspectedPdfDocument InspectBytes(byte[] pdfBytes, string? fileName = null)
    {
        if (pdfBytes is null || pdfBytes.Length == 0)
            throw new InvalidDataException("PDF file is empty.");

        var sha256 = Convert.ToHexString(SHA256.HashData(pdfBytes)).ToLowerInvariant();
        try
        {
            using var doc = PdfDocument.Open(pdfBytes);
            if (doc.NumberOfPages <= 0)
                throw new InvalidDataException("PDF document contains no pages.");

            var pages = new List<InspectedPdfPage>(doc.NumberOfPages);
            for (var pno = 1; pno <= doc.NumberOfPages; pno++)
            {
                var page = doc.GetPage(pno);
                pages.Add(InspectPage(doc, page));
            }
            return new InspectedPdfDocument(fileName ?? "memory.pdf", sha256, pages);
        }
        catch (PdfDocumentEncryptedException ex)
        {
            throw new InvalidDataException($"PDF document is encrypted and cannot be inspected without credentials: {ex.Message}", ex);
        }
        catch (PdfDocumentFormatException ex)
        {
            throw new InvalidDataException($"PDF document is malformed or corrupt: {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is not InvalidDataException and not FileNotFoundException and not IOException)
        {
            throw new InvalidDataException($"Failed to inspect PDF document '{fileName ?? "memory.pdf"}': {ex.Message}", ex);
        }
    }

    private static InspectedPdfPage InspectPage(PdfDocument doc, Page page)
    {
        var w = page.Width;
        var h = page.Height;

        var embeddedFonts = new Dictionary<string, bool>(StringComparer.Ordinal);
        CollectEmbeddedFonts(doc, page.Dictionary, embeddedFonts, new HashSet<IndirectReference>());

        var drawings = ExtractDrawings(page, h);
        var letters = ExtractLetters(page, h);
        var lines = GroupLinesAndSpans(letters);
        var spans = lines.SelectMany(l => l.Spans).ToList();

        return new InspectedPdfPage(page.Number, w, h, embeddedFonts, drawings, lines, spans, letters);
    }

    private static IToken? Resolve(PdfDocument doc, IToken? token)
    {
        var guard = 0;
        while (token is IndirectReferenceToken r && guard++ < 16)
            token = doc.Structure.GetObject(r.Data)?.Data;
        return token;
    }

    private static void CollectEmbeddedFonts(
        PdfDocument doc,
        DictionaryToken ownerDict,
        Dictionary<string, bool> result,
        HashSet<IndirectReference> seenXObj)
    {
        if (!ownerDict.Data.TryGetValue(NameToken.Resources.Data, out var resTok))
            return;
        if (Resolve(doc, resTok) is not DictionaryToken res)
            return;

        if (res.Data.TryGetValue(NameToken.Font.Data, out var fontTok) &&
            Resolve(doc, fontTok) is DictionaryToken fonts)
        {
            foreach (var kv in fonts.Data)
            {
                if (Resolve(doc, kv.Value) is DictionaryToken fd)
                {
                    var baseName = fd.Data.TryGetValue(NameToken.BaseFont.Data, out var bfTok) &&
                                   Resolve(doc, bfTok) is NameToken bf
                        ? bf.Data
                        : kv.Key;
                    var hasStream = HasEmbeddedFontProgram(doc, fd);
                    if (result.TryGetValue(baseName, out var prev))
                        result[baseName] = prev || hasStream;
                    else
                        result[baseName] = hasStream;
                }
            }
        }

        if (res.Data.TryGetValue("XObject", out var xobjTok) &&
            Resolve(doc, xobjTok) is DictionaryToken xobjs)
        {
            foreach (var kv in xobjs.Data)
            {
                if (kv.Value is IndirectReferenceToken r && !seenXObj.Add(r.Data))
                    continue;
                if (Resolve(doc, kv.Value) is StreamToken st &&
                    st.StreamDictionary.Data.TryGetValue(NameToken.Subtype.Data, out var sub) &&
                    Resolve(doc, sub) is NameToken subName &&
                    string.Equals(subName.Data, "Form", StringComparison.Ordinal))
                {
                    CollectEmbeddedFonts(doc, st.StreamDictionary, result, seenXObj);
                }
            }
        }
    }

    private static bool HasEmbeddedFontProgram(PdfDocument doc, DictionaryToken fontDict)
    {
        if (fontDict.Data.TryGetValue(NameToken.FontDescriptor.Data, out var dTok) &&
            Resolve(doc, dTok) is DictionaryToken desc &&
            HasFontFileStream(doc, desc))
        {
            return true;
        }

        if (fontDict.Data.TryGetValue(NameToken.DescendantFonts.Data, out var arrTok) &&
            Resolve(doc, arrTok) is ArrayToken arr)
        {
            foreach (var item in arr.Data)
            {
                if (Resolve(doc, item) is DictionaryToken cidFont &&
                    cidFont.Data.TryGetValue(NameToken.FontDescriptor.Data, out var cdTok) &&
                    Resolve(doc, cdTok) is DictionaryToken cdesc &&
                    HasFontFileStream(doc, cdesc))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasFontFileStream(PdfDocument doc, DictionaryToken desc)
    {
        foreach (var key in new[] { NameToken.FontFile.Data, NameToken.FontFile2.Data, NameToken.FontFile3.Data })
        {
            if (desc.Data.TryGetValue(key, out var tok) &&
                Resolve(doc, tok) is StreamToken st &&
                st.Data.Length > 0)
            {
                return true;
            }
        }
        return false;
    }

    private static List<PdfDrawing> ExtractDrawings(Page page, double pageHeightPt)
    {
        var drawings = new List<PdfDrawing>();
        var seq = 0;
        foreach (var path in page.Paths)
        {
            if (!path.IsStroked && !path.IsFilled)
            {
                seq++;
                continue;
            }

            var type = (path.IsFilled, path.IsStroked) switch
            {
                (true, true) => "fs",
                (true, false) => "f",
                _ => "s",
            };

            var lineItems = new List<PdfLineItem>();
            var curveItems = new List<PdfCurveItem>();
            var hasBounds = false;
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;

            void Track(double x, double y)
            {
                hasBounds = true;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }

            foreach (var subpath in path)
            {
                PdfPoint? cur = null;
                PdfPoint? start = null;
                foreach (var cmd in subpath.Commands)
                {
                    switch (cmd)
                    {
                        case PdfSubpath.Move m:
                            cur = start = m.Location;
                            Track(m.Location.X, pageHeightPt - m.Location.Y);
                            break;
                        case PdfSubpath.Line ln:
                        {
                            var x0 = ln.From.X;
                            var y0 = pageHeightPt - ln.From.Y;
                            var x1 = ln.To.X;
                            var y1 = pageHeightPt - ln.To.Y;
                            Track(x0, y0);
                            Track(x1, y1);
                            lineItems.Add(new PdfLineItem(x0, y0, x1, y1));
                            cur = ln.To;
                            break;
                        }
                        case PdfSubpath.CubicBezierCurve cb:
                        {
                            var x0 = cb.StartPoint.X;
                            var y0 = pageHeightPt - cb.StartPoint.Y;
                            var x1 = cb.EndPoint.X;
                            var y1 = pageHeightPt - cb.EndPoint.Y;
                            Track(x0, y0);
                            Track(cb.FirstControlPoint.X, pageHeightPt - cb.FirstControlPoint.Y);
                            Track(cb.SecondControlPoint.X, pageHeightPt - cb.SecondControlPoint.Y);
                            Track(x1, y1);
                            curveItems.Add(new PdfCurveItem(x0, y0, x1, y1));
                            cur = cb.EndPoint;
                            break;
                        }
                        case PdfSubpath.Close:
                            if (cur is not null && start is not null &&
                                double.Hypot(start.Value.X - cur.Value.X, start.Value.Y - cur.Value.Y) > 1e-6)
                            {
                                var x0 = cur.Value.X;
                                var y0 = pageHeightPt - cur.Value.Y;
                                var x1 = start.Value.X;
                                var y1 = pageHeightPt - start.Value.Y;
                                Track(x0, y0);
                                Track(x1, y1);
                                lineItems.Add(new PdfLineItem(x0, y0, x1, y1));
                            }
                            cur = start;
                            break;
                    }
                }
            }

            if (!hasBounds && path.GetBoundingRectangle() is PdfRectangle pr)
            {
                var r = PdfRect.FromPdfPigRect(pr, pageHeightPt);
                minX = r.X0;
                minY = r.Y0;
                maxX = r.X1;
                maxY = r.Y1;
                hasBounds = true;
            }

            var rect = hasBounds ? new PdfRect(minX, minY, maxX, maxY) : PdfRect.Empty;
            var strokeRgb = path.IsStroked ? PdfRgb.FromPdfPigColor(path.StrokeColor) : null;
            var fillRgb = path.IsFilled ? PdfRgb.FromPdfPigColor(path.FillColor) : null;

            drawings.Add(new PdfDrawing(seq, type, rect, path.IsStroked ? path.LineWidth : 0.0, strokeRgb, fillRgb, lineItems, curveItems));
            seq++;
        }
        return drawings;
    }

    private static List<PdfLetterInfo> ExtractLetters(Page page, double pageHeightPt)
    {
        var result = new List<PdfLetterInfo>(page.Letters.Count);
        var idx = 0;
        foreach (var l in page.Letters)
        {
            if (string.IsNullOrEmpty(l.Value))
            {
                idx++;
                continue;
            }

            var (dx, dy) = GetDirectionTopLeft(l);
            var startX = l.StartBaseLine.X;
            var startY = pageHeightPt - l.StartBaseLine.Y;
            var endX = l.EndBaseLine.X;
            var endY = pageHeightPt - l.EndBaseLine.Y;

            var alongStart = startX * dx + startY * dy;
            var alongEnd = endX * dx + endY * dy;
            if (alongEnd < alongStart)
                (alongStart, alongEnd) = (alongEnd, alongStart);
            var perp = -startX * dy + startY * dx;

            var accBox = PdfRect.FromPdfPigRect(l.BoundingBox, pageHeightPt);
            var looseRaw = PdfRect.FromPdfPigRect(l.GlyphRectangleLoose, pageHeightPt);
            var looseBox = looseRaw.IsEmpty ? accBox : looseRaw.Union(accBox);

            var rawFont = !string.IsNullOrEmpty(l.FontName) ? l.FontName : (l.FontDetails?.Name ?? "");
            var cleanFont = SubsetPrefixRegex.Replace(rawFont, "");
            var sizePt = l.PointSize > 0 ? l.PointSize : l.FontSize;
            var rgb = PdfRgb.FromPdfPigColor(l.FillColor ?? l.Color) ?? new PdfRgb(0, 0, 0);

            result.Add(new PdfLetterInfo(
                idx,
                l.TextSequence,
                l.Value,
                cleanFont,
                sizePt,
                rgb,
                accBox,
                looseBox,
                dx,
                dy,
                alongStart,
                alongEnd,
                perp));
            idx++;
        }
        return result;
    }

    private static (double Dx, double Dy) GetDirectionTopLeft(Letter l)
    {
        switch (l.TextOrientation)
        {
            case TextOrientation.Horizontal:
                return (1.0, 0.0);
            case TextOrientation.Rotate90:
                return (0.0, 1.0);
            case TextOrientation.Rotate180:
                return (-1.0, 0.0);
            case TextOrientation.Rotate270:
                return (0.0, -1.0);
            default:
            {
                var vx = l.EndBaseLine.X - l.StartBaseLine.X;
                var vy = -(l.EndBaseLine.Y - l.StartBaseLine.Y);
                var len = double.Hypot(vx, vy);
                return len > 1e-6 ? (vx / len, vy / len) : (1.0, 0.0);
            }
        }
    }

    private sealed class LetterRun
    {
        public required List<PdfLetterInfo> Letters { get; init; }
        public double DirX { get; init; }
        public double DirY { get; init; }
        public double Perp { get; set; }
        public double AlongStart { get; set; }
        public double AlongEnd { get; set; }
        public double MaxSizePt { get; set; }
        public int FirstIndex => Letters[0].Index;
    }

    private static List<PdfLine> GroupLinesAndSpans(List<PdfLetterInfo> letters)
    {
        if (letters.Count == 0)
            return [];

        // Step 1: Preserve stream order within each PDF TextSequence while splitting only on direction,
        // baseline jump, or large along-baseline discontinuity. This keeps combining marks (e.g. U+0332)
        // strictly attached after their base characters.
        var runs = new List<LetterRun>();
        LetterRun? cur = null;

        foreach (var l in letters)
        {
            if (cur is not null)
            {
                var prev = cur.Letters[^1];
                var sameSeq = l.TextSequence == prev.TextSequence;
                var dot = cur.DirX * l.DirX + cur.DirY * l.DirY;
                var refSize = Math.Max(1.0, Math.Max(cur.MaxSizePt, l.SizePt));
                var perpDiff = Math.Abs(l.Perp - cur.Perp);
                var alongGap = l.AlongStart - cur.AlongEnd;
                var isCombining = IsCombiningMark(l.Value);

                if (sameSeq && dot > 0.99 &&
                    (isCombining || (perpDiff <= 0.30 * refSize && alongGap >= -0.6 * refSize && alongGap <= 1.2 * refSize)))
                {
                    cur.Letters.Add(l);
                    if (!isCombining)
                    {
                        cur.AlongStart = Math.Min(cur.AlongStart, l.AlongStart);
                        cur.AlongEnd = Math.Max(cur.AlongEnd, l.AlongEnd);
                        cur.MaxSizePt = Math.Max(cur.MaxSizePt, l.SizePt);
                    }
                    continue;
                }
            }

            cur = new LetterRun
            {
                Letters = [l],
                DirX = l.DirX,
                DirY = l.DirY,
                Perp = l.Perp,
                AlongStart = l.AlongStart,
                AlongEnd = l.AlongEnd,
                MaxSizePt = Math.Max(1.0, l.SizePt),
            };
            runs.Add(cur);
        }

        // Step 2: Merge runs that lie on the same oriented baseline with contiguous along-baseline spans
        // (e.g. Revit emitting combining-underline prefix/body/suffix or consecutive words in separate BT..ET blocks).
        var buckets = runs.GroupBy(r => (Math.Round(r.DirX, 2), Math.Round(r.DirY, 2)));
        var rawLines = new List<List<LetterRun>>();

        foreach (var bucket in buckets)
        {
            // Group into baseline strips by Perp
            var ordered = bucket.OrderBy(r => r.Perp).ThenBy(r => r.AlongStart).ThenBy(r => r.FirstIndex).ToList();
            var strips = new List<List<LetterRun>>();
            foreach (var run in ordered)
            {
                List<LetterRun>? matchStrip = null;
                foreach (var strip in strips)
                {
                    var stripPerp = strip[0].Perp;
                    var stripSize = Math.Max(strip[0].MaxSizePt, run.MaxSizePt);
                    if (Math.Abs(run.Perp - stripPerp) <= 0.30 * stripSize)
                    {
                        matchStrip = strip;
                        break;
                    }
                }
                if (matchStrip is null)
                {
                    strips.Add([run]);
                }
                else
                {
                    matchStrip.Add(run);
                }
            }

            foreach (var strip in strips)
            {
                strip.Sort((a, b) =>
                {
                    var c = a.AlongStart.CompareTo(b.AlongStart);
                    return c != 0 ? c : a.FirstIndex.CompareTo(b.FirstIndex);
                });

                var lineGroup = new List<LetterRun> { strip[0] };
                var groupEnd = strip[0].AlongEnd;
                var groupMaxSize = strip[0].MaxSizePt;

                for (var i = 1; i < strip.Count; i++)
                {
                    var next = strip[i];
                    var refSize = Math.Max(groupMaxSize, next.MaxSizePt);
                    var gap = next.AlongStart - groupEnd;
                    if (gap >= -0.6 * refSize && gap <= 0.9 * refSize)
                    {
                        lineGroup.Add(next);
                        groupEnd = Math.Max(groupEnd, next.AlongEnd);
                        groupMaxSize = Math.Max(groupMaxSize, next.MaxSizePt);
                    }
                    else
                    {
                        rawLines.Add(lineGroup);
                        lineGroup = [next];
                        groupEnd = next.AlongEnd;
                        groupMaxSize = next.MaxSizePt;
                    }
                }
                rawLines.Add(lineGroup);
            }
        }

        // Step 3: Build PdfLines with PdfSpans split on font / size / color changes
        var tempLines = new List<PdfLine>(rawLines.Count);
        var lineId = 0;
        foreach (var group in rawLines)
        {
            var dirX = group[0].DirX;
            var dirY = group[0].DirY;
            var spans = new List<PdfSpan>();

            var currentLetters = new List<PdfLetterInfo>();
            var currentText = new StringBuilder();

            void FlushSpan(int lid)
            {
                if (currentLetters.Count == 0) return;
                var first = currentLetters[0];
                var acc = UnionBoxes(currentLetters, loose: false);
                var loose = UnionBoxes(currentLetters, loose: true);
                spans.Add(new PdfSpan(
                    currentText.ToString(),
                    first.Font,
                    first.SizePt,
                    first.Color,
                    acc,
                    loose,
                    dirX,
                    dirY,
                    lid,
                    currentLetters.ToList()));
                currentLetters.Clear();
                currentText.Clear();
            }

            PdfLetterInfo? prevVisible = null;
            foreach (var run in group)
            {
                // Separate PDF text objects (TextSequence) separated by > 0.35 em stay on the same PdfLine
                // (so PDF-007 and tag_params lines treat them as one printed line) but start a new PdfSpan
                // (matching PyMuPDF's line -> spans[] structure, e.g. "L =" and "2650" in ADSK schedules).
                if (currentLetters.Count > 0 && prevVisible is not null && run.Letters.Count > 0)
                {
                    var firstInRun = run.Letters[0];
                    if (!IsCombiningMark(firstInRun.Value))
                    {
                        var runGap = firstInRun.AlongStart - prevVisible.AlongEnd;
                        var avgSz = (prevVisible.SizePt + firstInRun.SizePt) * 0.5;
                        if (runGap > 0.35 * avgSz)
                        {
                            FlushSpan(lineId);
                            prevVisible = null;
                        }
                    }
                }

                foreach (var l in run.Letters)
                {
                    var isComb = IsCombiningMark(l.Value);
                    if (currentLetters.Count > 0 && !isComb)
                    {
                        var first = currentLetters[0];
                        var sameFont = string.Equals(first.Font, l.Font, StringComparison.Ordinal);
                        var sameSize = Math.Abs(first.SizePt - l.SizePt) <= 0.15;
                        var sameColor = Math.Abs(first.Color.R - l.Color.R) <= 0.01 &&
                                        Math.Abs(first.Color.G - l.Color.G) <= 0.01 &&
                                        Math.Abs(first.Color.B - l.Color.B) <= 0.01;
                        if (!sameFont || !sameSize || !sameColor)
                        {
                            FlushSpan(lineId);
                            prevVisible = null;
                        }
                        else if (prevVisible is not null &&
                                 !string.IsNullOrWhiteSpace(prevVisible.Value) &&
                                 !string.IsNullOrWhiteSpace(l.Value))
                        {
                            var gap = l.AlongStart - prevVisible.AlongEnd;
                            var avgSize = (prevVisible.SizePt + l.SizePt) * 0.5;
                            if (gap > 0.25 * avgSize && currentText.Length > 0 && !char.IsWhiteSpace(currentText[^1]))
                                currentText.Append(' ');
                        }
                    }

                    currentLetters.Add(l);
                    currentText.Append(l.Value);
                    if (!isComb)
                        prevVisible = l;
                }
            }
            FlushSpan(lineId);

            if (spans.Count == 0) continue;

            var lineAcc = spans[0].AccurateBox;
            var lineLoose = spans[0].LooseBox;
            for (var i = 1; i < spans.Count; i++)
            {
                lineAcc = lineAcc.Union(spans[i].AccurateBox);
                lineLoose = lineLoose.Union(spans[i].LooseBox);
            }

            tempLines.Add(new PdfLine(lineId, dirX, dirY, lineAcc, lineLoose, spans));
            lineId++;
        }

        // Order lines top-to-bottom, left-to-right (deterministic reading order) and assign clean LineIds
        tempLines.Sort((a, b) =>
        {
            var yCmp = Math.Round(a.AccurateBox.Y0, 1).CompareTo(Math.Round(b.AccurateBox.Y0, 1));
            if (yCmp != 0) return yCmp;
            return a.AccurateBox.X0.CompareTo(b.AccurateBox.X0);
        });

        var finalLines = new List<PdfLine>(tempLines.Count);
        for (var i = 0; i < tempLines.Count; i++)
        {
            var ln = tempLines[i];
            var reindexedSpans = ln.Spans.Select(s => s with { LineId = i }).ToList();
            finalLines.Add(ln with { LineId = i, Spans = reindexedSpans });
        }
        return finalLines;
    }

    internal static PdfRect UnionBoxes(IReadOnlyList<PdfLetterInfo> letters, bool loose)
    {
        var nonSpace = letters.Where(l => !string.IsNullOrWhiteSpace(l.Value)).ToList();
        var src = nonSpace.Count > 0 ? nonSpace : letters;
        var first = loose ? src[0].LooseBox : src[0].AccurateBox;
        var acc = first;
        for (var i = 1; i < src.Count; i++)
            acc = acc.Union(loose ? src[i].LooseBox : src[i].AccurateBox);
        return acc;
    }

    private static bool IsCombiningMark(string value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        var cat = char.GetUnicodeCategory(value[0]);
        return cat is System.Globalization.UnicodeCategory.NonSpacingMark
            or System.Globalization.UnicodeCategory.SpacingCombiningMark
            or System.Globalization.UnicodeCategory.EnclosingMark;
    }
}
