using System.Text.Json.Nodes;
using CadMcp.Host.Core;

namespace CadMcp.Validation.Common;

/// <summary>
/// Immutable GOST 2.301 ISO-A sheet frame dimensions and profile-driven keep-out areas, reusing
/// <see cref="PaperRect"/> from <c>CadMcp.Host.Core</c> directly so <c>CadMcp.Validation</c>
/// stays independent of <c>CadMcp.Engineering</c>.
/// </summary>
internal static class SheetFrameReference
{
    private static readonly IReadOnlyDictionary<int, (double ShortMm, double LongMm)> IsoA =
        new Dictionary<int, (double ShortMm, double LongMm)>
        {
            [0] = (841, 1189),
            [1] = (594, 841),
            [2] = (420, 594),
            [3] = (297, 420),
            [4] = (210, 297),
        };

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

    public static IReadOnlyList<PaperRect> KeepOuts(double width, double height, JsonObject titleBlock)
    {
        var b = ValidationJson.GetOptionalDouble(titleBlock, "binding_mm") ?? 20.0;
        var m = ValidationJson.GetOptionalDouble(titleBlock, "margin_mm") ?? 5.0;
        var sw = 185.0;
        var sh = 55.0;
        if (titleBlock["stamp_mm"] is JsonArray stamp && stamp.Count >= 2)
        {
            sw = ValidationJson.RequireDouble(stamp[0], "title_block.stamp_mm[0]");
            sh = ValidationJson.RequireDouble(stamp[1], "title_block.stamp_mm[1]");
        }
        var gap = ValidationJson.GetOptionalDouble(titleBlock, "stamp_gap_mm") ?? 2.0;

        return new[]
        {
            new PaperRect(0, 0, b, height),
            new PaperRect(0, height - m, width, height),
            new PaperRect(width - m, 0, width, height),
            new PaperRect(0, 0, width, m),
            new PaperRect(width - m - sw - gap, 0, width, m + sh + gap),
        };
    }
}
