using System.Text.Json.Nodes;
using CadMcp.Validation.Common;
using CadMcp.Validation.Geometry;
using Xunit;

namespace CadMcp.Validation.Tests;

/// <summary>
/// Port of <c>tests/python/test_geometry_b21.py</c> geometry tests plus real host-mesh regression checks.
/// </summary>
public sealed class GeometryTests
{
    private static JsonObject BoxMesh(double x0, double x1, double y0, double y1, double z0, double z1)
    {
        var verts = new JsonArray
        {
            new JsonArray { x0, y0, z0 }, new JsonArray { x1, y0, z0 }, new JsonArray { x1, y1, z0 }, new JsonArray { x0, y1, z0 },
            new JsonArray { x0, y0, z1 }, new JsonArray { x1, y0, z1 }, new JsonArray { x1, y1, z1 }, new JsonArray { x0, y1, z1 },
        };
        int[][] tris =
        [
            [0, 2, 1], [0, 3, 2], [4, 5, 6], [4, 6, 7], [0, 1, 5], [0, 5, 4],
            [2, 3, 7], [2, 7, 6], [0, 4, 7], [0, 7, 3], [1, 2, 6], [1, 6, 5],
        ];
        var tArr = new JsonArray();
        foreach (var t in tris) tArr.Add(new JsonArray { t[0], t[1], t[2] });
        return new JsonObject { ["vertices_mm"] = verts, ["triangles"] = tArr };
    }

    private static HostMesh SteppedMesh()
    {
        var a = BoxMesh(-1350, 1350, -1350, 1350, -1650, -1350);
        var b = BoxMesh(-450, 450, -450, 450, -1350, -150);
        var verts = a["vertices_mm"]!.AsArray();
        var off = verts.Count;
        foreach (var v in b["vertices_mm"]!.AsArray())
            verts.Add(v!.DeepClone());
        var tris = a["triangles"]!.AsArray();
        foreach (var t in b["triangles"]!.AsArray().OfType<JsonArray>())
            tris.Add(new JsonArray { t[0]!.GetValue<int>() + off, t[1]!.GetValue<int>() + off, t[2]!.GetValue<int>() + off });
        return new HostMesh(a);
    }

    [Fact]
    public void MeshInsideSteppedFooting()
    {
        var m = SteppedMesh();
        Assert.True(m.Inside(new Vec3(0, 0, -1500)));
        Assert.True(m.Inside(new Vec3(1000, 1000, -1500)));
        Assert.True(m.Inside(new Vec3(0, 0, -500)));
        Assert.False(m.Inside(new Vec3(600, 0, -500)));     // outside pedestal, above base
        Assert.False(m.Inside(new Vec3(0, 0, -1700)));      // below base
        Assert.False(m.Inside(new Vec3(0, 0, -100)));       // above pedestal
    }

    [Fact]
    public void BarCheckDistancesInsideAndOutside()
    {
        var m = SteppedMesh();
        // Horizontal bar in base at z=-1596, y=-1300..1300, x=0, r=6: 54 bottom -> 48 clear, 50 end gaps
        var c = BarGeometry.BarCheck(m, new Vec3(0, -1300, -1596), new Vec3(0, 1300, -1596), 6);
        Assert.True(c["ok"]!.GetValue<bool>());
        Assert.True(Math.Abs(c["lateral_clear_mm"]!.GetValue<double>() - 48.0) < 0.01);
        var gaps = c["end_gaps_mm"]!.AsArray();
        Assert.True(Math.Abs(gaps[0]!.GetValue<double>() - 50.0) < 0.01);
        Assert.True(Math.Abs(gaps[1]!.GetValue<double>() - 50.0) < 0.01);

        // Bar leaving pedestal sideways at x=500 -> outside
        var cOut = BarGeometry.BarCheck(m, new Vec3(500, 0, -1500), new Vec3(500, 0, -300), 10);
        Assert.False(cOut["inside"]!.GetValue<bool>());
        Assert.False(cOut["ok"]!.GetValue<bool>());

        // Bar too long vertically -> sticks out of pedestal top
        var cLong = BarGeometry.BarCheck(m, new Vec3(0, 0, -1500), new Vec3(0, 0, -100), 10);
        Assert.False(cLong["inside"]!.GetValue<bool>());
        Assert.False(cLong["ok"]!.GetValue<bool>());

        // Zero-length bar -> unsupported
        var cZero = BarGeometry.BarCheck(m, new Vec3(0, 0, -500), new Vec3(0, 0, -500), 6);
        Assert.False(cZero["supported"]!.GetValue<bool>());
    }

    [Fact]
    public void PairwiseTouchVsClash()
    {
        var a = new BarSegment(JsonValue.Create("a"), 0, new Vec3(-500, 0, 0), new Vec3(500, 0, 0), 6);
        var bTouch = new BarSegment(JsonValue.Create("b"), 0, new Vec3(0, -500, 12), new Vec3(0, 500, 12), 6);
        var bClash = new BarSegment(JsonValue.Create("b"), 0, new Vec3(0, -500, 5), new Vec3(0, 500, 5), 6);

        var rTouch = BarGeometry.Pairwise([a, bTouch]);
        Assert.Empty(rTouch["clashes"]!.AsArray());
        Assert.Equal(1, rTouch["touches"]!.GetValue<int>());

        var rClash = BarGeometry.Pairwise([a, bClash]);
        var clashes = rClash["clashes"]!.AsArray();
        Assert.Single(clashes);
        Assert.Equal(5.0, ValidationJson.RequireDouble(clashes[0]!["distance_mm"], "d"));
        Assert.Equal(12.0, ValidationJson.RequireDouble(clashes[0]!["min_mm"], "m"));
    }
}
