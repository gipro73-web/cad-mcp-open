using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using CadMcp.Host.Core;
using static CadMcp.RevitHost.ViewHelpers;

namespace CadMcp.RevitHost;

/// <summary>
/// Views (STABILIZATION-01 S3 domain module): plans, sections and drafting views; view range, per-category graphics and
/// visibility, rebar unobscured, hidden elements and view markers, grid bubbles and extents; element curves. All native,
/// view-specific settings; nothing is deleted and nothing is drawn to imitate annotations (B2.1 / B2.2).
///  - view.element_curves: the curves an element actually shows in a view, with their graphics style (identifies "extra"
///    graphics such as a pedestal outline or anchor symbols);
///  - view.create_drafting: an owned drafting view (KR-06 comparison sheets).
/// Formerly in OpsDoc, OpsDoc21, OpsDoc22 and OpsDrafting.
/// </summary>
internal static class ViewOps
{
    public static readonly Dictionary<string, Func<OpContext, JsonNode>> Table = new(StringComparer.Ordinal)
    {
        ["view.create_plan"] = CreatePlan,
        ["view.create_section"] = CreateSection,
        ["view.set_rebar_unobscured"] = SetRebarUnobscured,
        ["view.hide_elements"] = HideElements,
        ["view.set_view_range"] = SetViewRange,
        ["view.set_graphics"] = SetGraphics,
        ["view.set_grid_bubbles"] = SetGridBubbles,
        ["view.hide_view_markers"] = HideViewMarkers,
        ["view.set_grid_extent"] = SetGridExtent,
        ["view.element_curves"] = ElementCurves,
        ["view.set_category_visibility"] = SetCategoryVisibility,
        ["view.create_drafting"] = CreateDrafting,
    };

    private static ViewFamilyType ViewType(Document doc, string? name, ViewFamily family) =>
        NameMatch.ResolveExact(new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
            .Where(v => v.ViewFamily == family), v => v.Name, name ?? "", $"{family} view type");

    private static BoundingBoxXYZ ElementsBox(Document doc, IEnumerable<long> ids)
    {
        XYZ? mn = null, mx = null;
        foreach (var id in ids)
        {
            var bb = doc.GetElement(Resolve.Id(id))?.get_BoundingBox(null)
                ?? throw new HostError(ErrorCodes.NotFound, $"Element {id} has no bounding box.");
            mn = mn == null ? bb.Min : new XYZ(Math.Min(mn.X, bb.Min.X), Math.Min(mn.Y, bb.Min.Y), Math.Min(mn.Z, bb.Min.Z));
            mx = mx == null ? bb.Max : new XYZ(Math.Max(mx.X, bb.Max.X), Math.Max(mx.Y, bb.Max.Y), Math.Max(mx.Z, bb.Max.Z));
        }
        if (mn == null) throw new HostError(ErrorCodes.BadRequest, "fit_element_ids must not be empty.");
        return new BoundingBoxXYZ { Min = mn, Max = mx! };
    }

    private static JsonNode CreatePlan(OpContext ctx)
    {
        var level = Resolve.Level(ctx.Doc, Json.Str(ctx.Args, "level", true));
        var vft = ViewType(ctx.Doc, Json.Str(ctx.Args, "view_type", true), (ViewFamily)Enum.Parse(typeof(ViewFamily), Json.Str(ctx.Args, "view_family", false) ?? "StructuralPlan"));
        var name = Json.Str(ctx.Args, "name", true)!;
        if (new FilteredElementCollector(ctx.Doc).OfClass(typeof(View)).Any(v => v.Name == name))
            throw new HostError(ErrorCodes.NameConflict, $"View '{name}' already exists.");
        var scale = (int)(Json.Long(ctx.Args, "scale", true)!.Value);
        var fit = (ctx.Args["fit_element_ids"] as JsonArray)?.Select(n => n!.GetValue<long>()).ToList();
        var pad = Units.FromMm(Json.Dbl(ctx.Args, "padding_mm", false) ?? 300);
        return ctx.Tx("create plan", () =>
        {
            var v = ViewPlan.Create(ctx.Doc, vft.Id, level.Id);
            v.Name = name;
            v.Scale = scale;
            if (fit is { Count: > 0 })
            {
                var bb = ElementsBox(ctx.Doc, fit);
                var cb = v.CropBox;
                var inv = cb.Transform.Inverse;
                var a = inv.OfPoint(bb.Min); var b = inv.OfPoint(bb.Max);
                cb.Min = new XYZ(Math.Min(a.X, b.X) - pad, Math.Min(a.Y, b.Y) - pad, cb.Min.Z);
                cb.Max = new XYZ(Math.Max(a.X, b.X) + pad, Math.Max(a.Y, b.Y) + pad, cb.Max.Z);
                v.CropBox = cb;
                v.CropBoxActive = true;
                v.CropBoxVisible = false;
            }
            Ownership.Stamp(v, ctx.RequestId, "plan_view");
            return (JsonNode)new JsonObject { ["view_id"] = v.Id.Value, ["name"] = v.Name, ["scale"] = v.Scale, ["view_type"] = vft.Name,
                ["view_template"] = (ctx.Doc.GetElement(v.ViewTemplateId) as View)?.Name };
        });
    }

