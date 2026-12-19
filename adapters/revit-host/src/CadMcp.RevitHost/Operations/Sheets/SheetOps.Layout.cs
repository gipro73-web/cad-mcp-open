using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using CadMcp.Host.Core;

namespace CadMcp.RevitHost;

internal static partial class SheetOps
{
    /// <summary>Outlines of viewports and placed schedules already on the sheet (for overlap refusal).</summary>
    private static IEnumerable<(ElementId Id, XYZ Min, XYZ Max)> SheetOccupants(Document doc, ViewSheet sheet, ElementId except)
    {
        foreach (var id in sheet.GetAllViewports())
            if (id != except && doc.GetElement(id) is Viewport vp)
            {
                var o = vp.GetBoxOutline();
                yield return (id, o.MinimumPoint, o.MaximumPoint);
            }
        foreach (var ss in new FilteredElementCollector(doc, sheet.Id).OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>())
            if (ss.Id != except && !ss.IsTitleblockRevisionSchedule && ss.get_BoundingBox(sheet) is { } b)
                yield return (ss.Id, b.Min, b.Max);
    }

    /// <summary>Viewport outline including its title label (if any), in sheet coordinates.</summary>
    private static (XYZ Min, XYZ Max) ViewportBox(Viewport vp)
    {
        var o = vp.GetBoxOutline();
        XYZ mn = o.MinimumPoint, mx = o.MaximumPoint;
        try
        {
            var l = vp.GetLabelOutline();
            if (l != null && !l.IsEmpty)
            {
                mn = new XYZ(Math.Min(mn.X, l.MinimumPoint.X), Math.Min(mn.Y, l.MinimumPoint.Y), 0);
                mx = new XYZ(Math.Max(mx.X, l.MaximumPoint.X), Math.Max(mx.Y, l.MaximumPoint.Y), 0);
            }
        }
        catch (Exception) { /* no label */ }
        return (mn, mx);
    }

    /// <summary>Reserved sheet areas (e.g. the stamp) given relative to the frame lower-left, as [x0, y0, x1, y1] mm.</summary>
    private static List<(XYZ Min, XYZ Max)> KeepOuts(OpContext ctx, (XYZ Min, XYZ Max, string Name) f)
    {
        var list = new List<(XYZ, XYZ)>();
        foreach (var n in ctx.Args["keep_out_from_frame_ll_mm"] as JsonArray ?? new JsonArray())
        {
            var a = (JsonArray)n!;
            list.Add((new XYZ(f.Min.X + Units.FromMm(a[0]!.GetValue<double>()), f.Min.Y + Units.FromMm(a[1]!.GetValue<double>()), 0),
                      new XYZ(f.Min.X + Units.FromMm(a[2]!.GetValue<double>()), f.Min.Y + Units.FromMm(a[3]!.GetValue<double>()), 0)));
        }
        return list;
    }

    private static List<XYZ> Candidates(OpContext ctx, string single, string many, (XYZ Min, XYZ Max, string Name) f)
    {
        var pts = new List<JsonObject>();
        if (ctx.Args[many] is JsonArray arr) pts.AddRange(arr.Select(x => (JsonObject)x!));
        else pts.Add(Json.Obj(ctx.Args, single, true));
        if (pts.Count == 0) throw new HostError(ErrorCodes.BadRequest, "At least one candidate position is required.");
        return pts.Select(a => new XYZ(f.Min.X + Units.FromMm(Json.Dbl(a, "x", true)!.Value), f.Min.Y + Units.FromMm(Json.Dbl(a, "y", true)!.Value), 0)).ToList();
    }

    private static string? Conflict((XYZ Min, XYZ Max) b, (XYZ Min, XYZ Max, string Name) f, IEnumerable<(ElementId Id, XYZ Min, XYZ Max)> occ,
                                    List<(XYZ Min, XYZ Max)> keepOut)
    {
        var tol = Units.FromMm(0.01);
        if (b.Min.X < f.Min.X - tol || b.Min.Y < f.Min.Y - tol || b.Max.X > f.Max.X + tol || b.Max.Y > f.Max.Y + tol) return "outside the frame";
        // touching edges (e.g. a schedule stacked under another with gap 0) are not an overlap
        foreach (var o in occ)
            if (o.Min.X < b.Max.X - tol && o.Max.X > b.Min.X + tol && o.Min.Y < b.Max.Y - tol && o.Max.Y > b.Min.Y + tol) return $"overlaps element {o.Id.Value}";
        foreach (var k in keepOut)
            if (k.Min.X < b.Max.X - tol && k.Max.X > b.Min.X + tol && k.Min.Y < b.Max.Y - tol && k.Max.Y > b.Min.Y + tol) return "overlaps a reserved area";
        return null;
    }

