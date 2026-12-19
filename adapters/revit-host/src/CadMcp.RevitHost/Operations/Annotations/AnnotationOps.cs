using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using CadMcp.Host.Core;
using static CadMcp.RevitHost.CatalogJson;
using static CadMcp.RevitHost.ViewHelpers;

namespace CadMcp.RevitHost;

/// <summary>
/// Annotations (STABILIZATION-01 S3 domain module), all native and associative: Dimension on real face references,
/// dimension chains to rebar extents, SpotDimension, IndependentTag, MultiReferenceAnnotation. No detail lines or text are
/// used to imitate annotations.
///  - annot.set_mra_text_background: give an owned multi-rebar annotation an owned derived type whose dimension style has
///    an opaque (or transparent) text background (GOST 2.307 interrupts axis lines at a dimension number; in Revit that is
///    the opaque background of the dimension text: an equality text such as '200x4=800' cannot be moved through the API).
///    The ADSK types are never modified: copies '&lt;name&gt; - фон непрозрачный' are created once and reused;
///  - KR-06 comparison sheets: view-specific family instances (point-based, or curve-based along a straight line) and text
///    notes in an owned view; template types are only activated (declared), never modified;
///  - placement (AnnotationOps.Placement.cs): annot.adjust_dimension_text keeps dimension values off grid lines and moves
///    values of too-short segments outside (DimensionSegment / Dimension.TextPosition, paper distances x view scale);
///    annot.place_tag_clear moves an owned tag head to the first candidate where the tag and its leader are clear of other
///    annotations and section / grid heads in the view.
/// Formerly in OpsDoc, OpsDoc21, OpsDoc22, OpsAnnotTypes and OpsDrafting.
/// </summary>
internal static partial class AnnotationOps
{
    public static readonly Dictionary<string, Func<OpContext, JsonNode>> Table = new(StringComparer.Ordinal)
    {
        ["annot.set_mra_text_background"] = SetMraTextBackground,
        ["annot.dimension_faces"] = DimensionFaces,
        ["annot.spot_elevation"] = SpotElevation,
        ["annot.tag"] = Tag,
        ["annot.multi_rebar"] = MultiRebar,
        ["annot.dimension_rebar_extents"] = DimensionRebarExtents,
        ["annot.adjust_dimension_text"] = AdjustDimensionText,
        ["annot.place_tag_clear"] = PlaceTagClear,
        ["annot.place_detail_item"] = PlaceDetailItem,
        ["annot.text_note"] = TextNoteOp,
    };