    private static JsonNode CreateSection(OpContext ctx)
    {
        var vft = ViewType(ctx.Doc, Json.Str(ctx.Args, "view_type", true), ViewFamily.Section);
        var name = Json.Str(ctx.Args, "name", true)!;
        if (new FilteredElementCollector(ctx.Doc).OfClass(typeof(View)).Any(v => v.Name == name))
            throw new HostError(ErrorCodes.NameConflict, $"View '{name}' already exists.");
        var scale = (int)(Json.Long(ctx.Args, "scale", true)!.Value);
        // Region to show: an explicit model box (crop_box_mm) or the union of element boxes (fit_element_ids).
        BoundingBoxXYZ bb;
        if (ctx.Args["crop_box_mm"] is JsonObject cbx)
            bb = new BoundingBoxXYZ { Min = Units.Point(Json.Obj(cbx, "min", true)), Max = Units.Point(Json.Obj(cbx, "max", true)) };
        else
            bb = ElementsBox(ctx.Doc, (ctx.Args["fit_element_ids"] as JsonArray)?.Select(n => n!.GetValue<long>()).ToList()
                ?? throw new HostError(ErrorCodes.BadRequest, "fit_element_ids or crop_box_mm is required for a local section."));
        var pad = Units.FromMm(Json.Dbl(ctx.Args, "padding_mm", false) ?? 300);
        var c = (bb.Min + bb.Max) / 2;
        // Looking direction (into the scene). Legacy cut_along: x -> looking -Y, y -> looking +X (B2 behaviour).
        var looking = Json.Str(ctx.Args, "looking", false) ?? Json.Str(ctx.Args, "cut_along", false) switch
        {
            "x" => "-y", "y" => "+x", _ => throw new HostError(ErrorCodes.BadRequest, "looking (+x|-x|+y|-y|down) or cut_along (x|y) is required."),
        };
        XYZ bz = looking switch
        {
            "+x" => XYZ.BasisX, "-x" => -XYZ.BasisX, "+y" => XYZ.BasisY, "-y" => -XYZ.BasisY, "down" => -XYZ.BasisZ,
            _ => throw new HostError(ErrorCodes.BadRequest, "looking must be +x | -x | +y | -y | down."),
        };
        // Input box convention (probe b2_probe_section_box.json): the scene extends from the cut plane (Min.Z) along +BasisZ;
        // the resulting view looks along +BasisZ, ViewDirection (towards the viewer) = -BasisZ.
        // up in the view; for a section looking down the input basis is (+X, -Y, -Z), which Revit shows as the plan
        // orientation (right +X, up +Y) — the previous (-X, +Y, -Z) showed the plan rotated by 180 deg (B2.2 run 4)
        var by = looking == "down" ? -XYZ.BasisY : XYZ.BasisZ;
        var bx = by.CrossProduct(bz);                          // right-handed: bx x by = bz
        var cut = new XYZ(c.X, c.Y, c.Z);
        if (looking == "down")
            cut = new XYZ(c.X, c.Y, Units.FromMm(Json.Dbl(ctx.Args, "cut_z_mm", true)!.Value));
        else if (Json.Dbl(ctx.Args, "cut_offset_mm", false) is { } co)
            cut += bz * Units.FromMm(co);
        double Half(XYZ a) => Math.Abs(a.X) * (bb.Max.X - bb.Min.X) / 2 + Math.Abs(a.Y) * (bb.Max.Y - bb.Min.Y) / 2 + Math.Abs(a.Z) * (bb.Max.Z - bb.Min.Z) / 2;
        var w = Half(bx); var h = Half(by);
        var dep = (c - cut).DotProduct(bz) + Half(bz);          // from the cut plane to the far face of the region
        if (dep <= 0) throw new HostError(ErrorCodes.BadRequest, "The cut plane lies beyond the region to show.");
        var t = Transform.Identity;
        t.Origin = cut + bx * (c - cut).DotProduct(bx) + by * (c - cut).DotProduct(by);   // cut plane, centred on the region
        t.BasisX = bx; t.BasisY = by; t.BasisZ = bz;
        // B1/B2 run 1 used Min.Z = -depth, Max.Z = 0: the cut was at the outer face (an outside view of one half).
        var box = new BoundingBoxXYZ { Transform = t, Min = new XYZ(-w - pad, -h - pad, 0), Max = new XYZ(w + pad, h + pad, dep + pad) };
        c = t.Origin;   // the postcondition below checks the requested cut plane
        return ctx.Tx("create section", () =>
        {
            var v = ViewSection.CreateSection(ctx.Doc, vft.Id, box);
            v.Name = name;
            v.Scale = scale;
            ctx.Doc.Regenerate();
            // Postcondition: the cut plane passes through the centre of the fitted elements.
            // The returned CropBox has BasisZ = ViewDirection (towards the viewer): cut plane at Max.Z, far clip at Min.Z
            // (probe research/revit-2027/host_v0/evidence/b2_probe_section_box.json).
            var cb = v.CropBox;
            var towardViewer = cb.Transform.BasisZ.DotProduct(v.ViewDirection) > 0;
            var cutPoint = cb.Transform.OfPoint(new XYZ(0, 0, towardViewer ? cb.Max.Z : cb.Min.Z));
            var dist = Math.Abs((cutPoint - c).DotProduct(v.ViewDirection));
            if (dist > Units.FromMm(1))
                throw new HostError(ErrorCodes.PostconditionFailed, $"Section cut plane is {Units.ToMm(dist)} mm from the requested cut plane. Rolled back.");
            if (v.ViewDirection.DotProduct(bz) > -0.999)
                throw new HostError(ErrorCodes.PostconditionFailed, $"Section looks along {v.ViewDirection.Negate()}, requested {looking}. Rolled back.");
            // a horizontal section is read like the plan: right +X, up +Y (otherwise it would print rotated against the plan)
            if (looking == "down" && (v.RightDirection.DotProduct(XYZ.BasisX) < 0.999 || v.UpDirection.DotProduct(XYZ.BasisY) < 0.999))
                throw new HostError(ErrorCodes.PostconditionFailed,
                    $"Horizontal section is not in plan orientation (right {v.RightDirection}, up {v.UpDirection}); rolled back.");
            Ownership.Stamp(v, ctx.RequestId, "section_view");
            return (JsonNode)new JsonObject
            {
                ["view_id"] = v.Id.Value, ["name"] = v.Name, ["scale"] = v.Scale, ["view_type"] = vft.Name,
                ["view_template"] = (ctx.Doc.GetElement(v.ViewTemplateId) as View)?.Name, ["looking"] = looking,
                ["view_direction"] = Units.PointJson(v.ViewDirection * Units.FromMm(1)), ["cut_point_on_plane_mm"] = Units.PointJson(cutPoint),
                ["cut_plane_offset_from_requested_mm"] = Units.ToMm(dist),
                ["far_clip_depth_mm"] = Units.ToMm(cb.Max.Z - cb.Min.Z),
            };
        });
    }

