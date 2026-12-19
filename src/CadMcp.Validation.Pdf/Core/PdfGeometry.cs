using System.Text.Json.Nodes;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Graphics.Colors;

namespace CadMcp.Validation.Pdf.Core;

public static class PdfUnits
{
    public const double PtPerMm = 72.0 / 25.4;

    public static double ToMm(double pt) => pt / PtPerMm;
    public static double ToPt(double mm) => mm * PtPerMm;
}

public readonly record struct PdfRgb(double R, double G, double B)
{
    public double MaxChannel => Math.Max(R, Math.Max(G, B));
    public double MinChannel => Math.Min(R, Math.Min(G, B));
    public double Spread => MaxChannel - MinChannel;

    public (int R, int G, int B) ToByteTuple() =>
        ((int)Math.Round(R * 255.0, MidpointRounding.ToEven),
         (int)Math.Round(G * 255.0, MidpointRounding.ToEven),
         (int)Math.Round(B * 255.0, MidpointRounding.ToEven));

    public JsonArray ToRoundedJsonArray(int digits = 3) => new()
    {
        Math.Round(R, digits, MidpointRounding.ToEven),
        Math.Round(G, digits, MidpointRounding.ToEven),
        Math.Round(B, digits, MidpointRounding.ToEven),
    };

    public static PdfRgb? FromPdfPigColor(IColor? color)
    {
        if (color is null) return null;
        var (r, g, b) = color.ToRGBValues();
        return new PdfRgb(Clamp01(r), Clamp01(g), Clamp01(b));
    }

    private static double Clamp01(double v) => v < 0.0 ? 0.0 : (v > 1.0 ? 1.0 : v);
}

/// <summary>
/// Axis-aligned rectangle in page points with top-left origin (matching PyMuPDF coordinates:
/// X increases right, Y increases downward, X0 &lt;= X1, Y0 &lt;= Y1).
/// </summary>
public readonly record struct PdfRect(double X0, double Y0, double X1, double Y1)
{
    public static readonly PdfRect Empty = new(0, 0, 0, 0);

    public double Width => Math.Max(0.0, X1 - X0);
    public double Height => Math.Max(0.0, Y1 - Y0);
    public double Area => Width * Height;
    public bool IsEmpty => X1 <= X0 || Y1 <= Y0;

    public static PdfRect Normalized(double x0, double y0, double x1, double y1) =>
        new(Math.Min(x0, x1), Math.Min(y0, y1), Math.Max(x0, x1), Math.Max(y0, y1));

    /// <summary>
    /// Converts a PdfPig <see cref="PdfRectangle"/> (bottom-left origin, possibly rotated corners)
    /// into an axis-aligned top-left rectangle using all four corners.
    /// </summary>
    public static PdfRect FromPdfPigRect(PdfRectangle rect, double pageHeightPt)
    {
        var bl = rect.BottomLeft;
        var br = rect.BottomRight;
        var tl = rect.TopLeft;
        var tr = rect.TopRight;
        var minX = Math.Min(Math.Min(bl.X, br.X), Math.Min(tl.X, tr.X));
        var maxX = Math.Max(Math.Max(bl.X, br.X), Math.Max(tl.X, tr.X));
        var minY = Math.Min(Math.Min(bl.Y, br.Y), Math.Min(tl.Y, tr.Y));
        var maxY = Math.Max(Math.Max(bl.Y, br.Y), Math.Max(tl.Y, tr.Y));
        return new PdfRect(minX, pageHeightPt - maxY, maxX, pageHeightPt - minY);
    }

    public PdfRect Union(PdfRect other)
    {
        if (IsEmpty && Area == 0 && X0 == 0 && X1 == 0 && Y0 == 0 && Y1 == 0)
            return other;
        return new PdfRect(
            Math.Min(X0, other.X0),
            Math.Min(Y0, other.Y0),
            Math.Max(X1, other.X1),
            Math.Max(Y1, other.Y1));
    }

    public PdfRect Intersect(PdfRect other)
    {
        var x0 = Math.Max(X0, other.X0);
        var y0 = Math.Max(Y0, other.Y0);
        var x1 = Math.Min(X1, other.X1);
        var y1 = Math.Min(Y1, other.Y1);
        return x1 <= x0 || y1 <= y0 ? Empty : new PdfRect(x0, y0, x1, y1);
    }

    public bool Intersects(PdfRect other) =>
        X0 < other.X1 && other.X0 < X1 && Y0 < other.Y1 && other.Y0 < Y1;

    public bool ContainsPoint(double x, double y) =>
        x >= X0 && x <= X1 && y >= Y0 && y <= Y1;

    public double GapMm(PdfRect other)
    {
        var dx = Math.Max(0.0, Math.Max(X0, other.X0) - Math.Min(X1, other.X1));
        var dy = Math.Max(0.0, Math.Max(Y0, other.Y0) - Math.Min(Y1, other.Y1));
        return PdfUnits.ToMm(double.Hypot(dx, dy));
    }
}

public readonly record struct PdfLineItem(double X0, double Y0, double X1, double Y1)
{
    public double LengthPt => double.Hypot(X1 - X0, Y1 - Y0);
}

public readonly record struct PdfCurveItem(double X0, double Y0, double X1, double Y1)
{
    public double ChordLengthPt => double.Hypot(X1 - X0, Y1 - Y0);
}

public sealed record PdfDrawing(
    int SeqNo,
    string Type,
    PdfRect Rect,
    double WidthPt,
    PdfRgb? StrokeRgb,
    PdfRgb? FillRgb,
    IReadOnlyList<PdfLineItem> LineItems,
    IReadOnlyList<PdfCurveItem> CurveItems);

public readonly record struct PdfSegment(
    double X0,
    double Y0,
    double X1,
    double Y1,
    double WidthMm,
    PdfRgb? Color,
    int SeqNo);

public readonly record struct PdfWhiteMask(int SeqNo, PdfRect Rect);

public sealed record PdfLetterInfo(
    int Index,
    int TextSequence,
    string Value,
    string Font,
    double SizePt,
    PdfRgb Color,
    PdfRect AccurateBox,
    PdfRect LooseBox,
    double DirX,
    double DirY,
    double AlongStart,
    double AlongEnd,
    double Perp);

public sealed record PdfSpan(
    string Text,
    string Font,
    double SizePt,
    PdfRgb Color,
    PdfRect AccurateBox,
    PdfRect LooseBox,
    double DirX,
    double DirY,
    int LineId,
    IReadOnlyList<PdfLetterInfo> Letters);

public sealed record PdfLine(
    int LineId,
    double DirX,
    double DirY,
    PdfRect AccurateBox,
    PdfRect LooseBox,
    IReadOnlyList<PdfSpan> Spans)
{
    public string Text => string.Join(" ", Spans.Select(s => s.Text.Trim()).Where(s => s.Length > 0));
}