    private static JsonNode SetMraTextBackground(OpContext ctx)
    {
        var mra = Resolve.Element<MultiReferenceAnnotation>(ctx.Doc, Json.Long(ctx.Args, "mra_id", true), "Multi-rebar annotation");
        ctx.RequireModifiable(mra, "Multi-rebar annotation");
        var bg = Json.Str(ctx.Args, "background", false) ?? "opaque";
        var want = bg switch { "opaque" => 0, "transparent" => 1, _ => throw new HostError(ErrorCodes.BadRequest, "background must be opaque | transparent.") };
        var mt = (MultiReferenceAnnotationType)ctx.Doc.GetElement(mra.GetTypeId());
        var ds = (DimensionType)ctx.Doc.GetElement(mt.DimensionStyleId);
        if (Background(ds) == want)
            return new JsonObject { ["mra_id"] = mra.Id.Value, ["mra_type"] = mt.Name, ["dimension_style"] = ds.Name, ["changed"] = false };
        // '|' is not allowed in Revit type names (B2.2 run 13)
        var suffix = want == 0 ? " - фон непрозрачный" : " - фон прозрачный";
        return ctx.Tx("mra text background", () =>
        {
            // reuse the owned derived types if this run (or an earlier one) created them; never touch the ADSK originals
            var dsName = ds.Name.EndsWith(suffix, StringComparison.Ordinal) ? ds.Name : ds.Name + suffix;
            var dsNew = new FilteredElementCollector(ctx.Doc).OfClass(typeof(DimensionType)).Cast<DimensionType>().FirstOrDefault(x => x.Name == dsName);
            if (dsNew == null)
            {
                dsNew = (DimensionType)ds.Duplicate(dsName);
                dsNew.get_Parameter(BuiltInParameter.DIM_TEXT_BACKGROUND).Set(want);
                Ownership.Stamp(dsNew, ctx.RequestId, "dimension_type");
            }
            else if (!Ownership.IsHostCreated(dsNew) || Background(dsNew) != want)
                throw new HostError(ErrorCodes.NameConflict, $"Dimension type '{dsName}' exists but is not the host's derived type with this background.");
            var mtName = mt.Name.EndsWith(suffix, StringComparison.Ordinal) ? mt.Name : mt.Name + suffix;
            var mtNew = new FilteredElementCollector(ctx.Doc).OfClass(typeof(MultiReferenceAnnotationType)).Cast<MultiReferenceAnnotationType>().FirstOrDefault(x => x.Name == mtName);
            if (mtNew == null)
            {
                mtNew = (MultiReferenceAnnotationType)mt.Duplicate(mtName);
                mtNew.DimensionStyleId = dsNew.Id;
                Ownership.Stamp(mtNew, ctx.RequestId, "mra_type");
            }
            else if (!Ownership.IsHostCreated(mtNew) || mtNew.DimensionStyleId != dsNew.Id)
                throw new HostError(ErrorCodes.NameConflict, $"Multi-rebar annotation type '{mtName}' exists but is not the host's derived type.");
            mra.ChangeTypeId(mtNew.Id);
            ctx.Doc.Regenerate();
            var dim = ctx.Doc.GetElement(mra.DimensionId) as Dimension;
            var now = dim == null ? null : ctx.Doc.GetElement(dim.GetTypeId()) as DimensionType;
            if (now == null || Background(now) != want)
                throw new HostError(ErrorCodes.PostconditionFailed, "The annotation's dimension does not show the requested text background. Rolled back.");
            return (JsonNode)new JsonObject
            {
                ["mra_id"] = mra.Id.Value, ["changed"] = true, ["mra_type"] = mtNew.Name, ["mra_type_id"] = mtNew.Id.Value,
                ["dimension_style"] = now.Name, ["dimension_style_id"] = now.Id.Value, ["text_background"] = bg,
                ["source_mra_type"] = mt.Name, ["source_dimension_style"] = ds.Name,
            };
        });
    }

    private static T TypeByName<T>(Document doc, string? name, string what, Func<T, bool>? filter = null) where T : ElementType =>
        NameMatch.ResolveExact(new FilteredElementCollector(doc).OfClass(typeof(T)).Cast<T>().Where(t => filter == null || filter(t)),
            t => t.Name, name ?? "", what);

    /// <summary>
    /// Planar faces visible in the view, each paired with a reference usable for annotation in the project.
    /// Faces of family instances come from instance geometry, but Revit returns symbol-level references for them
    /// (stable form "symbolUid:N:SURFACE"); these do not display in project views (B1b run 2). They are converted to
    /// instance references "instanceUid:0:INSTANCE:symbolUid:N:SURFACE" via ParseFromStableRepresentation.
    /// </summary>
    private static List<(PlanarFace Face, Reference Ref)> Faces(Element e, View view)
    {
        var doc = e.Document;
        var opts = new Options { ComputeReferences = true, View = view, IncludeNonVisibleObjects = false };
        var faces = new List<(PlanarFace, Reference)>();
        void Add(GeometryElement? ge, bool fromInstance)
        {
            if (ge == null) return;
            foreach (var g in ge)
            {
                if (g is Solid s && s.Volume > 1e-9)
                    foreach (Face f in s.Faces)
                    {
                        if (f is not PlanarFace pf || pf.Reference == null) continue;
                        var r = pf.Reference;
                        if (fromInstance && e is FamilyInstance)
                        {
                            var stable = r.ConvertToStableRepresentation(doc);
                            if (!stable.Contains(":INSTANCE:"))
                                r = Reference.ParseFromStableRepresentation(doc, e.UniqueId + ":0:INSTANCE:" + stable);
                        }
                        faces.Add((pf, r));
                    }
                if (g is GeometryInstance gi) Add(gi.GetInstanceGeometry(), true);
            }
        }
        Add(e.get_Geometry(opts), false);
        return faces;
    }

    private static XYZ Axis(string? a) => a switch
    {
        "x" => XYZ.BasisX, "y" => XYZ.BasisY, "z" => XYZ.BasisZ,
        _ => throw new HostError(ErrorCodes.BadRequest, "axis must be x | y | z."),
    };