    private static JsonNode SetRebarUnobscured(OpContext ctx)
    {
        var v = OwnedView(ctx);
        var ids = (ctx.Args["rebar_ids"] as JsonArray ?? throw new HostError(ErrorCodes.BadRequest, "rebar_ids required")).Select(n => n!.GetValue<long>()).ToList();
        return ctx.Tx("rebar unobscured", () =>
        {
            foreach (var id in ids)
            {
                var r = Resolve.Element<Rebar>(ctx.Doc, id, "Rebar");
                ctx.RequireModifiable(r, "Rebar");
                r.SetUnobscuredInView(v, true);
                Ownership.Refresh(r);
            }
            return (JsonNode)new JsonObject { ["view_id"] = v.Id.Value, ["rebar_ids"] = new JsonArray(ids.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray()) };
        });
    }

    private static JsonNode HideElements(OpContext ctx)
    {
        var v = OwnedView(ctx);
        var ids = (ctx.Args["element_ids"] as JsonArray ?? throw new HostError(ErrorCodes.BadRequest, "element_ids required")).Select(n => n!.GetValue<long>()).ToList();
        foreach (var id in ids) ctx.RequireModifiable(Resolve.Element<Element>(ctx.Doc, id, "Element"), "Element");
        return ctx.Tx("hide elements in view", () =>
        {
            v.HideElements(ids.Select(i => new ElementId(i)).ToList());
            return (JsonNode)new JsonObject { ["view_id"] = v.Id.Value, ["hidden"] = new JsonArray(ids.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray()) };
        });
    }

