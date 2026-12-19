namespace CadMcp.Host.Core;

/// <summary>Axis-aligned rectangle in paper millimetres (x to the right, y up).</summary>
public readonly record struct PaperRect(double X0, double Y0, double X1, double Y1)
{
    public const double Eps = 1e-6;
    public double W => X1 - X0;
    public double H => Y1 - Y0;

    /// <summary>True if the interiors come closer than <paramref name="gap"/> (touching at exactly the gap is allowed).</summary>
    public bool Overlaps(PaperRect o, double gap) =>
        o.X0 - gap < X1 - Eps && o.X1 + gap > X0 + Eps && o.Y0 - gap < Y1 - Eps && o.Y1 + gap > Y0 + Eps;

    public bool Inside(PaperRect area) =>
        X0 >= area.X0 - Eps && Y0 >= area.Y0 - Eps && X1 <= area.X1 + Eps && Y1 <= area.Y1 + Eps;
}

/// <summary>An item to place: its measured size on paper (for a viewport: including its title).</summary>
public sealed record PackItem(string Key, double W, double H);

public sealed record PackResult(IReadOnlyList<string> Order, IReadOnlyDictionary<string, PaperRect> Placed, int Inversions, int OrdersTried);

/// <summary>
/// Sheet layout solver, independent of sheet format, scale and of what is drawn (audit IA-02/IA-11).
///
/// Items are placed one after another; each goes to the best free position by the reading preference (e.g. "top-left":
/// highest first, then leftmost). Candidate positions are exact (no grid step): every combination of x from the area
/// edges and the edges of placed items / reserved areas (+ gap), and the same for y. If the items do not fit in the
/// requested reading order, other orders are tried by increasing distance from it (number of inversions), so the result
/// keeps the reading order wherever the sheet allows and reports how far it had to depart from it.
/// The caller (the Revit host) re-measures the placed elements and refuses on any overlap — this class only proposes.
/// </summary>
public static class SheetPacker
{
    /// <summary>Up to this many items every order is tried (7! = 5040); beyond it only the reading order and largest-first.</summary>
    public const int MaxItemsForFullSearch = 7;

    public static readonly IReadOnlyList<string> Preferences = new[]
    {
        "top-left", "top-left-columns", "top-right", "top-right-columns",
        "bottom-left", "bottom-left-columns", "bottom-right", "bottom-right-columns",
    };

    public static PackResult? Pack(PaperRect area, IReadOnlyList<PaperRect> occupied, IReadOnlyList<PaperRect> reserved,
                                   IReadOnlyList<PackItem> items, double gap, string prefer = "top-left")
    {
        if (!Preferences.Contains(prefer)) throw new ArgumentException($"prefer must be one of: {string.Join(", ", Preferences)}.", nameof(prefer));
        if (gap < 0) throw new ArgumentException("gap must be >= 0.", nameof(gap));
        if (items.Select(i => i.Key).Distinct(StringComparer.Ordinal).Count() != items.Count) throw new ArgumentException("Item keys must be unique.", nameof(items));
        foreach (var it in items)
            if (!(it.W > 0) || !(it.H > 0)) throw new ArgumentException($"Item '{it.Key}' must have a positive size.", nameof(items));
        var tried = 0;
        foreach (var order in Orders(items))
        {
            tried++;
            var placed = TryOrder(area, occupied, reserved, order.Select(i => items[i]).ToList(), gap, prefer);
            if (placed != null)
                return new PackResult(order.Select(i => items[i].Key).ToList(), placed, Inversions(order), tried);
        }
        return null;
    }

    public static int Inversions(IReadOnlyList<int> p)
    {
        var n = 0;
        for (var i = 0; i < p.Count; i++)
            for (var j = i + 1; j < p.Count; j++)
                if (p[i] > p[j]) n++;
        return n;
    }

    private static IEnumerable<int[]> Orders(IReadOnlyList<PackItem> items)
    {
        var n = items.Count;
        var identity = Enumerable.Range(0, n).ToArray();
        if (n > MaxItemsForFullSearch)
        {
            yield return identity;
            yield return identity.OrderByDescending(i => items[i].W * items[i].H).ThenBy(i => i).ToArray();
            yield break;
        }
        var all = new List<int[]>();
        Permute(identity, 0, all);
        foreach (var p in all.OrderBy(Inversions).ThenBy(p => string.Join(",", p.Select(i => i.ToString("D3")))))
            yield return p;
    }

    private static void Permute(int[] a, int k, List<int[]> acc)
    {
        if (k == a.Length) { acc.Add((int[])a.Clone()); return; }
        for (var i = k; i < a.Length; i++)
        {
            (a[k], a[i]) = (a[i], a[k]);
            Permute(a, k + 1, acc);
            (a[k], a[i]) = (a[i], a[k]);
        }
    }

    private static Dictionary<string, PaperRect>? TryOrder(PaperRect area, IReadOnlyList<PaperRect> occupied, IReadOnlyList<PaperRect> reserved,
                                                          List<PackItem> items, double gap, string prefer)
    {
        var taken = new List<PaperRect>(occupied);
        var result = new Dictionary<string, PaperRect>(StringComparer.Ordinal);
        foreach (var it in items)
        {
            var best = Best(area, taken, reserved, it.W, it.H, gap, prefer);
            if (best == null) return null;
            taken.Add(best.Value);
            result[it.Key] = best.Value;
        }
        return result;
    }

    private static PaperRect? Best(PaperRect area, List<PaperRect> taken, IReadOnlyList<PaperRect> reserved, double w, double h, double gap, string prefer)
    {
        var xs = new List<double> { area.X0, area.X1 - w };
        var ys = new List<double> { area.Y0, area.Y1 - h };
        foreach (var o in taken) { xs.Add(o.X1 + gap); xs.Add(o.X0 - gap - w); ys.Add(o.Y1 + gap); ys.Add(o.Y0 - gap - h); }
        foreach (var k in reserved) { xs.Add(k.X1); xs.Add(k.X0 - w); ys.Add(k.Y1); ys.Add(k.Y0 - h); }
        PaperRect? best = null;
        foreach (var x in xs.Distinct())
            foreach (var y in ys.Distinct())
            {
                var r = new PaperRect(x, y, x + w, y + h);
                if (!r.Inside(area)) continue;
                if (taken.Any(o => r.Overlaps(o, gap))) continue;
                if (reserved.Any(k => r.Overlaps(k, 0))) continue;
                if (best == null || Better(r, best.Value, prefer)) best = r;
            }
        return best;
    }

    /// <summary>Reading preference: rows (default) or columns first, from the named corner.</summary>
    private static bool Better(PaperRect a, PaperRect b, string prefer)
    {
        var top = prefer.StartsWith("top", StringComparison.Ordinal);
        var right = prefer.Contains("right", StringComparison.Ordinal);
        var cols = prefer.EndsWith("columns", StringComparison.Ordinal);
        double V(PaperRect r) => top ? -r.Y1 : r.Y0;      // smaller is better
        double U(PaperRect r) => right ? -r.X1 : r.X0;
        var (a1, a2, b1, b2) = cols ? (U(a), V(a), U(b), V(b)) : (V(a), U(a), V(b), U(b));
        if (a1 < b1 - PaperRect.Eps) return true;
        if (a1 > b1 + PaperRect.Eps) return false;
        return a2 < b2 - PaperRect.Eps;
    }
}
