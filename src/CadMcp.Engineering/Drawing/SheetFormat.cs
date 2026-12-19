using System.Text.Json.Nodes;
using CadMcp.Engineering.Plans;
using CadMcp.Host.Core;

namespace CadMcp.Engineering.Drawing;

/// <summary>
/// Format- and scale-independent sheet geometry (GOST 2.301 ISO A series and profile-driven reserved areas).
/// Exact port of <c>core/cadmcp/drawing/sheet_format.py</c>, reusing <see cref="PaperRect"/> from <c>CadMcp.Host.Core</c>.
/// </summary>
public static class SheetFormat
{
    public static readonly IReadOnlyDictionary<int, (double ShortMm, double LongMm)> IsoA =
        new Dictionary<int, (double ShortMm, double LongMm)>
        {
            [0] = (841, 1189),
            [1] = (594, 841),
            [2] = (420, 594),
            [3] = (297, 420),
            [4] = (210, 297),
        };

    /// <summary>
    /// Returns <c>(Width, Height)</c> in mm of format A&lt;a&gt; x <paramref name="multiplicity"/> in landscape (or portrait).
    /// </summary>
    public static (double Width, double Height) FrameSize(int a, int multiplicity = 1, bool portrait = false)
    {
        if (!IsoA.TryGetValue(a, out var dims))
            throw new ArgumentException($"unsupported format A{a}", nameof(a));

        var (shortSide, longSide) = dims;
        if (multiplicity > 1)
            (shortSide, longSide) = (longSide, shortSide * multiplicity);

        var w = Math.Max(shortSide, longSide);
        var h = Math.Min(shortSide, longSide);
        return portrait ? (h, w) : (w, h);
    }

    /// <summary>
    /// Reserved areas <see cref="PaperRect"/> from the frame lower-left: binding margin, outer margins, and main stamp (+ gap).
    /// Compatible directly with <see cref="SheetPacker.Pack"/>.
    /// </summary>
    public static IReadOnlyList<PaperRect> KeepOuts(double width, double height, JsonObject titleBlock)
    {
        var b = JsonUtil.GetOptionalDouble(titleBlock, "binding_mm", 20.0);
        var m = JsonUtil.GetOptionalDouble(titleBlock, "margin_mm", 5.0);
        var sw = 185.0;
        var sh = 55.0;
        if (titleBlock["stamp_mm"] is JsonArray stamp && stamp.Count >= 2)
        {
            sw = JsonUtil.RequireDouble(stamp[0], "title_block.stamp_mm[0]");
            sh = JsonUtil.RequireDouble(stamp[1], "title_block.stamp_mm[1]");
        }
        var gap = JsonUtil.GetOptionalDouble(titleBlock, "stamp_gap_mm", 2.0);

        return new[]
        {
            new PaperRect(0, 0, b, height),
            new PaperRect(0, height - m, width, height),
            new PaperRect(width - m, 0, width, height),
            new PaperRect(0, 0, width, m),
            new PaperRect(width - m - sw - gap, 0, width, m + sh + gap),
        };
    }

    /// <summary>
    /// Absolute <see cref="PaperRect"/> (from the frame lower-left) of a title-block cell given as offsets
    /// from the lower-right corner: <c>[x_from_right_far, y0, x_from_right_near, y1]</c>.
    /// </summary>
    public static PaperRect CellRect(double width, double height, JsonObject titleBlock, string cell)
    {
        _ = height;
        var cells = JsonUtil.RequireObject(titleBlock["cells"], "title_block.cells");
        if (!cells.TryGetPropertyValue(cell, out var cellNode) || cellNode is not JsonArray arr || arr.Count != 4)
            throw new KeyNotFoundException($"Title-block cell '{cell}' is not defined as a 4-element offset array.");

        var xf = JsonUtil.RequireDouble(arr[0], $"title_block.cells.{cell}[0]");
        var y0 = JsonUtil.RequireDouble(arr[1], $"title_block.cells.{cell}[1]");
        var xn = JsonUtil.RequireDouble(arr[2], $"title_block.cells.{cell}[2]");
        var y1 = JsonUtil.RequireDouble(arr[3], $"title_block.cells.{cell}[3]");
        return new PaperRect(width - xf, y0, width - xn, y1);
    }

    /// <summary>Serializes a <see cref="PaperRect"/> to the JSON 4-tuple <c>[x0, y0, x1, y1]</c>.</summary>
    public static JsonArray ToJsonArray(PaperRect rect) =>
        new(JsonUtil.NumberNode(rect.X0), JsonUtil.NumberNode(rect.Y0), JsonUtil.NumberNode(rect.X1), JsonUtil.NumberNode(rect.Y1));
}