    /// <summary>Plan view range as offsets (mm) from the view's own level (e.g. hide a pedestal above the rebar plan cut).</summary>
    private static JsonNode SetViewRange(OpContext ctx)
    {
        if (OwnedView(ctx) is not ViewPlan v) throw new HostError(ErrorCodes.BadRequest, "View range applies to plan views only.");
        var lvl = v.GenLevel ?? throw new HostError(ErrorCodes.BadRequest, "Plan view has no level.");
        double Off(string k) => Units.FromMm(Json.Dbl(ctx.Args, k, true)!.Value);
        var top = Off("top_mm"); var cut = Off("cut_mm"); var bottom = Off("bottom_mm"); var depth = Off("depth_mm");
        if (!(top >= cut && cut >= bottom && bottom >= depth))
            throw new HostError(ErrorCodes.BadRequest, "View range must satisfy top >= cut >= bottom >= depth.");
        return ctx.Tx("set view range", () =>
        {
            var r = v.GetViewRange();
            foreach (var (plane, off) in new[] { (PlanViewPlane.TopClipPlane, top), (PlanViewPlane.CutPlane, cut),
                                                  (PlanViewPlane.BottomClipPlane, bottom), (PlanViewPlane.ViewDepthPlane, depth) })
            {
                r.SetLevelId(plane, lvl.Id);
                r.SetOffset(plane, off);
            }
            v.SetViewRange(r);
            var back = v.GetViewRange();
            return (JsonNode)new JsonObject
            {
                ["view_id"] = v.Id.Value, ["level"] = lvl.Name, ["level_elevation_mm"] = Units.ToMm(lvl.Elevation),
                ["top_mm"] = Units.ToMm(back.GetOffset(PlanViewPlane.TopClipPlane)), ["cut_mm"] = Units.ToMm(back.GetOffset(PlanViewPlane.CutPlane)),
                ["bottom_mm"] = Units.ToMm(back.GetOffset(PlanViewPlane.BottomClipPlane)), ["depth_mm"] = Units.ToMm(back.GetOffset(PlanViewPlane.ViewDepthPlane)),
            };
        });
    }

    /// <summary>
    /// Per-category view graphics (line weight pens, colour, halftone, pattern visibility, category detail level) and the
    /// view detail level. Pens are Revit line-weight numbers; their paper width depends on the template table and the
    /// scale and is verified from the exported PDF, not assumed.
    /// </summary>
    private static JsonNode SetGraphics(OpContext ctx)
    {
        var v = OwnedView(ctx);
        var cats = ctx.Args["categories"] as JsonArray ?? new JsonArray();
        var detail = Json.Str(ctx.Args, "detail_level", false);
        var unlink = (bool?)ctx.Args["unlink_template"] == true;
        return ctx.Tx("set view graphics", () =>
        {
            string? unlinked = null;
            if (unlink && v.ViewTemplateId != ElementId.InvalidElementId && ctx.Doc.GetElement(v.ViewTemplateId) is View tpl)
            {
                // keep every template setting as the view's own, then detach so category overrides are allowed;
                // the ADSK template itself is not modified
                v.ApplyViewTemplateParameters(tpl);
                v.ViewTemplateId = ElementId.InvalidElementId;
                unlinked = tpl.Name;
            }
            if (detail != null) v.DetailLevel = Detail(detail);
            var report = new JsonArray();
            foreach (var node in cats)
            {
                var o = (JsonObject)node!;
                var key = Json.Str(o, "category", true)!;
                if (!Resolve.GraphicCategories.TryGetValue(key, out var bic))
                    throw new HostError(ErrorCodes.BadRequest, $"Category '{key}' is not allowed. Allowed: {string.Join(", ", Resolve.GraphicCategories.Keys)}.");
                var cat = Category.GetCategory(ctx.Doc, bic) ?? throw new HostError(ErrorCodes.NotFound, $"Category {key} not in document.");
                var g = v.GetCategoryOverrides(cat.Id);
                if (Json.Long(o, "projection_line_weight", false) is { } pw) g.SetProjectionLineWeight((int)pw);
                if (Json.Long(o, "cut_line_weight", false) is { } cw) g.SetCutLineWeight((int)cw);
                if (o["color"] is JsonArray col && col.Count == 3)
                {
                    var c = new Color((byte)col[0]!.GetValue<int>(), (byte)col[1]!.GetValue<int>(), (byte)col[2]!.GetValue<int>());
                    g.SetProjectionLineColor(c); g.SetCutLineColor(c);
                }
                if ((bool?)o["halftone"] is { } ht) g.SetHalftone(ht);
                if ((bool?)o["cut_pattern_visible"] is { } cp) { g.SetCutForegroundPatternVisible(cp); g.SetCutBackgroundPatternVisible(cp); }
                if ((bool?)o["surface_pattern_visible"] is { } sp) { g.SetSurfaceForegroundPatternVisible(sp); g.SetSurfaceBackgroundPatternVisible(sp); }
                if (Json.Str(o, "detail_level", false) is { } dl) g.SetDetailLevel(Detail(dl));
                v.SetCategoryOverrides(cat.Id, g);
                // subcategories with their own object styles (e.g. rebar "Ø10", family subcategories) are not covered by the
                // parent override in print (B2.1 run 3 calibration); apply the same override to them on request
                var subs = new JsonArray();
                if ((bool?)o["include_subcategories"] == true)
                    foreach (Category sc in cat.SubCategories)
                    {
                        if (!v.CanCategoryBeHidden(sc.Id)) continue;
                        v.SetCategoryOverrides(sc.Id, g);
                        subs.Add(sc.Name);
                    }
                var back = v.GetCategoryOverrides(cat.Id);
                report.Add(new JsonObject
                {
                    ["category"] = key, ["projection_line_weight"] = back.ProjectionLineWeight, ["cut_line_weight"] = back.CutLineWeight,
                    ["halftone"] = back.Halftone, ["detail_level"] = back.DetailLevel.ToString(), ["subcategories"] = subs,
                    ["stored"] = back.ProjectionLineWeight == (int)(Json.Long(o, "projection_line_weight", false) ?? back.ProjectionLineWeight),
                    ["color"] = back.ProjectionLineColor.IsValid ? new JsonArray(back.ProjectionLineColor.Red, back.ProjectionLineColor.Green, back.ProjectionLineColor.Blue) : null,
                });
            }
            return (JsonNode)new JsonObject { ["view_id"] = v.Id.Value, ["view_detail_level"] = v.DetailLevel.ToString(), ["categories"] = report,
                ["unlinked_template"] = unlinked };
        });
    }

