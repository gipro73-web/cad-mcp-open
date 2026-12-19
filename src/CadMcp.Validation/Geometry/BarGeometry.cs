using System.Text.Json.Nodes;
using CadMcp.Validation.Common;

namespace CadMcp.Validation.Geometry;

public readonly record struct Vec3(double X, double Y, double Z)
{
    public static Vec3 Sub(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static double Dot(Vec3 a, Vec3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    public static Vec3 Cross(Vec3 a, Vec3 b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    public static double Norm(Vec3 a) => Math.Sqrt(Dot(a, a));

    public static Vec3 FromJsonArray(JsonArray arr, string name = "vec3") =>
        new(
            ValidationJson.RequireDouble(arr[0], name + "[0]"),
            ValidationJson.RequireDouble(arr[1], name + "[1]"),
            ValidationJson.RequireDouble(arr[2], name + "[2]"));
}

public sealed record BarSegment(JsonNode? SetId, int Index, Vec3 P0, Vec3 P1, double Radius);

/// <summary>
/// Triangulated host solid mesh for independent bar inclusion, lateral clear cover, and end-gap checks.
/// Exact port of <c>core/cadmcp/validation/geometry.py</c> <c>Mesh</c>.
/// </summary>
public sealed class HostMesh
{
    private readonly List<(Vec3 A, Vec3 B, Vec3 C, Vec3 Normal)> _tris = new();

    public HostMesh(JsonObject mesh)
    {
        var vertsArr = ValidationJson.RequireArray(mesh["vertices_mm"], "solid_mesh.vertices_mm");
        var verts = new Vec3[vertsArr.Count];
        for (var i = 0; i < vertsArr.Count; i++)
            verts[i] = Vec3.FromJsonArray(ValidationJson.RequireArray(vertsArr[i], $"vertices_mm[{i}]"), $"vertices_mm[{i}]");

        var trisArr = ValidationJson.RequireArray(mesh["triangles"], "solid_mesh.triangles");
        foreach (var triNode in trisArr)
        {
            var tri = ValidationJson.RequireArray(triNode, "solid_mesh.triangles[]");
            var i = (int)ValidationJson.RequireInt64(tri[0], "tri[0]");
            var j = (int)ValidationJson.RequireInt64(tri[1], "tri[1]");
            var k = (int)ValidationJson.RequireInt64(tri[2], "tri[2]");
            var a = verts[i];
            var b = verts[j];
            var c = verts[k];
            var n = Vec3.Cross(Vec3.Sub(b, a), Vec3.Sub(c, a));
            var ln = Vec3.Norm(n);
            if (ln < 1e-9)
                continue;
            _tris.Add((a, b, c, new Vec3(n.X / ln, n.Y / ln, n.Z / ln)));
        }

        if (_tris.Count == 0)
            throw new ArgumentException("empty host mesh", nameof(mesh));
    }

    public bool Inside(Vec3 p)
    {
        var d = new Vec3(0.5773502691896258 + 1e-3, 0.5773502691896258, 0.5773502691896258 - 2e-3);
        var hits = 0;
        foreach (var (a, b, c, _) in _tris)
        {
            var e1 = Vec3.Sub(b, a);
            var e2 = Vec3.Sub(c, a);
            var h = Vec3.Cross(d, e2);
            var det = Vec3.Dot(e1, h);
            if (Math.Abs(det) < 1e-12)
                continue;
            var f = 1.0 / det;
            var s = Vec3.Sub(p, a);
            var u = f * Vec3.Dot(s, h);
            if (u < 0 || u > 1)
                continue;
            var q = Vec3.Cross(s, e1);
            var w = f * Vec3.Dot(d, q);
            if (w < 0 || u + w > 1)
                continue;
            if (f * Vec3.Dot(e2, q) > 1e-9)
                hits++;
        }
        return (hits % 2) == 1;
    }

    private static Vec3 Closest(Vec3 p, Vec3 a, Vec3 b, Vec3 c)
    {
        var ab = Vec3.Sub(b, a);
        var ac = Vec3.Sub(c, a);
        var ap = Vec3.Sub(p, a);
        var d1 = Vec3.Dot(ab, ap);
        var d2 = Vec3.Dot(ac, ap);
        if (d1 <= 0 && d2 <= 0)
            return a;

        var bp = Vec3.Sub(p, b);
        var d3 = Vec3.Dot(ab, bp);
        var d4 = Vec3.Dot(ac, bp);
        if (d3 >= 0 && d4 <= d3)
            return b;

        var vc = d1 * d4 - d3 * d2;
        if (vc <= 0 && d1 >= 0 && d3 <= 0)
        {
            var t = d1 / (d1 - d3);
            return new Vec3(a.X + t * ab.X, a.Y + t * ab.Y, a.Z + t * ab.Z);
        }

        var cp = Vec3.Sub(p, c);
        var d5 = Vec3.Dot(ab, cp);
        var d6 = Vec3.Dot(ac, cp);
        if (d6 >= 0 && d5 <= d6)
            return c;

        var vb = d5 * d2 - d1 * d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0)
        {
            var t = d2 / (d2 - d6);
            return new Vec3(a.X + t * ac.X, a.Y + t * ac.Y, a.Z + t * ac.Z);
        }

        var va = d3 * d6 - d5 * d4;
        if (va <= 0 && (d4 - d3) >= 0 && (d5 - d6) >= 0)
        {
            var t = (d4 - d3) / ((d4 - d3) + (d5 - d6));
            return new Vec3(b.X + t * (c.X - b.X), b.Y + t * (c.Y - b.Y), b.Z + t * (c.Z - b.Z));
        }

        var den = 1.0 / (va + vb + vc);
        var v = vb * den;
        var w = vc * den;
        return new Vec3(a.X + ab.X * v + ac.X * w, a.Y + ab.Y * v + ac.Y * w, a.Z + ab.Z * v + ac.Z * w);
    }

    public (double Distance, Vec3? Normal) Distance(Vec3 p, Vec3? axis = null, bool lateral = true)
    {
        var best = double.PositiveInfinity;
        Vec3? nb = null;
        foreach (var (a, b, c, n) in _tris)
        {
            if (axis.HasValue)
            {
                var par = Math.Abs(Vec3.Dot(n, axis.Value)) >= 0.5;
                if (lateral == par)
                    continue;
            }
            var q = Closest(p, a, b, c);
            var dd = Vec3.Norm(Vec3.Sub(p, q));
            if (dd < best)
            {
                best = dd;
                nb = n;
            }
        }
        return (best, nb);
    }
}

/// <summary>
/// Independent straight-bar-in-host geometry checks and pairwise clash/touch classification.
/// Exact port of <c>core/cadmcp/validation/geometry.py</c>.
/// </summary>
public static class BarGeometry
{
    public const double Step = 20.0;
    public const double Tol = 0.5;

    public static JsonObject BarCheck(HostMesh mesh, Vec3 p0, Vec3 p1, double r)
    {
        var u = Vec3.Sub(p1, p0);
        var length = Vec3.Norm(u);
        if (length < 1e-6)
        {
            return new JsonObject
            {
                ["supported"] = false,
                ["why"] = "zero-length bar",
            };
        }

        u = new Vec3(u.X / length, u.Y / length, u.Z / length);
        var n = Math.Max(2, (int)Math.Ceiling(length / Step) + 1);
        var outside = new List<JsonArray>();
        var latMin = double.PositiveInfinity;
        JsonObject? latAt = null;

        for (var i = 0; i < n; i++)
        {
            var t = length * i / (n - 1);
            var p = new Vec3(p0.X + u.X * t, p0.Y + u.Y * t, p0.Z + u.Z * t);
            if (!mesh.Inside(p))
            {
                outside.Add(new JsonArray(
                    ValidationJson.RoundEven(p.X, 1),
                    ValidationJson.RoundEven(p.Y, 1),
                    ValidationJson.RoundEven(p.Z, 1)));
                continue;
            }
            var (d, nrm) = mesh.Distance(p, u, lateral: true);
            if (d - r < latMin)
            {
                latMin = d - r;
                latAt = new JsonObject
                {
                    ["point"] = new JsonArray(
                        ValidationJson.RoundEven(p.X, 1),
                        ValidationJson.RoundEven(p.Y, 1),
                        ValidationJson.RoundEven(p.Z, 1)),
                    ["face_normal"] = nrm.HasValue
                        ? new JsonArray(
                            ValidationJson.RoundEven(nrm.Value.X, 3),
                            ValidationJson.RoundEven(nrm.Value.Y, 3),
                            ValidationJson.RoundEven(nrm.Value.Z, 3))
                        : null,
                };
            }
        }

        var (e0, _) = mesh.Distance(p0, u, lateral: false);
        var (e1, _) = mesh.Distance(p1, u, lateral: false);
        var ok = outside.Count == 0 && latMin >= -Tol && e0 >= -Tol && e1 >= -Tol;

        var outsideSlice = new JsonArray();
        for (var i = 0; i < Math.Min(3, outside.Count); i++)
            outsideSlice.Add(outside[i]);

        return new JsonObject
        {
            ["supported"] = true,
            ["length_mm"] = ValidationJson.RoundEven(length, 3),
            ["inside"] = outside.Count == 0,
            ["outside_samples"] = outsideSlice,
            ["lateral_clear_mm"] = double.IsFinite(latMin) ? ValidationJson.RoundEven(latMin, 3) : null,
            ["lateral_clear_at"] = latAt,
            ["end_gaps_mm"] = new JsonArray(
                double.IsFinite(e0) ? ValidationJson.RoundEven(e0, 3) : null,
                double.IsFinite(e1) ? ValidationJson.RoundEven(e1, 3) : null),
            ["ok"] = ok,
        };
    }

    public static double SegDistance(Vec3 p1, Vec3 p2, Vec3 q1, Vec3 q2)
    {
        var u = Vec3.Sub(p2, p1);
        var v = Vec3.Sub(q2, q1);
        var w = Vec3.Sub(p1, q1);
        var a = Vec3.Dot(u, u);
        var b = Vec3.Dot(u, v);
        var c = Vec3.Dot(v, v);
        var d = Vec3.Dot(u, w);
        var e = Vec3.Dot(v, w);
        var bigD = a * c - b * b;
        double sN = 0.0, sD = bigD, tN = 0.0, tD = bigD;

        if (bigD < 1e-9)
        {
            sN = 0.0;
            sD = 1.0;
            tN = e;
            tD = c;
        }
        else
        {
            sN = b * e - c * d;
            tN = a * e - b * d;
            if (sN < 0)
            {
                sN = 0.0;
                tN = e;
                tD = c;
            }
            else if (sN > sD)
            {
                sN = sD;
                tN = e + b;
                tD = c;
            }
        }

        if (tN < 0)
        {
            tN = 0.0;
            if (-d < 0)
                sN = 0.0;
            else if (-d > a)
                sN = sD;
            else
            {
                sN = -d;
                sD = a;
            }
        }
        else if (tN > tD)
        {
            tN = tD;
            if ((-d + b) < 0)
                sN = 0.0;
            else if ((-d + b) > a)
                sN = sD;
            else
            {
                sN = -d + b;
                sD = a;
            }
        }

        var sc = Math.Abs(sN) < 1e-9 ? 0.0 : sN / sD;
        var tc = Math.Abs(tN) < 1e-9 ? 0.0 : tN / tD;
        var dp = new Vec3(
            w.X + sc * u.X - tc * v.X,
            w.Y + sc * u.Y - tc * v.Y,
            w.Z + sc * u.Z - tc * v.Z);
        return Vec3.Norm(dp);
    }

    public static JsonObject Pairwise(IReadOnlyList<BarSegment> bars)
    {
        var clashes = new JsonArray();
        var touches = 0;

        for (var i = 0; i < bars.Count; i++)
        {
            var a = bars[i];
            for (var j = i + 1; j < bars.Count; j++)
            {
                var b = bars[j];
                var d = SegDistance(a.P0, a.P1, b.P0, b.P1);
                var need = a.Radius + b.Radius;
                if (d < need - Tol)
                {
                    clashes.Add(new JsonObject
                    {
                        ["a"] = new JsonArray(ValidationJson.DeepClone(a.SetId), a.Index),
                        ["b"] = new JsonArray(ValidationJson.DeepClone(b.SetId), b.Index),
                        ["distance_mm"] = ValidationJson.RoundEven(d, 2),
                        ["min_mm"] = ValidationJson.NumberNode(need),
                    });
                }
                else if (d <= need + Tol)
                {
                    touches++;
                }
            }
        }

        return new JsonObject
        {
            ["pairs"] = bars.Count * (bars.Count - 1) / 2,
            ["clashes"] = clashes,
            ["touches"] = touches,
        };
    }
}