    private static JsonObject VisibilityJson(Document doc, View v, BuiltInCategory cat)
    {
        var tpl = v.ViewTemplateId != ElementId.InvalidElementId ? doc.GetElement(v.ViewTemplateId) as View : null;
        var c = Category.GetCategory(doc, cat);
        return new JsonObject
        {
            ["view_template"] = tpl?.Name,
            ["category_hidden_in_view"] = c != null && v.GetCategoryHidden(c.Id),
            ["category_hidden_in_template"] = tpl != null && c != null && tpl.GetCategoryHidden(c.Id),
        };
    }

    private static JsonNode DimensionFaces(OpContext ctx)
    {
        var v = OwnedView(ctx);
        var e = Resolve.Element<Element>(ctx.Doc, Json.Long(ctx.Args, "element_id", true), "Element");
        var axis = Axis(Json.Str(ctx.Args, "axis", true));
        var mode = Json.Str(ctx.Args, "faces", false) ?? "extreme";
        var off = Units.FromMm(Json.Dbl(ctx.Args, "offset_mm", false) ?? 300);
        var dimType = Json.Str(ctx.Args, "dimension_type", false) is { } dtn
            ? TypeByName<DimensionType>(ctx.Doc, dtn, "Linear dimension type", t => t.StyleType == DimensionStyleType.Linear) : null;
        if (Math.Abs(axis.DotProduct(v.ViewDirection)) > 1e-6)
            throw new HostError(ErrorCodes.BadRequest, "Dimension axis must lie in the view plane.");
        // faces of the element and of further elements forming one structure (e.g. a footing modelled as a slab plus a
        // column): coincident faces are merged by position, so chains read as for one stepped element (450 | 1050)
        var elems = new List<Element> { e };
        foreach (var n in ctx.Args["with_element_ids"] as JsonArray ?? new JsonArray())
            elems.Add(Resolve.Element<Element>(ctx.Doc, n!.GetValue<long>(), "Element"));
        var faces = elems.SelectMany(x => Faces(x, v)).Where(f => Math.Abs(Math.Abs(f.Face.FaceNormal.DotProduct(axis)) - 1) < 1e-6).ToList();
        var byPos = faces.GroupBy(f => Math.Round(f.Face.Origin.DotProduct(axis), 6)).OrderBy(g => g.Key).Select(g => g.First()).ToList();
        if (byPos.Count < 2) throw new HostError(ErrorCodes.NotFound, $"Fewer than two planar faces perpendicular to the axis are visible in this view ({byPos.Count}).");
        var chosen = mode switch
        {
            "all" => byPos,
            "extreme" => new List<(PlanarFace Face, Reference Ref)> { byPos.First(), byPos.Last() },
            "inner" => byPos.Count > 2 ? byPos.Skip(1).Take(byPos.Count - 2).ToList()
                       : throw new HostError(ErrorCodes.NotFound, "No inner faces between the extreme faces."),
            _ => throw new HostError(ErrorCodes.BadRequest, "faces must be extreme | all | inner."),
        };
        if (chosen.Count + ((ctx.Args["grid_ids"] as JsonArray)?.Count ?? 0) < 2)
            throw new HostError(ErrorCodes.NotFound, "A dimension needs at least two references.");
        var ordered = chosen.Select(f => (Pos: f.Face.Origin.DotProduct(axis), Ref: f.Ref)).ToList();
        foreach (var gid in (ctx.Args["grid_ids"] as JsonArray ?? new JsonArray()).Select(n => n!.GetValue<long>()))
        {
            var g = Resolve.Element<Grid>(ctx.Doc, gid, "Grid");
            if (g.Curve is not Line gl || Math.Abs(gl.Direction.DotProduct(axis)) > 1e-6)
                throw new HostError(ErrorCodes.BadRequest, $"Grid {gid} is not a straight line perpendicular to the dimension axis.");
            ordered.Add((gl.Origin.DotProduct(axis), new Reference(g)));
        }
        ordered = ordered.OrderBy(o => o.Pos).ToList();
        var refs = new ReferenceArray();
        foreach (var o in ordered) refs.Append(o.Ref);
        var bbs = elems.Select(x => x.get_BoundingBox(null)).Where(b => b != null).ToList();
        var bmin = new XYZ(bbs.Min(b => b!.Min.X), bbs.Min(b => b!.Min.Y), bbs.Min(b => b!.Min.Z));
        var bmax = new XYZ(bbs.Max(b => b!.Max.X), bbs.Max(b => b!.Max.Y), bbs.Max(b => b!.Max.Z));
        var c = (bmin + bmax) / 2;
        var half = (bmax - bmin) / 2;
        var p = v.ViewDirection.CrossProduct(axis).Normalize();
        var hp = Math.Abs(p.X) * half.X + Math.Abs(p.Y) * half.Y + Math.Abs(p.Z) * half.Z;
        // side: "near" (default, -p side as in B1/B2) or "far" (+p side), e.g. FOK plan: totals on top, chains below
        var far = Json.Str(ctx.Args, "side", false) == "far";
        var basePt = far ? c + p * (hp + off) : c - p * (hp + off);
        var line = Line.CreateBound(basePt - axis * 10, basePt + axis * 10);
        return ctx.Tx("dimension faces", () =>
        {
            var d = ctx.Doc.Create.NewDimension(v, line, refs) ?? throw new HostError(ErrorCodes.RevitApiError, "NewDimension returned null.");
            if (dimType != null) d.ChangeTypeId(dimType.Id);
            Ownership.Stamp(d, ctx.RequestId, "dimension");
            var values = d.NumberOfSegments > 0
                ? new JsonArray(d.Segments.Cast<DimensionSegment>().Select(s => (JsonNode)JsonValue.Create(Units.ToMm(s.Value ?? 0))!).ToArray())
                : new JsonArray(JsonValue.Create(Units.ToMm(d.Value ?? 0)));
            return (JsonNode)new JsonObject { ["dimension_id"] = d.Id.Value, ["references"] = refs.Size, ["values_mm"] = values,
                ["reference_kind"] = "planar faces of element geometry (associative)",
                ["references_stable"] = new JsonArray(ordered.Select(o => (JsonNode)JsonValue.Create(o.Ref.ConvertToStableRepresentation(ctx.Doc))!).ToArray()),
                ["visibility"] = VisibilityJson(ctx.Doc, v, BuiltInCategory.OST_Dimensions) };
        });
    }