    private static ViewDetailLevel Detail(string s) => s switch
    {
        "coarse" => ViewDetailLevel.Coarse, "medium" => ViewDetailLevel.Medium, "fine" => ViewDetailLevel.Fine,
        "by_view" => ViewDetailLevel.Undefined,
        _ => throw new HostError(ErrorCodes.BadRequest, "detail_level must be coarse | medium | fine | by_view."),
    };

    /// <summary>Grid head visibility per end in an owned view (view-specific datum setting; e.g. hide the far head that collides with totals).</summary>
    private static JsonNode SetGridBubbles(OpContext ctx)
    {
        var v = OwnedView(ctx);
        var g = Resolve.Element<Grid>(ctx.Doc, Json.Long(ctx.Args, "grid_id", true), "Grid");
        ctx.RequireModifiable(g, "Grid");
        var start = (bool?)ctx.Args["start_visible"];
        var end = (bool?)ctx.Args["end_visible"];
        return ctx.Tx("grid bubbles", () =>
        {
            foreach (var (de, vis) in new[] { (DatumEnds.End0, start), (DatumEnds.End1, end) })
            {
                if (vis == null) continue;
                if (vis.Value) g.ShowBubbleInView(de, v); else g.HideBubbleInView(de, v);
            }
            return (JsonNode)new JsonObject
            {
                ["view_id"] = v.Id.Value, ["grid_id"] = g.Id.Value,
                ["start_visible"] = g.IsBubbleVisibleInView(DatumEnds.End0, v), ["end_visible"] = g.IsBubbleVisibleInView(DatumEnds.End1, v),
            };
        });
    }

