using CadMcp.Host.Core;
using Xunit;

namespace CadMcp.Host.Core.Tests;

/// <summary>Sheet layout solver (IA-02/IA-11): format- and scale-independent, exact, never overlapping.</summary>
public class SheetPackerTests
{
    private static void AssertValid(PackResult r, PaperRect area, IReadOnlyList<PaperRect> occ, IReadOnlyList<PaperRect> res, double gap)
    {
        var placed = r.Placed.Values.ToList();
        foreach (var p in placed)
        {
            Assert.True(p.Inside(area), $"outside: {p}");
            Assert.DoesNotContain(occ, o => p.Overlaps(o, gap));
            Assert.DoesNotContain(res, k => p.Overlaps(k, 0));
        }
        for (var i = 0; i < placed.Count; i++)
            for (var j = i + 1; j < placed.Count; j++)
                Assert.False(placed[i].Overlaps(placed[j], gap), $"{placed[i]} overlaps {placed[j]}");
    }

    [Fact]
    public void KeepsTheReadingOrderWhenTheSheetAllowsIt()
    {
        var area = new PaperRect(0, 0, 400, 300);
        var items = new[] { new PackItem("a", 100, 100), new PackItem("b", 100, 100), new PackItem("c", 100, 100) };
        var r = SheetPacker.Pack(area, Array.Empty<PaperRect>(), Array.Empty<PaperRect>(), items, 3)!;
        Assert.Equal(new[] { "a", "b", "c" }, r.Order);
        Assert.Equal(0, r.Inversions);
        Assert.Equal(new PaperRect(0, 200, 100, 300), r.Placed["a"]);       // top-left
        Assert.Equal(new PaperRect(103, 200, 203, 300), r.Placed["b"]);     // to the right, exactly one gap away
        AssertValid(r, area, Array.Empty<PaperRect>(), Array.Empty<PaperRect>(), 3);
    }

    [Fact]
    public void ColumnsPreferenceFillsDownFirst()
    {
        var area = new PaperRect(0, 0, 400, 300);
        var items = new[] { new PackItem("a", 100, 100), new PackItem("b", 100, 100) };
        var r = SheetPacker.Pack(area, Array.Empty<PaperRect>(), Array.Empty<PaperRect>(), items, 3, "top-left-columns")!;
        Assert.Equal(new PaperRect(0, 97, 100, 197), r.Placed["b"]);
    }

    /// <summary>
    /// B2.2 run 6, sheet A2 (594x420, frame margins 20/5, stamp 192x62), Fm1 at 1:20 with titles above: the greedy
    /// per-view search failed for section 1-1 (the formwork plan above it leaves 181.5 mm, it needs 183.4 mm). The solver
    /// finds the only feasible arrangement (rebar plan over 1-1, formwork plan over 2-2) one inversion away.
    /// </summary>
    [Fact]
    public void Fm1OnA2FindsTheFeasibleArrangement()
    {
        var area = new PaperRect(20, 5, 589, 415);
        var stamp = new PaperRect(402, 0, 594, 62);
        var schedules = new[] { new PaperRect(398, 62, 587.23, 82.66), new PaperRect(398, 78.43, 587.23, 134.37), new PaperRect(532, 138, 588.23, 203.52) };
        var items = new[]
        {
            new PackItem("plan", 221.16, 225.53), new PackItem("plan_rb", 201.48, 205.22),
            new PackItem("s11", 195.60, 183.43), new PackItem("s22", 159.16, 100.39),
        };
        var r = SheetPacker.Pack(area, schedules, new[] { stamp }, items, 3)!;
        Assert.NotNull(r);
        Assert.Equal(new[] { "plan_rb", "plan", "s11", "s22" }, r.Order);
        Assert.Equal(1, r.Inversions);
        AssertValid(r, area, schedules, new[] { stamp }, 3);
        Assert.True(r.Placed["s11"].Y1 <= r.Placed["plan_rb"].Y0 - 3 + 1e-6);
    }

    [Fact]
    public void ReturnsNullWhenNothingFits()
    {
        var area = new PaperRect(0, 0, 200, 200);
        var items = new[] { new PackItem("a", 150, 150), new PackItem("b", 150, 150) };
        Assert.Null(SheetPacker.Pack(area, Array.Empty<PaperRect>(), Array.Empty<PaperRect>(), items, 3));
    }

    [Fact]
    public void RespectsReservedAreasAndOccupants()
    {
        var area = new PaperRect(0, 0, 300, 200);
        var stamp = new PaperRect(100, 0, 300, 60);
        var occ = new[] { new PaperRect(0, 150, 300, 200) };
        var items = new[] { new PackItem("a", 120, 80), new PackItem("b", 90, 140) };
        var r = SheetPacker.Pack(area, occ, new[] { stamp }, items, 2)!;
        AssertValid(r, area, occ, new[] { stamp }, 2);
    }

    [Fact]
    public void IsDeterministic()
    {
        var area = new PaperRect(0, 0, 500, 400);
        var items = Enumerable.Range(0, 6).Select(i => new PackItem("v" + i, 60 + 13 * i, 90 - 7 * i)).ToArray();
        var a = SheetPacker.Pack(area, Array.Empty<PaperRect>(), Array.Empty<PaperRect>(), items, 3)!;
        var b = SheetPacker.Pack(area, Array.Empty<PaperRect>(), Array.Empty<PaperRect>(), items, 3)!;
        Assert.Equal(a.Order, b.Order);
        Assert.Equal(a.Placed, b.Placed);
    }

    [Fact]
    public void RejectsBadInput()
    {
        var area = new PaperRect(0, 0, 100, 100);
        Assert.Throws<ArgumentException>(() => SheetPacker.Pack(area, Array.Empty<PaperRect>(), Array.Empty<PaperRect>(), new[] { new PackItem("a", 10, 10) }, 3, "diagonal"));
        Assert.Throws<ArgumentException>(() => SheetPacker.Pack(area, Array.Empty<PaperRect>(), Array.Empty<PaperRect>(), new[] { new PackItem("a", 10, 10), new PackItem("a", 5, 5) }, 3));
        Assert.Throws<ArgumentException>(() => SheetPacker.Pack(area, Array.Empty<PaperRect>(), Array.Empty<PaperRect>(), new[] { new PackItem("a", 0, 10) }, 3));
    }
}

public class OperationCatalogUniquenessTests
{
    /// <summary>A duplicate name makes the static catalog throw at first use and the host refuses every session (B2.2).</summary>
    [Fact]
    public void OperationNamesAreUnique()
    {
        var dups = CadMcp.Host.Core.OperationCatalog.All.GroupBy(o => o.Name).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        Assert.Empty(dups);
    }
}