    private static JsonNode SpotElevation(OpContext ctx)
    {
        var v = OwnedView(ctx);
        var e = Resolve.Element<Element>(ctx.Doc, Json.Long(ctx.Args, "element_id", true), "Element");
        var which = Json.Str(ctx.Args, "face", true);
        var spotType = TypeByName<SpotDimensionType>(ctx.Doc, Json.Str(ctx.Args, "spot_type", true), "Spot elevation type",
            t => t.StyleType == DimensionStyleType.SpotElevation);
        var off = Units.FromMm(Json.Dbl(ctx.Args, "leader_offset_mm", false) ?? 400);
        var down = which == "bottom";
        var atZ = which == "top_at_z" ? Units.FromMm(Json.Dbl(ctx.Args, "z_mm", true)!.Value) : (double?)null;
        var faces = Faces(e, v).Where(f => Math.Abs(Math.Abs(f.Face.FaceNormal.Z) - 1) < 1e-6 && f.Face.FaceNormal.Z * (down ? -1 : 1) > 0).ToList();
        if (atZ != null) faces = faces.Where(f => Math.Abs(f.Face.Origin.Z - atZ.Value) < Units.FromMm(0.5)).ToList();
        if (faces.Count == 0) throw new HostError(ErrorCodes.NotFound, "No horizontal face of the requested kind is visible in this view.");
        var pick = down ? faces.OrderBy(f => f.Face.Origin.Z).First() : faces.OrderByDescending(f => f.Face.Origin.Z).First();
        var face = pick.Face;
        var bbf = face.GetBoundingBox();
        // pick a point that is really on the face: ring-shaped faces have no material at their bbox centre
        UV? uvOn = null;
        foreach (var t in new[] { 0.5, 0.1, 0.9, 0.25, 0.75, 0.05, 0.95 })
            foreach (var t2 in new[] { 0.5, 0.1, 0.9 })
            {
                var cand = new UV(bbf.Min.U + (bbf.Max.U - bbf.Min.U) * t, bbf.Min.V + (bbf.Max.V - bbf.Min.V) * t2);
                if (uvOn == null && face.IsInside(cand)) uvOn = cand;
            }
        var origin = face.Evaluate(uvOn ?? (bbf.Min + bbf.Max) / 2);
        var right = v.RightDirection; var up = v.UpDirection;
        // Optional position along the visible face: near its start/end (seen from the view) with an inset, e.g. clear of
        // a dimension in the middle (B2.1, FM1-02). Candidate points are sampled on the face and must lie on it.
        var along = Json.Str(ctx.Args, "along", false);
        if (along is "start" or "end")
        {
            var inset = Units.FromMm(Json.Dbl(ctx.Args, "inset_mm", false) ?? 100);
            var pts = new List<XYZ>();
            for (var i = 0; i <= 40; i++)
                for (var j = 0; j <= 40; j++)
                {
                    var uv = new UV(bbf.Min.U + (bbf.Max.U - bbf.Min.U) * i / 40.0, bbf.Min.V + (bbf.Max.V - bbf.Min.V) * j / 40.0);
                    if (face.IsInside(uv)) pts.Add(face.Evaluate(uv));
                }
            if (pts.Count == 0) throw new HostError(ErrorCodes.NotFound, "No point found on the face.");
            var ext = along == "end" ? pts.Max(q => q.DotProduct(right)) : pts.Min(q => q.DotProduct(right));
            var target = ext + (along == "end" ? -inset : inset);
            origin = pts.OrderBy(q => Math.Abs(q.DotProduct(right) - target)).First();
        }
        var leader = (bool?)ctx.Args["leader"] ?? true;
        var bend = origin + up * off + right * off;
        var end = bend + right * off;
        // Column of level marks (IA-02): the symbol sits on a horizontal extension line at a common x, a paper offset
        // beyond the element's extreme on the requested side, so several marks of one section align vertically.
        if (Json.Obj(ctx.Args, "column", false) is { } col)
        {
            var side = Json.Str(col, "side", false) ?? "left";
            var sgn = side == "right" ? 1.0 : side == "left" ? -1.0 : throw new HostError(ErrorCodes.BadRequest, "column.side must be left | right.");
            var ebb = e.get_BoundingBox(v) ?? e.get_BoundingBox(null);
            var corners = new[] { ebb.Min, ebb.Max, new XYZ(ebb.Min.X, ebb.Max.Y, ebb.Min.Z), new XYZ(ebb.Max.X, ebb.Min.Y, ebb.Max.Z),
                                  new XYZ(ebb.Min.X, ebb.Min.Y, ebb.Max.Z), new XYZ(ebb.Max.X, ebb.Max.Y, ebb.Min.Z) };
            var extreme = sgn > 0 ? corners.Max(q => q.DotProduct(right)) : corners.Min(q => q.DotProduct(right));
            var colX = extreme + sgn * Units.FromMm((Json.Dbl(col, "offset_mm", false) ?? 10) * v.Scale);
            var shoulder = Units.FromMm((Json.Dbl(col, "shoulder_mm", false) ?? 3) * v.Scale);
            bend = origin + right * (colX - sgn * shoulder - origin.DotProduct(right));
            end = origin + right * (colX - origin.DotProduct(right));
            leader = true;
        }
        return ctx.Tx("spot elevation", () =>
        {
            var s = leader
                ? ctx.Doc.Create.NewSpotElevation(v, pick.Ref, origin, bend, end, origin, true)
                : ctx.Doc.Create.NewSpotElevation(v, pick.Ref, origin, origin, origin, origin, false)
                ?? throw new HostError(ErrorCodes.RevitApiError, "NewSpotElevation returned null.");
            s.ChangeTypeId(spotType.Id);
            Ownership.Stamp(s, ctx.RequestId, "spot_elevation");
            ctx.Doc.Regenerate();
            return (JsonNode)new JsonObject { ["spot_id"] = s.Id.Value, ["face"] = which, ["face_z_mm"] = Units.ToMm(origin.Z), ["spot_type"] = spotType.Name,
                ["has_leader"] = leader, ["origin_mm"] = Units.PointJson(origin), ["leader_end_mm"] = leader ? Units.PointJson(end) : null,
                ["display"] = s.ValueString, ["visibility"] = VisibilityJson(ctx.Doc, v, BuiltInCategory.OST_SpotElevations) };
        });
    }