    /// <summary>
    /// Hide the marks of owned views (section head/line, the boundary a horizontal section shows in plans, callouts) in
    /// another owned view, e.g. a horizontal section that the source marks only on the vertical section. A view's marks
    /// are its dependent elements of category Viewers; only those visible in the target view are hidden (view-specific,
    /// nothing is deleted). Postcondition: every hidden mark reports IsHidden in the target view; otherwise rolled back.
    /// </summary>
    private static JsonNode HideViewMarkers(OpContext ctx)
    {
        var target = OwnedView(ctx);
        var list = ctx.Args["marker_of_view_ids"] as JsonArray ?? throw new HostError(ErrorCodes.BadRequest, "marker_of_view_ids is required.");
        var visible = new FilteredElementCollector(ctx.Doc, target.Id).OfCategory(BuiltInCategory.OST_Viewers)
            .WhereElementIsNotElementType().ToElementIds().ToHashSet();
        var hide = new List<ElementId>();
        var report = new JsonArray();
        foreach (var n in list)
        {
            var mv = Resolve.Element<View>(ctx.Doc, n!.GetValue<long>(), "View");
            ctx.RequireModifiable(mv, "View");
            if (mv.Id == target.Id) throw new HostError(ErrorCodes.BadRequest, "A view has no mark in itself.");
            var deps = mv.GetDependentElements(new ElementCategoryFilter(BuiltInCategory.OST_Viewers)).ToList();
            if (deps.Count == 0)
                throw new HostError(ErrorCodes.NotFound, $"View '{mv.Name}' has no mark element (Viewers) in the document.");
            var inTarget = deps.Where(visible.Contains).ToList();
            var refused = inTarget.Where(id => !ctx.Doc.GetElement(id).CanBeHidden(target)).Select(id => id.Value).ToList();
            if (refused.Count > 0) throw new HostError(ErrorCodes.Unsupported, $"Mark of '{mv.Name}' cannot be hidden in this view.");
            hide.AddRange(inTarget);
            report.Add(new JsonObject
            {
                ["view_id"] = mv.Id.Value, ["view"] = mv.Name,
                ["marks"] = new JsonArray(deps.Select(id => (JsonNode)JsonValue.Create(id.Value)!).ToArray()),
                ["visible_in_target"] = new JsonArray(inTarget.Select(id => (JsonNode)JsonValue.Create(id.Value)!).ToArray()),
            });
        }
        return ctx.Tx("hide view markers", () =>
        {
            if (hide.Count > 0) target.HideElements(hide);
            ctx.Doc.Regenerate();
            var still = hide.Where(id => !ctx.Doc.GetElement(id).IsHidden(target)).Select(id => id.Value).ToList();
            if (still.Count > 0)
                throw new HostError(ErrorCodes.PostconditionFailed, "Marks still visible after hiding. Rolled back.",
                    new JsonObject { ["still_visible"] = new JsonArray(still.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()) });
            return (JsonNode)new JsonObject
            {
                ["view_id"] = target.Id.Value, ["hidden"] = new JsonArray(hide.Select(id => (JsonNode)JsonValue.Create(id.Value)!).ToArray()),
                ["views"] = report,
            };
        });
    }