    /// <summary>
    /// Generic free-position search (independent of sheet format and scale): the measured box (incl. title) is translated
    /// over a grid of positions inside the frame, in the preferred reading order, and the first position clear of the frame
    /// edge, other viewports/schedules and reserved areas (+ gap) is returned as the required anchor offset; null if none.
    /// </summary>
    private static XYZ? AutoOffset((XYZ Min, XYZ Max) box, (XYZ Min, XYZ Max, string Name) f,
                                   List<(ElementId Id, XYZ Min, XYZ Max)> occ, List<(XYZ Min, XYZ Max)> keep, JsonObject auto)
    {
        var step = Units.FromMm(Json.Dbl(auto, "step_mm", false) ?? 2);
        var gap = Units.FromMm(Json.Dbl(auto, "gap_mm", false) ?? 3);
        var prefer = Json.Str(auto, "prefer", false) ?? "top-left";
        double w = box.Max.X - box.Min.X, h = box.Max.Y - box.Min.Y;
        var xs = new List<double>(); for (var x = f.Min.X; x + w <= f.Max.X + 1e-9; x += step) xs.Add(x);
        var ys = new List<double>(); for (var y = f.Min.Y; y + h <= f.Max.Y + 1e-9; y += step) ys.Add(y);
        if (prefer.StartsWith("top")) ys.Reverse();
        if (prefer.Contains("right")) xs.Reverse();       // also "top-right-columns" / "bottom-right-columns"
        bool Clear(double x0, double y0)
        {
            double x1 = x0 + w, y1 = y0 + h;
            foreach (var o in occ)
                if (o.Min.X - gap < x1 && o.Max.X + gap > x0 && o.Min.Y - gap < y1 && o.Max.Y + gap > y0) return false;
            foreach (var k in keep)
                if (k.Min.X < x1 && k.Max.X > x0 && k.Min.Y < y1 && k.Max.Y > y0) return false;
            return true;
        }
        var colsFirst = prefer.Contains("column");
        if (colsFirst) { foreach (var x in xs) foreach (var y in ys) if (Clear(x, y)) return new XYZ(x - box.Min.X, y - box.Min.Y, 0); }
        else { foreach (var y in ys) foreach (var x in xs) if (Clear(x, y)) return new XYZ(x - box.Min.X, y - box.Min.Y, 0); }
        return null;
    }

    private static JsonObject Rel(XYZ p, (XYZ Min, XYZ Max, string Name) f) => new()
    {
        ["x"] = Units.ToMm(p.X - f.Min.X), ["y"] = Units.ToMm(p.Y - f.Min.Y),
    };
    /// <summary>sheet.viewports (read): every viewport on a sheet with its box, its title box and the union, in mm from the
    /// title-block lower-left — for diagnostics and independent layout checks.</summary>
    private static JsonNode SheetViewports(OpContext ctx)
    {
        var sheet = Resolve.Element<ViewSheet>(ctx.Doc, Json.Long(ctx.Args, "sheet_id", true), "Sheet");
        var f = Frame(ctx.Doc, sheet);
        var arr = new JsonArray();
        foreach (var id in sheet.GetAllViewports())
        {
            if (ctx.Doc.GetElement(id) is not Viewport vp) continue;
            var o = vp.GetBoxOutline();
            Outline? l = null;
            try { l = vp.GetLabelOutline(); } catch (Exception) { /* no title */ }
            var u = ViewportBox(vp);
            var v = ctx.Doc.GetElement(vp.ViewId) as View;
            arr.Add(new JsonObject
            {
                ["viewport_id"] = vp.Id.Value, ["view_id"] = vp.ViewId.Value, ["view"] = v?.Name, ["scale"] = v?.Scale,
                ["box_min_mm"] = Rel(o.MinimumPoint, f), ["box_max_mm"] = Rel(o.MaximumPoint, f),
                ["title_min_mm"] = l == null || l.IsEmpty ? null : Rel(l.MinimumPoint, f), ["title_max_mm"] = l == null || l.IsEmpty ? null : Rel(l.MaximumPoint, f),
                ["union_min_mm"] = Rel(u.Min, f), ["union_max_mm"] = Rel(u.Max, f),
                ["size_mm"] = new JsonArray(Units.ToMm(u.Max.X - u.Min.X), Units.ToMm(u.Max.Y - u.Min.Y)),
            });
        }
        return new JsonObject { ["sheet_id"] = sheet.Id.Value, ["frame"] = FrameJson(f), ["viewports"] = arr };
    }