    private static JsonNode Tag(OpContext ctx)
    {
        var v = OwnedView(ctx);
        var e = Resolve.Element<Element>(ctx.Doc, Json.Long(ctx.Args, "element_id", true), "Element");
        var cat = Resolve.Category(Json.Str(ctx.Args, "tag_category", true));
        var sym = Resolve.FamilySymbol(ctx.Doc, cat, Json.Obj(ctx.Args, "tag_type", true));
        var leader = (bool?)ctx.Args["leader"] ?? true;
        var hd = Json.Obj(ctx.Args, "head_offset_mm", false);
        var bb = e.get_BoundingBox(v) ?? e.get_BoundingBox(null);
        var c = (bb.Min + bb.Max) / 2;
        var head = c + v.RightDirection * Units.FromMm(Json.Dbl(hd, "right", false) ?? 500) + v.UpDirection * Units.FromMm(Json.Dbl(hd, "up", false) ?? 500);
        return ctx.Tx("tag", () =>
        {
            if (!sym.IsActive) sym.Activate();
            // Rebar sets may require a subelement (bar) reference; try element, then subelements. Each failure is reported.
            var candidates = new List<(string Kind, Reference R)> { ("element", new Reference(e)) };
            if (e is Rebar)
                foreach (var se in e.GetSubelements().Take(3)) candidates.Add(("subelement", se.GetReference()));
            IndependentTag? t = null;
            var attempts = new JsonArray();
            foreach (var (kind, r) in candidates)
            {
                try { t = IndependentTag.Create(ctx.Doc, sym.Id, v.Id, r, leader, TagOrientation.Horizontal, head); }
                catch (Exception ex) { attempts.Add(new JsonObject { ["reference"] = kind, ["error"] = ex.Message.Split(Environment.NewLine)[0] }); continue; }
                if (t != null) { attempts.Add(new JsonObject { ["reference"] = kind, ["ok"] = true }); break; }
            }
            if (t == null) throw new HostError(ErrorCodes.RevitApiError, "No reference of this element could be tagged in this view.", new JsonObject { ["attempts"] = attempts });
            Ownership.Stamp(t, ctx.RequestId, "tag");
            return (JsonNode)new JsonObject { ["tag_id"] = t.Id.Value, ["tagged"] = e.Id.Value, ["text"] = t.TagText, ["has_leader"] = t.HasLeader,
                ["tag_type"] = sym.Family.Name + " / " + sym.Name, ["attempts"] = attempts };
        });
    }