    /// <summary>
    /// View-specific 2D extent of an owned grid in an owned view, independent of format and scale: an end whose head is
    /// visible goes beyond every dimension of the view (bounding boxes in the view) by clear_mm on paper, so the head sits
    /// outside all chains; an end without a head stops overhang_mm on paper beyond the contour of the given elements
    /// (so the axis does not run through the far chains). Paper distances are converted with the view scale.
    /// </summary>
    private static JsonNode SetGridExtent(OpContext ctx)
    {
        var v = OwnedView(ctx);
        // plans, horizontal sections and vertical sections (a grid across a vertical section shows as a vertical line)
        if (v is not ViewPlan && v is not ViewSection)
            throw new HostError(ErrorCodes.BadRequest, "Grid 2D extents are set in plan and section views only.");
        var g = Resolve.Element<Grid>(ctx.Doc, Json.Long(ctx.Args, "grid_id", true), "Grid");
        ctx.RequireModifiable(g, "Grid");
        var scale = v.Scale;
        var clear = Units.FromMm((Json.Dbl(ctx.Args, "clear_mm", false) ?? 3) * scale);
        var overhang = Units.FromMm((Json.Dbl(ctx.Args, "overhang_mm", false) ?? 3) * scale);
        // contour = the given elements, the view's crop region (a section shows only the cropped part of an element), or
        // an explicit model box (an element whose family box includes hidden nested parts, e.g. anchor bolts above a
        // pedestal: B2.2 run 8 put the free end 10 mm of paper above the visible contour)
        var useCrop = Json.Str(ctx.Args, "contour", false) == "crop";
        var cbox = ctx.Args["contour_box_mm"] as JsonObject;
        var contour = (ctx.Args["contour_element_ids"] as JsonArray ?? new JsonArray())
            .Select(n => ctx.Doc.GetElement(Resolve.Id(n!.GetValue<long>())) ?? throw new HostError(ErrorCodes.NotFound, "Contour element not found.")).ToList();
        if (contour.Count == 0 && !useCrop && cbox == null) throw new HostError(ErrorCodes.BadRequest, "contour_element_ids, contour_box_mm or contour = crop is required.");
        IList<Curve> curves;
        try { curves = g.GetCurvesInView(DatumExtentType.ViewSpecific, v); }
        catch (Autodesk.Revit.Exceptions.ArgumentException) { throw new HostError(ErrorCodes.BadRequest, "The grid is not shown in this view (parallel to the section plane?)."); }
        var cur = curves.FirstOrDefault() as Line ?? throw new HostError(ErrorCodes.Unsupported, "Only straight grids are supported.");
        var o = cur.GetEndPoint(0); var d = (cur.GetEndPoint(1) - o).Normalize();
        double T(XYZ p) => (p - o).DotProduct(d);
        // all 8 corners of a box, in model coordinates (element boxes have an identity transform, the crop box has its own)
        IEnumerable<XYZ> Corners(BoundingBoxXYZ b)
        {
            foreach (var x in new[] { b.Min.X, b.Max.X })
                foreach (var y in new[] { b.Min.Y, b.Max.Y })
                    foreach (var z in new[] { b.Min.Z, b.Max.Z })
                        yield return b.Transform.OfPoint(new XYZ(x, y, z));
        }
        var dimTs = new FilteredElementCollector(ctx.Doc, v.Id).OfClass(typeof(Dimension))
            .Select(x => x.get_BoundingBox(v)).Where(b => b != null).SelectMany(b => Corners(b!)).Select(T).ToList();
        var conTs = useCrop
            ? Corners(v.CropBox).Select(T).ToList()
            : cbox != null
            ? Corners(new BoundingBoxXYZ { Min = Units.Point(Json.Obj(cbox, "min", true)), Max = Units.Point(Json.Obj(cbox, "max", true)) }).Select(T).ToList()
            : contour.Select(e => e.get_BoundingBox(v) ?? e.get_BoundingBox(null)).Where(b => b != null).SelectMany(b => Corners(b!)).Select(T).ToList();
        if (conTs.Count == 0) throw new HostError(ErrorCodes.NotFound, "Contour elements have no bounds in this view.");
        var head0 = g.IsBubbleVisibleInView(DatumEnds.End0, v);
        var head1 = g.IsBubbleVisibleInView(DatumEnds.End1, v);
        var t0 = head0 ? Math.Min(conTs.Min(), dimTs.DefaultIfEmpty(conTs.Min()).Min()) - clear : conTs.Min() - overhang;
        var t1 = head1 ? Math.Max(conTs.Max(), dimTs.DefaultIfEmpty(conTs.Max()).Max()) + clear : conTs.Max() + overhang;
        return ctx.Tx("grid extent", () =>
        {
            g.SetDatumExtentType(DatumEnds.End0, v, DatumExtentType.ViewSpecific);
            g.SetDatumExtentType(DatumEnds.End1, v, DatumExtentType.ViewSpecific);
            g.SetCurveInView(DatumExtentType.ViewSpecific, v, Line.CreateBound(o + d * t0, o + d * t1));
            ctx.Doc.Regenerate();
            var now = (Line)g.GetCurvesInView(DatumExtentType.ViewSpecific, v).First();
            return (JsonNode)new JsonObject
            {
                ["view_id"] = v.Id.Value, ["grid_id"] = g.Id.Value, ["scale"] = scale,
                ["start_mm"] = Units.PointJson(now.GetEndPoint(0)), ["end_mm"] = Units.PointJson(now.GetEndPoint(1)),
                ["head_start"] = head0, ["head_end"] = head1, ["dimensions_considered"] = dimTs.Count / 4,
            };
        });
    }

    private static JsonNode ElementCurves(OpContext ctx)
    {
        var v = Resolve.Element<View>(ctx.Doc, Json.Long(ctx.Args, "view_id", true), "View");
        var e = Resolve.Element<Element>(ctx.Doc, Json.Long(ctx.Args, "element_id", true), "Element");
        var geo = e.get_Geometry(new Options { View = v, ComputeReferences = false, IncludeNonVisibleObjects = false });
        var rows = new Dictionary<string, StyleAcc>();
        StyleAcc Acc(string k) => rows.TryGetValue(k, out var a0) ? a0 : (rows[k] = new StyleAcc());
        void Add(GeometryObject g, Transform tr)
        {
            var styleId = g.GraphicsStyleId;
            var style = styleId != ElementId.InvalidElementId ? ctx.Doc.GetElement(styleId) as GraphicsStyle : null;
            var cat = style?.GraphicsStyleCategory;
            var key = (cat?.Parent != null ? cat.Parent.Name + " / " : "") + (cat?.Name ?? "(none)") + " [" + (style?.GraphicsStyleType.ToString() ?? "-") + "]";
            switch (g)
            {
                case Curve c:
                    var r = Acc(key);
                    r.Count++; r.Len += c.Length;
                    if (r.Sample.Count < 12) r.Sample.Add(new JsonArray(Units.PointJson(tr.OfPoint(c.GetEndPoint(0))), Units.PointJson(tr.OfPoint(c.GetEndPoint(1)))));
                    break;
                case Solid s0 when s0.Volume > 1e-9:
                    Acc(key + " solid").Count++;
                    break;
                case GeometryInstance gi:
                    foreach (var go in gi.GetInstanceGeometry()) Add(go, Transform.Identity);
                    break;
            }
        }
        if (geo != null) foreach (var g in geo) Add(g, Transform.Identity);
        return new JsonObject
        {
            ["view_id"] = v.Id.Value, ["element_id"] = e.Id.Value,
            ["styles"] = new JsonArray(rows.Select(kv => (JsonNode)new JsonObject
            {
                ["style"] = kv.Key, ["curves"] = kv.Value.Count, ["length_mm"] = Units.ToMm(kv.Value.Len),
                ["sample_mm"] = new JsonArray(kv.Value.Sample.Select(n => n.DeepClone()).ToArray()),
            }).ToArray()),
        };
    }

