using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using CadMcp.Host.Core;
using static CadMcp.RevitHost.RebarHelpers;

namespace CadMcp.RevitHost;

/// <summary>
/// Rebar (STABILIZATION-01 S3 domain module): bar types derived from exact sources, host cover, rebar sets and stirrup
/// sets (from the template's own shapes, KR-02/03). Bars must lie inside the concrete of their host (postcondition).
/// Formerly in Ops and OpsKr.
/// </summary>
internal static class RebarOps
{
    public static readonly Dictionary<string, Func<OpContext, JsonNode>> Table = new(StringComparer.Ordinal)
    {
        ["model.derive_rebar_bar_type"] = DeriveRebarBarType,
        ["model.set_host_cover"] = SetHostCover,
        ["model.create_rebar_set"] = CreateRebarSet,
        ["model.create_stirrup_set"] = CreateStirrupSet,
    };

    /// <summary>
    /// Derive a new RebarBarType from an exact source type: own (different) material, explicit type parameters.
    /// Postconditions: nominal/model diameters equal the source; source type and source material digests unchanged.
    /// The source type is never renamed or edited (ADSK note: classes with extra indices are added by the user).
    /// </summary>
    private static JsonNode DeriveRebarBarType(OpContext ctx)
    {
        var source = Resolve.BarType(ctx.Doc, Json.Str(ctx.Args, "source", true));
        var newName = Json.Str(ctx.Args, "new_name", true)!;
        var mat = Resolve.Material(ctx.Doc, Json.Obj(ctx.Args, "material", true));
        var srcMat = BarMaterial(ctx.Doc, source);
        if (srcMat != null && srcMat.Id == mat.Id)
            throw new HostError(ErrorCodes.MaterialMismatch,
                $"Derived type '{newName}' must have its own material; '{mat.Name}' is the material of the source '{source.Name}'.");
        var spec = ctx.Args["type_params"] as JsonObject;
        var existing = new FilteredElementCollector(ctx.Doc).OfClass(typeof(RebarBarType)).Cast<RebarBarType>().Where(b => b.Name == newName).ToList();
        if (existing.Count > 0)
        {
            if (Json.Str(ctx.Args, "on_existing", false) != "verify")
                throw new HostError(ErrorCodes.NameConflict, $"RebarBarType '{newName}' already exists; nothing was created.");
            var ex = existing[0];
            var exMat = BarMaterial(ctx.Doc, ex);
            if (exMat?.Id != mat.Id)
                throw new HostError(ErrorCodes.MaterialMismatch, $"Existing type '{newName}' has material '{exMat?.Name}', expected '{mat.Name}'.");
            if (Math.Abs(ex.BarNominalDiameter - source.BarNominalDiameter) > 1e-9 || Math.Abs(ex.BarModelDiameter - source.BarModelDiameter) > 1e-9)
                throw new HostError(ErrorCodes.PostconditionFailed, $"Existing type '{newName}' diameter differs from '{source.Name}'.");
            var bad = Params.Mismatches(ex, spec);
            if (bad.Count > 0)
                throw new HostError(ErrorCodes.PostconditionFailed, $"Existing type '{newName}' differs from the requested type parameters.", new JsonObject { ["mismatches"] = bad });
            return new JsonObject
            {
                ["existing"] = true, ["verified"] = true, ["bar_type_id"] = ex.Id.Value, ["name"] = ex.Name,
                ["nominal_diameter_mm"] = Units.ToMm(ex.BarNominalDiameter), ["owned"] = Ownership.HasStamp(ex),
                ["material"] = new JsonObject { ["id"] = mat.Id.Value, ["name"] = mat.Name },
            };
        }
        var srcDigest = Ownership.Digest(source);
        var srcMatDigest = srcMat == null ? null : Ownership.Digest(srcMat);
        return ctx.Tx("derive rebar bar type", () =>
        {
            var dup = source.Duplicate(newName) as RebarBarType ?? throw new HostError(ErrorCodes.RevitApiError, "Duplicate did not return a RebarBarType.");
            var mp = dup.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM) ?? throw new HostError(ErrorCodes.NotFound, "Bar type has no Material parameter.");
            if (mp.IsReadOnly || !mp.Set(mat.Id)) throw new HostError(ErrorCodes.RevitApiError, "Revit refused the bar type material.");
            var set = Params.SetAll(dup, spec);
            ctx.Doc.Regenerate();
            if (Math.Abs(dup.BarNominalDiameter - source.BarNominalDiameter) > 1e-9 || Math.Abs(dup.BarModelDiameter - source.BarModelDiameter) > 1e-9)
                throw new HostError(ErrorCodes.PostconditionFailed, "Derived type diameter differs from the source. Rolled back.");
            if (Ownership.Digest(source) != srcDigest)
                throw new HostError(ErrorCodes.PostconditionFailed, $"Source type '{source.Name}' changed during derivation. Rolled back.");
            if (srcMat != null && Ownership.Digest(srcMat) != srcMatDigest)
                throw new HostError(ErrorCodes.PostconditionFailed, $"Source material '{srcMat.Name}' changed during derivation. Rolled back.");
            if (BarMaterial(ctx.Doc, dup)?.Id != mat.Id)
                throw new HostError(ErrorCodes.PostconditionFailed, "Derived type material was not applied. Rolled back.");
            Ownership.Stamp(dup, ctx.RequestId, "rebar_bar_type");
            return (JsonNode)new JsonObject
            {
                ["bar_type_id"] = dup.Id.Value, ["name"] = dup.Name, ["nominal_diameter_mm"] = Units.ToMm(dup.BarNominalDiameter),
                ["material"] = new JsonObject { ["id"] = mat.Id.Value, ["name"] = mat.Name },
                ["source"] = new JsonObject
                {
                    ["id"] = source.Id.Value, ["name"] = source.Name, ["digest_unchanged"] = true,
                    ["material"] = srcMat == null ? null : new JsonObject { ["id"] = srcMat.Id.Value, ["name"] = srcMat.Name },
                },
                ["parameters"] = set,
            };
        });
    }

    private static JsonNode SetHostCover(OpContext ctx)
    {
        var host = Resolve.Element<Element>(ctx.Doc, Json.Long(ctx.Args, "host_id", true), "Host");
        ctx.RequireModifiable(host, "Host");
        if (!RebarHostData.IsValidHost(host)) throw new HostError(ErrorCodes.InvalidHost, "Element is not a valid rebar host.");
        var faces = new (string Key, BuiltInParameter Bip)[]
        {
            ("top", BuiltInParameter.CLEAR_COVER_TOP), ("bottom", BuiltInParameter.CLEAR_COVER_BOTTOM), ("other", BuiltInParameter.CLEAR_COVER_OTHER),
        };
        return ctx.Tx("set host cover", () =>
        {
            var report = new JsonObject();
            // pass 1: create named cover types, so other faces may reference them by exact name
            var created = new Dictionary<string, RebarCoverType>(StringComparer.Ordinal);
            foreach (var (key, _) in faces)
            {
                if (ctx.Args[key] is not JsonObject spec || spec["create"] is not JsonObject create) continue;
                var name = Json.Str(create, "name", true)!;
                if (new FilteredElementCollector(ctx.Doc).OfClass(typeof(RebarCoverType)).Any(c => c.Name == name))
                    throw new HostError(ErrorCodes.NameConflict, $"RebarCoverType '{name}' already exists.");
                var nct = RebarCoverType.Create(ctx.Doc, name, Units.FromMm(Json.Dbl(create, "distance_mm", true)!.Value));
                Ownership.Stamp(nct, ctx.RequestId, "rebar_cover_type");
                created[key] = nct;
            }
            // pass 2: assign
            foreach (var (key, bip) in faces)
            {
                if (ctx.Args[key] is not JsonObject spec) continue;
                var ct = created.TryGetValue(key, out var c0) ? c0 : Resolve.CoverType(ctx.Doc, Json.Str(spec, "name", true));
                var p = host.get_Parameter(bip) ?? throw new HostError(ErrorCodes.NotFound, $"Host has no {bip} parameter.");
                if (!p.Set(ct.Id)) throw new HostError(ErrorCodes.RevitApiError, $"Revit refused cover type for {key}.");
                report[key] = new JsonObject { ["cover_type_id"] = ct.Id.Value, ["name"] = ct.Name, ["distance_mm"] = Units.ToMm(ct.CoverDistance) };
            }
            Ownership.Refresh(host);
            return (JsonNode)new JsonObject { ["host_id"] = host.Id.Value, ["cover"] = report };
        });
    }

    private static JsonNode CreateRebarSet(OpContext ctx)
    {
        var host = Resolve.Element<Element>(ctx.Doc, Json.Long(ctx.Args, "host_id", true), "Host");
        ctx.RequireModifiable(host, "Host");
        if (!RebarHostData.IsValidHost(host)) throw new HostError(ErrorCodes.InvalidHost, "Element is not a valid rebar host.");
        var barType = Resolve.BarType(ctx.Doc, Json.Str(ctx.Args, "bar_type", true));
        if (Json.Str(ctx.Args, "expect_bar_material", false) is { } expectMat && BarMaterial(ctx.Doc, barType)?.Name != expectMat)
            throw new HostError(ErrorCodes.MaterialMismatch,
                $"Bar type '{barType.Name}' has material '{BarMaterial(ctx.Doc, barType)?.Name}', expected '{expectMat}'. Nothing was created.");
        var start = Units.Point(Json.Obj(ctx.Args, "start", true));
        var end = Units.Point(Json.Obj(ctx.Args, "end", true));
        var dirSpec = Json.Obj(ctx.Args, "array_direction", true);
        var dir = new XYZ(Json.Dbl(dirSpec, "x", true)!.Value, Json.Dbl(dirSpec, "y", true)!.Value, Json.Dbl(dirSpec, "z", true)!.Value);
        if (dir.GetLength() < 1e-9) throw new HostError(ErrorCodes.BadRequest, "array_direction must be non-zero.");
        dir = dir.Normalize();
        var axis = end - start;
        if (axis.GetLength() < 1e-9) throw new HostError(ErrorCodes.BadRequest, "start and end coincide.");
        if (Math.Abs(axis.Normalize().DotProduct(dir)) > 1e-6)
            throw new HostError(ErrorCodes.BadRequest, "array_direction must be perpendicular to the bar axis.");
        var layout = Json.Obj(ctx.Args, "layout", true);
        var rule = Json.Str(layout, "rule", true);
        var count = (int)(Json.Long(layout, "count", rule != "single") ?? 1);
        var spacing = Json.Dbl(layout, "spacing_mm", rule != "single");
        var instParams = ctx.Args["instance_params"] as JsonObject;
        return ctx.Tx("create rebar set", () =>
        {
            // Revit 2026+ overload with BarTerminationsData (no hooks / end treatments by default);
            // call pattern taken from BIMwright v2.5.2 CreateRebarSetHandler (Apache-2.0).
            using var terms = new BarTerminationsData(ctx.Doc);
            var rebar = Rebar.CreateFromCurves(ctx.Doc, RebarStyle.Standard, barType, host, dir,
                new List<Curve> { Line.CreateBound(start, end) }, terms, true, true)
                ?? throw new HostError(ErrorCodes.RevitApiError, "Rebar.CreateFromCurves returned null.");
            var acc = rebar.GetShapeDrivenAccessor() ?? throw new HostError(ErrorCodes.RevitApiError, "Rebar is not shape-driven.");
            switch (rule)
            {
                case "single":
                    acc.SetLayoutAsSingle();
                    break;
                case "fixed_number":
                    if (count < 2) throw new HostError(ErrorCodes.BadRequest, "fixed_number requires count >= 2.");
                    acc.SetLayoutAsFixedNumber(count, Units.FromMm(spacing!.Value * (count - 1)), true, true, true);
                    break;
                case "maximum_spacing":
                    acc.SetLayoutAsMaximumSpacing(Units.FromMm(spacing!.Value), Units.FromMm(spacing.Value * (count - 1)), true, true, true);
                    break;
                default:
                    throw new HostError(ErrorCodes.BadRequest, "layout.rule must be single | fixed_number | maximum_spacing.");
            }
            var set = Params.SetAll(rebar, instParams);
            ctx.Doc.Regenerate();
            RequireBarsInsideHost(rebar, host, barType, ConcreteAlso(ctx));
            Ownership.Stamp(rebar, ctx.RequestId, "rebar_set");
            return (JsonNode)new JsonObject
            {
                ["rebar_id"] = rebar.Id.Value, ["host_id"] = host.Id.Value, ["bar_type"] = barType.Name, ["bar_type_id"] = barType.Id.Value,
                ["quantity"] = rebar.Quantity, ["positions"] = rebar.NumberOfBarPositions, ["layout_rule"] = rebar.LayoutRule.ToString(),
                ["parameters"] = set,
            };
        });
    }

    /// <summary>
    /// Postcondition: every bar position (centerline +/- radius) lies within the host's concrete solids.
    /// Solids are taken from the host's own geometry (nested anchor families excluded). Violations roll back.
    /// </summary>
    /// <summary>
    /// Further owned concrete elements a bar may pass through besides its host (a footing modelled as a slab plus a
    /// column: the pedestal starters cross both). The bar must still lie entirely inside the union — no relaxation.
    /// </summary>
    private static List<Element> ConcreteAlso(OpContext ctx)
    {
        var list = new List<Element>();
        foreach (var n in ctx.Args["also_inside_ids"] as JsonArray ?? new JsonArray())
        {
            var e = ctx.Doc.GetElement(Resolve.Id(n!.GetValue<long>())) ?? throw new HostError(ErrorCodes.NotFound, "also_inside element not found.");
            ctx.RequireModifiable(e, "Concrete element");
            list.Add(e);
        }
        return list;
    }

    private static void RequireBarsInsideHost(Rebar rebar, Element host, RebarBarType barType, List<Element>? also = null)
    {
        var opts = new Options { DetailLevel = ViewDetailLevel.Fine, ComputeReferences = false };
        var solids = new List<Solid>();
        foreach (var el in new[] { host }.Concat(also ?? new List<Element>()))
        foreach (var g in el.get_Geometry(opts) ?? throw new HostError(ErrorCodes.InvalidHost, "Host has no geometry."))
        {
            if (g is Solid s && s.Volume > 1e-9) solids.Add(s);
            else if (g is GeometryInstance gi)
                foreach (var gg in gi.GetInstanceGeometry())
                    if (gg is Solid s2 && s2.Volume > 1e-9) solids.Add(s2);
        }
        if (solids.Count == 0) throw new HostError(ErrorCodes.InvalidHost, "Host has no concrete solid.");
        var r = barType.BarModelDiameter / 2 * 0.999; // surface lines just inside the nominal bar surface
        var tol = Units.FromMm(0.5);
        var opt = new SolidCurveIntersectionOptions { ResultType = SolidCurveIntersectionMode.CurveSegmentsInside };
        double InsideLength(Curve c)
        {
            double sum = 0;
            foreach (var s in solids)
            {
                var res = s.IntersectWithCurve(c, opt);
                for (var k = 0; k < res.SegmentCount; k++) sum += res.GetCurveSegment(k).Length;
            }
            return sum;
        }
        for (var i = 0; i < rebar.NumberOfBarPositions; i++)
        {
            foreach (var c in rebar.GetTransformedCenterlineCurves(false, true, true, MultiplanarOption.IncludeOnlyPlanarCurves, i))
            {
                var probes = new List<Curve> { c };
                if (c is Line ln)
                {
                    var d = ln.Direction;
                    var u = Math.Abs(d.DotProduct(XYZ.BasisZ)) < 0.9 ? d.CrossProduct(XYZ.BasisZ).Normalize() : d.CrossProduct(XYZ.BasisX).Normalize();
                    var w = d.CrossProduct(u).Normalize();
                    foreach (var o in new[] { u * r, -u * r, w * r, -w * r })
                        probes.Add(Line.CreateBound(ln.GetEndPoint(0) + o, ln.GetEndPoint(1) + o));
                }
                foreach (var pc in probes)
                {
                    var inside = InsideLength(pc);
                    if (inside < pc.Length - tol)
                        throw new HostError(ErrorCodes.InvalidHost,
                            $"Postcondition failed: bar position {i} is not fully inside the host concrete " +
                            $"({Units.ToMm(inside)} of {Units.ToMm(pc.Length)} mm inside, bar surface included). Rolled back.",
                            new JsonObject { ["bar_position"] = i });
                }
            }
        }
    }

    /// <summary>
    /// A closed stirrup set from a polygon of centreline corners (mm) in a plane normal to array_direction, laid out along
    /// array_direction. The shape is taken ONLY from the document's existing rebar shapes (useExistingShapeIfPossible,
    /// createNewShape = false): whether the template has a matching stirrup shape is part of the result. Hooks are exact
    /// RebarHookType names (or none). The bars must lie inside the host (same postcondition as straight sets).
    /// </summary>
    private static JsonNode CreateStirrupSet(OpContext ctx)
    {
        var host = Resolve.Element<Element>(ctx.Doc, Json.Long(ctx.Args, "host_id", true), "Host");
        ctx.RequireModifiable(host, "Host");
        if (!RebarHostData.IsValidHost(host)) throw new HostError(ErrorCodes.InvalidHost, "Element is not a valid rebar host.");
        var barType = Resolve.BarType(ctx.Doc, Json.Str(ctx.Args, "bar_type", true));
        var pts = (ctx.Args["corners"] as JsonArray ?? throw new HostError(ErrorCodes.BadRequest, "corners required"))
            .Select(n => Units.Point(n!.AsObject())).ToList();
        if (pts.Count < 3) throw new HostError(ErrorCodes.BadRequest, "A stirrup needs at least 3 corners.");
        var dirSpec = Json.Obj(ctx.Args, "array_direction", true);
        var dir = new XYZ(Json.Dbl(dirSpec, "x", true)!.Value, Json.Dbl(dirSpec, "y", true)!.Value, Json.Dbl(dirSpec, "z", true)!.Value).Normalize();
        RebarHookType? Hook(string key) => Json.Str(ctx.Args, key, false) is { } hn
            ? NameMatch.ResolveExact(new FilteredElementCollector(ctx.Doc).OfClass(typeof(RebarHookType)).Cast<RebarHookType>(), h => h.Name, hn, "Hook type")
            : null;
        var hs = Hook("hook_start");
        var he = Hook("hook_end");
        RebarTerminationOrientation Orient(string key) => (Json.Str(ctx.Args, key, false) ?? "left") == "right" ? RebarTerminationOrientation.Right : RebarTerminationOrientation.Left;
        var layout = Json.Obj(ctx.Args, "layout", true);
        var count = (int)(Json.Long(layout, "count", true) ?? 2);
        var spacing = Json.Dbl(layout, "spacing_mm", true)!.Value;
        var instParams = ctx.Args["instance_params"] as JsonObject;
        return ctx.Tx("create stirrup set", () =>
        {
            var curves = new List<Curve>();
            for (var i = 0; i < pts.Count; i++) curves.Add(Line.CreateBound(pts[i], pts[(i + 1) % pts.Count]));
            using var terms = new BarTerminationsData(ctx.Doc);
            if (hs != null) terms.HookTypeIdAtStart = hs.Id;
            if (he != null) terms.HookTypeIdAtEnd = he.Id;
            terms.TerminationOrientationAtStart = Orient("hook_orientation_start");
            terms.TerminationOrientationAtEnd = Orient("hook_orientation_end");
            Rebar? rebar;
            try
            {
                rebar = Rebar.CreateFromCurves(ctx.Doc, RebarStyle.StirrupTie, barType, host, dir, curves, terms, true, false);
            }
            catch (Exception ex)
            {
                throw new HostError(ErrorCodes.RevitApiError, $"No stirrup could be created from the template's shapes: {ex.Message}",
                    new JsonObject { ["exception"] = ex.GetType().Name });
            }
            if (rebar == null) throw new HostError(ErrorCodes.NotFound, "The template has no rebar shape matching this stirrup (createNewShape = false). Nothing was created.");
            var acc = rebar.GetShapeDrivenAccessor() ?? throw new HostError(ErrorCodes.RevitApiError, "Rebar is not shape-driven.");
            if (count < 2) throw new HostError(ErrorCodes.BadRequest, "layout.count must be >= 2.");
            acc.SetLayoutAsFixedNumber(count, Units.FromMm(spacing * (count - 1)), true, true, true);
            var set = Params.SetAll(rebar, instParams);
            ctx.Doc.Regenerate();
            RequireBarsInsideHost(rebar, host, barType);
            Ownership.Stamp(rebar, ctx.RequestId, "stirrup_set");
            var shape = ctx.Doc.GetElement(rebar.GetShapeId()) as RebarShape;
            return (JsonNode)new JsonObject
            {
                ["rebar_id"] = rebar.Id.Value, ["host_id"] = host.Id.Value, ["bar_type"] = barType.Name, ["shape"] = shape?.Name,
                ["shape_id"] = shape?.Id.Value, ["quantity"] = rebar.Quantity, ["hook_start"] = hs?.Name, ["hook_end"] = he?.Name,
                ["bar_length_mm"] = Units.ToMm(rebar.get_Parameter(BuiltInParameter.REBAR_ELEM_LENGTH)?.AsDouble() ?? 0), ["parameters"] = set,
            };
        });
    }
}