    private static JsonNode MultiRebar(OpContext ctx)
    {
        var v = OwnedView(ctx);
        var rebar = Resolve.Element<Rebar>(ctx.Doc, Json.Long(ctx.Args, "rebar_id", true), "Rebar");
        var mraType = TypeByName<MultiReferenceAnnotationType>(ctx.Doc, Json.Str(ctx.Args, "mra_type", true), "Multi-reference annotation type");
        var dir = Axis(Json.Str(ctx.Args, "dimension_axis", true));
        var off = Units.FromMm(Json.Dbl(ctx.Args, "offset_mm", false) ?? 400);
        var bb = rebar.get_BoundingBox(v) ?? rebar.get_BoundingBox(null);
        var c = (bb.Min + bb.Max) / 2;
        var p = v.ViewDirection.CrossProduct(dir).Normalize();
        var half = (bb.Max - bb.Min) / 2;
        var hp = Math.Abs(p.X) * half.X + Math.Abs(p.Y) * half.Y + Math.Abs(p.Z) * half.Z;
        var hd = Math.Abs(dir.X) * half.X + Math.Abs(dir.Y) * half.Y + Math.Abs(dir.Z) * half.Z;
        var lineOrigin = c - p * (hp + off);
        return ctx.Tx("multi-rebar annotation", () =>
        {
            var o = new MultiReferenceAnnotationOptions(mraType)
            {
                DimensionLineOrigin = lineOrigin,
                DimensionLineDirection = dir,
                DimensionPlaneNormal = v.ViewDirection,
                // tag head just past the end of the dimension line (run 1 put it a full set-width away)
                TagHeadPosition = lineOrigin + dir * (hd + Units.FromMm(250)) - p * Units.FromMm(150),
            };
            o.SetElementsToDimension(new List<ElementId> { rebar.Id });
            var m = MultiReferenceAnnotation.Create(ctx.Doc, v.Id, o) ?? throw new HostError(ErrorCodes.RevitApiError, "MultiReferenceAnnotation.Create returned null.");
            Ownership.Stamp(m, ctx.RequestId, "multi_rebar_annotation");
            return (JsonNode)new JsonObject { ["mra_id"] = m.Id.Value, ["dimension_id"] = m.DimensionId.Value, ["tag_id"] = m.TagId.Value, ["mra_type"] = mraType.Name };
        });
    }