    private sealed class StyleAcc { public int Count; public double Len; public readonly List<JsonNode> Sample = new(); }

    private static JsonNode SetCategoryVisibility(OpContext ctx)
    {
        var v = OwnedView(ctx);
        if (v.ViewTemplateId != ElementId.InvalidElementId)
            throw new HostError(ErrorCodes.BadRequest, "The view has a template; detach it first (view.set_graphics unlink_template).");
        var items = ctx.Args["items"] as JsonArray ?? throw new HostError(ErrorCodes.BadRequest, "items required");
        var resolved = new List<(Category Cat, bool Hidden, string Label)>();
        foreach (var n in items)
        {
            var o = (JsonObject)n!;
            var bic = Resolve.GraphicCategories.TryGetValue(Json.Str(o, "category", true)!, out var b) ? b
                : throw new HostError(ErrorCodes.BadRequest, "Unknown category key.");
            var cat = Category.GetCategory(ctx.Doc, bic) ?? throw new HostError(ErrorCodes.NotFound, "Category not in document.");
            var subName = Json.Str(o, "subcategory", false);
            if (subName != null)
            {
                var subs = cat.SubCategories.Cast<Category>().Where(c => c.Name == subName).ToList();
                cat = subs.Count == 1 ? subs[0] : throw new HostError(subs.Count == 0 ? ErrorCodes.NotFound : ErrorCodes.Ambiguous,
                    $"Subcategory '{subName}' of '{cat.Name}' {(subs.Count == 0 ? "not found" : "is ambiguous")} (exact name).",
                    new JsonObject { ["available"] = new JsonArray(cat.SubCategories.Cast<Category>().Select(c => (JsonNode)JsonValue.Create(c.Name)!).ToArray()) });
            }
            if (!v.CanCategoryBeHidden(cat.Id)) throw new HostError(ErrorCodes.Unsupported, $"'{cat.Name}' cannot be hidden in this view.");
            resolved.Add((cat, (bool?)o["hidden"] ?? true, (subName != null ? cat.Parent?.Name + " / " : "") + cat.Name));
        }
        return ctx.Tx("category visibility", () =>
        {
            var res = new JsonArray();
            foreach (var (cat, hidden, label) in resolved)
            {
                v.SetCategoryHidden(cat.Id, hidden);
                res.Add(new JsonObject { ["category"] = label, ["hidden"] = v.GetCategoryHidden(cat.Id) });
            }
            return (JsonNode)new JsonObject { ["view_id"] = v.Id.Value, ["items"] = res };
        });
    }

    private static JsonNode CreateDrafting(OpContext ctx)
    {
        var typeName = Json.Str(ctx.Args, "view_type", true)!;
        var name = Json.Str(ctx.Args, "name", true)!;
        var scale = (int)(Json.Long(ctx.Args, "scale", false) ?? 20);
        var vft = NameMatch.ResolveExact(new FilteredElementCollector(ctx.Doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
            .Where(t => t.ViewFamily == ViewFamily.Drafting), t => t.Name, typeName, "Drafting view type");
        if (new FilteredElementCollector(ctx.Doc).OfClass(typeof(View)).Cast<View>().Any(v => !v.IsTemplate && v.Name == name))
            throw new HostError(ErrorCodes.NameConflict, $"View '{name}' already exists.");
        return ctx.Tx("create drafting view", () =>
        {
            var v = ViewDrafting.Create(ctx.Doc, vft.Id);
            v.Name = name;
            v.Scale = scale;
            Ownership.Stamp(v, ctx.RequestId, "drafting_view");
            return (JsonNode)new JsonObject { ["view_id"] = v.Id.Value, ["name"] = v.Name, ["scale"] = v.Scale, ["view_type"] = vft.Name };
        });
    }
}