    /// <summary>
    /// sheet.place_views (IA-02/IA-11): place several owned views on one sheet together, independent of the sheet format,
    /// the scales and what the views show.
    ///  1. every view is placed with its exact viewport type and title (same rules as sheet.place_view) and measured
    ///     with the title (Viewport.GetBoxOutline + GetLabelOutline);
    ///  2. the exact layout solver (Host.Core SheetPacker) proposes positions clear of the frame edge, the schedules and
    ///     viewports already on the sheet (+ gap) and the reserved areas, keeping the given reading order where the sheet
    ///     allows and otherwise the order with the fewest inversions (reported);
    ///  3. every viewport is moved, re-measured and checked again by the host (frame, occupants, reserved areas and
    ///     each other incl. titles) — POSTCONDITION_FAILED and a rollback on any overlap, never a silent overlap;
    ///  4. detail numbers are set (via temporary unique values, so a requested number taken by another new viewport's
    ///     automatic number does not collide) and the viewports are stamped as owned.
    /// Nothing is placed if the views do not fit together.
    /// </summary>
    private static JsonNode PlaceViews(OpContext ctx)
    {
        var sheet = Resolve.Element<ViewSheet>(ctx.Doc, Json.Long(ctx.Args, "sheet_id", true), "Sheet");
        ctx.RequireModifiable(sheet, "Sheet");
        var f = Frame(ctx.Doc, sheet);
        var keep = KeepOuts(ctx, f);
        var specs = (ctx.Args["views"] as JsonArray ?? throw new HostError(ErrorCodes.BadRequest, "views is required."))
            .Select(n => n as JsonObject ?? throw new HostError(ErrorCodes.BadRequest, "Each view must be an object.")).ToList();
        if (specs.Count is 0 or > 12) throw new HostError(ErrorCodes.BadRequest, "views must list 1..12 views.");
        var views = specs.Select(a =>
        {
            var v = Resolve.Element<View>(ctx.Doc, Json.Long(a, "view_id", true), "View");
            ctx.RequireModifiable(v, "View");
            return v;
        }).ToList();
        if (views.Select(v => v.Id.Value).Distinct().Count() != views.Count) throw new HostError(ErrorCodes.BadRequest, "A view is listed twice.");
        var keys = specs.Select((a, i) => Json.Str(a, "key", false) ?? i.ToString()).ToList();
        if (keys.Distinct(StringComparer.Ordinal).Count() != keys.Count) throw new HostError(ErrorCodes.BadRequest, "View keys must be unique.");
        var gap = Json.Dbl(ctx.Args, "gap_mm", false) ?? 3;
        var prefer = Json.Str(ctx.Args, "prefer", false) ?? "top-left";
        if (!SheetPacker.Preferences.Contains(prefer)) throw new HostError(ErrorCodes.BadRequest, $"prefer must be one of: {string.Join(", ", SheetPacker.Preferences)}.");

        return ctx.Tx("place views", () =>
        {
            var centre = (f.Min + f.Max) / 2;
            var vps = new List<Viewport>();
            for (var i = 0; i < views.Count; i++)
            {
                if (!Viewport.CanAddViewToSheet(ctx.Doc, sheet.Id, views[i].Id))
                    throw new HostError(ErrorCodes.Unsupported, $"View {views[i].Id.Value} cannot be placed on this sheet (already placed?).");
                var vp = Viewport.Create(ctx.Doc, sheet.Id, views[i].Id, centre);
                ApplyViewportTitle(ctx.Doc, vp, specs[i]);
                vps.Add(vp);
            }
            ctx.Doc.Regenerate();
            var boxes = vps.Select(ViewportBox).ToList();
            var newIds = vps.Select(v => v.Id.Value).ToHashSet();
            var occ = SheetOccupants(ctx.Doc, sheet, ElementId.InvalidElementId).Where(o => !newIds.Contains(o.Id.Value)).ToList();

            PaperRect P(XYZ mn, XYZ mx) => new(Units.ToMm(mn.X - f.Min.X), Units.ToMm(mn.Y - f.Min.Y), Units.ToMm(mx.X - f.Min.X), Units.ToMm(mx.Y - f.Min.Y));
            var area = new PaperRect(0, 0, Units.ToMm(f.Max.X - f.Min.X), Units.ToMm(f.Max.Y - f.Min.Y));
            var items = boxes.Select((b, i) => new PackItem(keys[i], Units.ToMm(b.Max.X - b.Min.X), Units.ToMm(b.Max.Y - b.Min.Y))).ToList();
            var sizes = new JsonArray(items.Select(it => (JsonNode)new JsonObject { ["key"] = it.Key, ["size_mm"] = new JsonArray(it.W, it.H) }).ToArray());
            var res = SheetPacker.Pack(area, occ.Select(o => P(o.Min, o.Max)).ToList(), keep.Select(k => P(k.Min, k.Max)).ToList(), items, gap, prefer)
                ?? throw new HostError(ErrorCodes.BadRequest, "The views do not fit on this sheet together in any order (measured sizes incl. titles). Rolled back.",
                    new JsonObject { ["frame"] = FrameJson(f), ["views"] = sizes,
                                     ["occupied_mm2"] = occ.Sum(o => Units.ToMm(o.Max.X - o.Min.X) * Units.ToMm(o.Max.Y - o.Min.Y)),
                                     ["views_mm2"] = items.Sum(it => it.W * it.H), ["frame_mm2"] = area.W * area.H });

            for (var i = 0; i < vps.Count; i++)
            {
                var t = res.Placed[keys[i]];
                var d = new XYZ(f.Min.X + Units.FromMm(t.X0) - boxes[i].Min.X, f.Min.Y + Units.FromMm(t.Y0) - boxes[i].Min.Y, 0);
                vps[i].SetBoxCenter(vps[i].GetBoxCenter() + d);
            }
            ctx.Doc.Regenerate();

            // host postcondition, independent of the solver: re-measured boxes incl. titles
            var placed = vps.Select(ViewportBox).ToList();
            var tol = Units.FromMm(0.01);
            for (var i = 0; i < vps.Count; i++)
            {
                var why = Conflict(placed[i], f, occ, keep);
                for (var j = 0; why == null && j < vps.Count; j++)
                    if (j != i && placed[j].Min.X < placed[i].Max.X - tol && placed[j].Max.X > placed[i].Min.X + tol
                        && placed[j].Min.Y < placed[i].Max.Y - tol && placed[j].Max.Y > placed[i].Min.Y + tol)
                        why = $"overlaps the new viewport of '{keys[j]}'";
                if (why != null)
                    throw new HostError(ErrorCodes.PostconditionFailed, $"Viewport of '{keys[i]}' {why} after placement. Rolled back.",
                        new JsonObject { ["frame"] = FrameJson(f), ["views"] = sizes });
            }

            // detail numbers: temporary unique values first (the new viewports' automatic numbers may hold a requested one)
            for (var i = 0; i < vps.Count; i++)
                if (Json.Str(specs[i], "detail_number", false) != null)
                    vps[i].get_Parameter(BuiltInParameter.VIEWPORT_DETAIL_NUMBER)?.Set($"~{ctx.RequestId[..8]}-{i}");
            for (var i = 0; i < vps.Count; i++)
                if (Json.Str(specs[i], "detail_number", false) is { } dn)
                {
                    var p = vps[i].get_Parameter(BuiltInParameter.VIEWPORT_DETAIL_NUMBER) ?? throw new HostError(ErrorCodes.NotFound, "Viewport has no detail number.");
                    try { p.Set(dn); }
                    catch (Exception ex) { throw new HostError(ErrorCodes.NameConflict, $"Detail number '{dn}' refused: {ex.Message}"); }
                }

            var outV = new JsonArray();
            var byKey = new JsonObject();
            for (var i = 0; i < vps.Count; i++)
            {
                Ownership.Stamp(vps[i], ctx.RequestId, "viewport");
                byKey[keys[i]] = vps[i].Id.Value;
                outV.Add(new JsonObject
                {
                    ["key"] = keys[i], ["view_id"] = views[i].Id.Value, ["viewport_id"] = vps[i].Id.Value,
                    ["detail_number"] = vps[i].get_Parameter(BuiltInParameter.VIEWPORT_DETAIL_NUMBER)?.AsString(),
                    ["viewport_type"] = ctx.Doc.GetElement(vps[i].GetTypeId())?.Name,
                    ["outline_min_from_frame_ll_mm"] = Rel(placed[i].Min, f), ["outline_max_from_frame_ll_mm"] = Rel(placed[i].Max, f),
                });
            }
            return (JsonNode)new JsonObject
            {
                ["sheet_id"] = sheet.Id.Value, ["frame"] = FrameJson(f), ["prefer"] = prefer, ["gap_mm"] = gap,
                ["requested_order"] = new JsonArray(keys.Select(k => (JsonNode)k).ToArray()),
                ["order"] = new JsonArray(res.Order.Select(k => (JsonNode)k).ToArray()),
                ["inversions"] = res.Inversions, ["orders_tried"] = res.OrdersTried,
                ["viewports"] = outV, ["viewport_ids"] = byKey,
            };
        });
    }
}