    /// <summary>
    /// Chain "host face | first bar | last bar | host face" along the dimension of an owned multi-rebar annotation
    /// (e.g. 50 | 2600 | 50). Bar references are taken from the MRA dimension itself (documented Dimension.References),
    /// host references from real planar faces of the host instance.
    /// </summary>
    private static JsonNode DimensionRebarExtents(OpContext ctx)
    {
        var v = OwnedView(ctx);
        var mra = Resolve.Element<MultiReferenceAnnotation>(ctx.Doc, Json.Long(ctx.Args, "mra_id", true), "Multi-reference annotation");
        ctx.RequireModifiable(mra, "Multi-reference annotation");
        if (mra.OwnerViewId != v.Id) throw new HostError(ErrorCodes.BadRequest, "The annotation belongs to another view.");
        var host = Resolve.Element<Element>(ctx.Doc, Json.Long(ctx.Args, "element_id", true), "Host");
        var off = Units.FromMm(Json.Dbl(ctx.Args, "offset_mm", false) ?? 250);
        var md = ctx.Doc.GetElement(mra.DimensionId) as Dimension ?? throw new HostError(ErrorCodes.NotFound, "Annotation has no dimension.");
        if (md.Curve is not Line ml) throw new HostError(ErrorCodes.Unsupported, "Only straight annotation dimensions are supported.");
        var axis = ml.Direction.Normalize();
        // Bar references in the order Revit placed them along the annotation dimension (B2.1 run 2: the "2000000+n"
        // code of a bar reference is not the bar position index, so positions are not derived from it).
        var refs = md.References.Cast<Reference>().ToList();
        if (refs.Count < 2) throw new HostError(ErrorCodes.NotFound, "The annotation dimension has fewer than two bar references.");
        var rebar = ctx.Doc.GetElement(refs[0].ElementId) as Autodesk.Revit.DB.Structure.Rebar
            ?? throw new HostError(ErrorCodes.BadRequest, "The annotation does not reference a rebar set.");
        // actual extreme bar positions along the axis from the set's centerlines (documented API)
        var pos = Enumerable.Range(0, rebar.NumberOfBarPositions)
            .Select(i => rebar.GetTransformedCenterlineCurves(false, true, true, Autodesk.Revit.DB.Structure.MultiplanarOption.IncludeOnlyPlanarCurves, i))
            .Where(cs => cs.Count > 0).Select(cs => cs[0].Evaluate(0.5, true).DotProduct(axis)).ToList();
        if (pos.Count < 2) throw new HostError(ErrorCodes.NotFound, "Rebar set has fewer than two bar positions.");
        double lo = pos.Min(), hi = pos.Max(), span = hi - lo;
        var faces = Faces(host, v).Where(f => Math.Abs(Math.Abs(f.Face.FaceNormal.DotProduct(axis)) - 1) < 1e-6)
            .Select(f => (Pos: f.Face.Origin.DotProduct(axis), f.Ref)).OrderBy(f => f.Pos).ToList();
        var below = faces.Where(f => f.Pos <= lo + 1e-6).ToList();
        var above = faces.Where(f => f.Pos >= hi - 1e-6).ToList();
        if (below.Count == 0 || above.Count == 0) throw new HostError(ErrorCodes.NotFound, "No host faces enclose the bar set along the annotation direction.");
        var first = below.Last();
        var last = above.First();
        var p = v.ViewDirection.CrossProduct(axis).Normalize();
        var basePt = ml.Origin - p * off;
        var line = Line.CreateBound(basePt - axis * 10, basePt + axis * 10);
        var expected = new[] { lo - first.Pos, span, last.Pos - hi };
        return ctx.Tx("dimension rebar extents", () =>
        {
            Dimension? d = null;
            var tried = new JsonArray();
            foreach (var pair in new[] { (refs[0], refs[^1]), (refs[^1], refs[0]) })
            {
                var ra = new ReferenceArray();
                foreach (var r in new[] { first.Ref, pair.Item1, pair.Item2, last.Ref }) ra.Append(r);
                var cand = ctx.Doc.Create.NewDimension(v, line, ra) ?? throw new HostError(ErrorCodes.RevitApiError, "NewDimension returned null.");
                ctx.Doc.Regenerate();
                var vals = cand.Segments.Cast<DimensionSegment>().Select(s => s.Value ?? 0).ToList();
                tried.Add(new JsonArray(vals.Select(x => (JsonNode)JsonValue.Create(Units.ToMm(x))!).ToArray()));
                if (vals.Count == 3 && vals.Zip(expected).All(z => Math.Abs(z.First - z.Second) < Units.FromMm(0.5))) { d = cand; break; }
                ctx.Doc.Delete(cand.Id);   // our own element, created in this uncommitted transaction
            }
            if (d == null)
                throw new HostError(ErrorCodes.PostconditionFailed, "Chain does not reproduce face | outer bar | outer bar | face. Rolled back.",
                    new JsonObject { ["expected_mm"] = new JsonArray(expected.Select(x => (JsonNode)JsonValue.Create(Units.ToMm(x))!).ToArray()), ["tried"] = tried });
            Ownership.Stamp(d, ctx.RequestId, "dimension");
            return (JsonNode)new JsonObject
            {
                ["dimension_id"] = d.Id.Value,
                ["values_mm"] = new JsonArray(d.Segments.Cast<DimensionSegment>().Select(s => (JsonNode)JsonValue.Create(Units.ToMm(s.Value ?? 0))!).ToArray()),
                ["expected_mm"] = new JsonArray(expected.Select(x => (JsonNode)JsonValue.Create(Units.ToMm(x))!).ToArray()),
            };
        });
    }

    private static JsonNode PlaceDetailItem(OpContext ctx)
    {
        var view = Resolve.Element<View>(ctx.Doc, Json.Long(ctx.Args, "view_id", true), "View");
        ctx.RequireModifiable(view, "View");
        var fam = Json.Str(ctx.Args, "family", true)!;
        var typ = Json.Str(ctx.Args, "type", true)!;
        var syms = new FilteredElementCollector(ctx.Doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>()
            .Where(s => s.Family.Name == fam && s.Name == typ).ToList();
        if (syms.Count != 1)
            throw new HostError(syms.Count == 0 ? ErrorCodes.NotFound : ErrorCodes.Ambiguous, $"{syms.Count} family types '{fam}' : '{typ}'.");
        var sym = syms[0];
        var p = Json.Obj(ctx.Args, "point", true);
        var at = new XYZ(Units.FromMm(Json.Dbl(p, "x", true)!.Value), Units.FromMm(Json.Dbl(p, "y", true)!.Value), 0);
        var len = Units.FromMm(Json.Dbl(ctx.Args, "length_mm", false) ?? 2000);
        var placement = sym.Family.FamilyPlacementType;
        var instParams = ctx.Args["instance_params"] as JsonObject;
        ctx.AllowNonOwnedChange(sym);   // activation of an unused template type is declared, not a cascade
        return ctx.Tx("place detail item", () =>
        {
            if (!sym.IsActive) sym.Activate();
            FamilyInstance fi = placement == FamilyPlacementType.CurveBasedDetail
                ? ctx.Doc.Create.NewFamilyInstance(Line.CreateBound(at, at + new XYZ(len, 0, 0)), sym, view)
                : ctx.Doc.Create.NewFamilyInstance(at, sym, view);
            var set = Params.SetAll(fi, instParams);
            Ownership.Stamp(fi, ctx.RequestId, "detail_item");
            var bb = fi.get_BoundingBox(view);
            return (JsonNode)new JsonObject
            {
                ["element_id"] = fi.Id.Value, ["family"] = fam, ["type"] = typ, ["category"] = sym.Category?.Name,
                ["placement"] = placement.ToString(), ["parameters"] = set,
                ["bbox_mm"] = bb == null ? null : new JsonObject { ["min"] = Units.PointJson(bb.Min), ["max"] = Units.PointJson(bb.Max) },
            };
        });
    }

    private static JsonNode TextNoteOp(OpContext ctx)
    {
        var view = Resolve.Element<View>(ctx.Doc, Json.Long(ctx.Args, "view_id", true), "View");
        ctx.RequireModifiable(view, "View");
        var text = Json.Str(ctx.Args, "text", true)!;
        var typeName = Json.Str(ctx.Args, "text_type", true)!;
        var tt = NameMatch.ResolveExact(new FilteredElementCollector(ctx.Doc).OfClass(typeof(TextNoteType)).Cast<TextNoteType>(), t => t.Name, typeName, "Text type");
        var p = Json.Obj(ctx.Args, "point", true);
        var at = new XYZ(Units.FromMm(Json.Dbl(p, "x", true)!.Value), Units.FromMm(Json.Dbl(p, "y", true)!.Value), 0);
        return ctx.Tx("text note", () =>
        {
            var tn = TextNote.Create(ctx.Doc, view.Id, at, text, tt.Id);
            Ownership.Stamp(tn, ctx.RequestId, "text_note");
            return (JsonNode)new JsonObject { ["element_id"] = tn.Id.Value, ["text"] = text, ["text_type"] = tt.Name };
        });
    }
}
