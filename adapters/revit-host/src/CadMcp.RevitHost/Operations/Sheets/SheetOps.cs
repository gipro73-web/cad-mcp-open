using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using CadMcp.Host.Core;
using static CadMcp.RevitHost.ViewHelpers;

namespace CadMcp.RevitHost;

/// <summary>
/// Sheets and export (STABILIZATION-01 S3 domain module): sheets; viewports and schedule instances placed by the actual
/// title-block bounds with overlap refusal and reserved areas (SheetOps.Layout.cs); viewport titles; PDF export.
/// Formerly in OpsDoc and OpsDocLayout.
/// </summary>
internal static partial class SheetOps
{
    public static readonly Dictionary<string, Func<OpContext, JsonNode>> Table = new(StringComparer.Ordinal)
    {
        ["sheet.create"] = CreateSheet,
        ["sheet.place_view"] = PlaceView,
        ["sheet.place_schedule"] = PlaceSchedule,
        ["export.pdf"] = ExportPdf,
        ["sheet.viewports"] = SheetViewports,
        ["sheet.place_views"] = PlaceViews,
    };

    private static (XYZ Min, XYZ Max, string Name) Frame(Document doc, ViewSheet sheet)
    {
        var tbs = new FilteredElementCollector(doc, sheet.Id).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsNotElementType().ToElements();
        if (tbs.Count != 1) throw new HostError(ErrorCodes.Ambiguous, $"Sheet must have exactly one title block ({tbs.Count}).");
        var bb = tbs[0].get_BoundingBox(sheet) ?? throw new HostError(ErrorCodes.RevitApiError, "Title block has no bounds.");
        return (bb.Min, bb.Max, tbs[0].Name);
    }

    private static JsonObject FrameJson((XYZ Min, XYZ Max, string Name) f) => new()
    {
        ["title_block"] = f.Name, ["min_mm"] = Units.PointJson(f.Min), ["max_mm"] = Units.PointJson(f.Max),
        ["width_mm"] = Units.ToMm(f.Max.X - f.Min.X), ["height_mm"] = Units.ToMm(f.Max.Y - f.Min.Y),
    };

    private static JsonNode CreateSheet(OpContext ctx)
    {
        var number = Json.Str(ctx.Args, "number", true)!;
        if (new FilteredElementCollector(ctx.Doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().Any(s => s.SheetNumber == number))
            throw new HostError(ErrorCodes.NameConflict, $"Sheet number '{number}' already exists.");
        var tb = Resolve.FamilySymbol(ctx.Doc, BuiltInCategory.OST_TitleBlocks, Json.Obj(ctx.Args, "title_block", true));
        return ctx.Tx("create sheet", () =>
        {
            var s = ViewSheet.Create(ctx.Doc, tb.Id);
            s.SheetNumber = number;
            s.Name = Json.Str(ctx.Args, "name", true)!;
            ctx.Doc.Regenerate();
            var tbInst = new FilteredElementCollector(ctx.Doc, s.Id).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsNotElementType().FirstElement();
            var tbSet = tbInst == null ? new JsonObject() : Params.SetAll(tbInst, ctx.Args["title_block_params"] as JsonObject);
            ctx.Doc.Regenerate();
            if (tbInst != null) Ownership.Stamp(tbInst, ctx.RequestId, "title_block"); // later edits via set_instance_params
            Ownership.Stamp(s, ctx.RequestId, "sheet");
            return (JsonNode)new JsonObject { ["sheet_id"] = s.Id.Value, ["number"] = s.SheetNumber, ["name"] = s.Name, ["frame"] = FrameJson(Frame(ctx.Doc, s)),
                ["title_block_instance_id"] = tbInst?.Id.Value, ["title_block_params"] = tbSet };
        });
    }

    /// <summary>
    /// Place a viewport at the first candidate centre (relative to the actual frame lower-left) where its outline, including
    /// the view title, lies inside the frame, clear of other viewports/schedules and of reserved areas (e.g. the stamp).
    /// Every rejected candidate is reported with its measured outline and reason; nothing is placed if none fits.
    /// </summary>
    private static JsonNode PlaceView(OpContext ctx)
    {
        var sheet = Resolve.Element<ViewSheet>(ctx.Doc, Json.Long(ctx.Args, "sheet_id", true), "Sheet");
        ctx.RequireModifiable(sheet, "Sheet");
        var view = OwnedView(ctx);
        var f = Frame(ctx.Doc, sheet);
        var cands = ctx.Args["auto"] is JsonObject
            ? new List<XYZ> { (f.Min + f.Max) / 2 }
            : Candidates(ctx, "center_from_frame_ll_mm", "candidates_from_frame_ll_mm", f);
        var keep = KeepOuts(ctx, f);
        return ctx.Tx("place view", () =>
        {
            if (!Viewport.CanAddViewToSheet(ctx.Doc, sheet.Id, view.Id))
                throw new HostError(ErrorCodes.Unsupported, "This view cannot be placed on this sheet (already placed?).");
            var vp = Viewport.Create(ctx.Doc, sheet.Id, view.Id, cands[0]);
            ApplyViewportTitle(ctx.Doc, vp, ctx.Args);
            var tried = new JsonArray();
            var chosen = -1;
            (XYZ Min, XYZ Max) box = default;
            if (ctx.Args["auto"] is JsonObject autoV)
            {
                ctx.Doc.Regenerate();
                box = ViewportBox(vp);
                var offv = AutoOffset(box, f, SheetOccupants(ctx.Doc, sheet, vp.Id).ToList(), keep, autoV);
                if (offv == null)
                    throw new HostError(ErrorCodes.BadRequest, "No free position on the sheet for this view (measured size incl. title). Rolled back.",
                        new JsonObject { ["frame"] = FrameJson(f), ["size_mm"] = new JsonArray(Units.ToMm(box.Max.X - box.Min.X), Units.ToMm(box.Max.Y - box.Min.Y)) });
                cands = new List<XYZ> { vp.GetBoxCenter() + offv };
            }
            for (var i = 0; i < cands.Count; i++)
            {
                vp.SetBoxCenter(cands[i]);
                ctx.Doc.Regenerate();
                box = ViewportBox(vp);
                var why = Conflict(box, f, SheetOccupants(ctx.Doc, sheet, vp.Id), keep);
                tried.Add(new JsonObject { ["candidate"] = i, ["outline_min_mm"] = Rel(box.Min, f), ["outline_max_mm"] = Rel(box.Max, f), ["rejected"] = why });
                if (why == null) { chosen = i; break; }
            }
            if (chosen < 0)
                throw new HostError(ErrorCodes.BadRequest, "No candidate position fits (frame, other viewports/schedules, reserved areas). Rolled back.",
                    new JsonObject { ["frame"] = FrameJson(f), ["tried"] = tried });
            if (Json.Str(ctx.Args, "detail_number", false) is { } dn)
            {
                var p = vp.get_Parameter(BuiltInParameter.VIEWPORT_DETAIL_NUMBER) ?? throw new HostError(ErrorCodes.NotFound, "Viewport has no detail number.");
                try { p.Set(dn); }
                catch (Exception ex) { throw new HostError(ErrorCodes.NameConflict, $"Detail number '{dn}' refused: {ex.Message}"); }
            }
            Ownership.Stamp(vp, ctx.RequestId, "viewport");
            return (JsonNode)new JsonObject { ["viewport_id"] = vp.Id.Value, ["frame"] = FrameJson(f), ["chosen_candidate"] = chosen, ["tried"] = tried,
                ["detail_number"] = vp.get_Parameter(BuiltInParameter.VIEWPORT_DETAIL_NUMBER)?.AsString(),
                ["viewport_type"] = ctx.Doc.GetElement(vp.GetTypeId())?.Name,
                ["outline_min_mm"] = Units.PointJson(box.Min), ["outline_max_mm"] = Units.PointJson(box.Max) };
        });
    }

    /// <summary>
    /// View title on the sheet (IA-02): exact viewport type, its underline length and the title position (centred above
    /// per GOST 2.305, below, or the type's default), applied before measuring so the title is part of the box.
    /// </summary>
    private static void ApplyViewportTitle(Document doc, Viewport vp, JsonObject a)
    {
        if (Json.Str(a, "viewport_type", false) is not { } vpt) return;
        var types = new FilteredElementCollector(doc).OfClass(typeof(ElementType)).Cast<ElementType>()
            .Where(t => (t.FamilyName == "Viewport" || t.FamilyName == "Видовой экран") && t.Name == vpt).ToList();
        if (types.Count != 1) throw new HostError(types.Count == 0 ? ErrorCodes.NotFound : ErrorCodes.Ambiguous, $"Viewport type '{vpt}' not found exactly.");
        vp.ChangeTypeId(types[0].Id);
        // the title's underline length is per viewport (native Viewport.LabelLineLength); by default it can be far
        // longer than the view and inflates the measured box — the plan passes a length fitted to the title text
        if (Json.Dbl(a, "title_line_mm", false) is { } tl) vp.LabelLineLength = Units.FromMm(tl);
        doc.Regenerate();
        var pos = Json.Str(a, "title_position", false) ?? "above";
        if (pos is "above" or "below")
        {
            var bo = vp.GetBoxOutline();
            var lo = vp.GetLabelOutline();
            if (lo != null && !lo.IsEmpty)
            {
                var lw = lo.MaximumPoint.X - lo.MinimumPoint.X;
                var lh = lo.MaximumPoint.Y - lo.MinimumPoint.Y;
                var gapT = Units.FromMm(Json.Dbl(a, "title_gap_mm", false) ?? 2);
                var tx = (bo.MinimumPoint.X + bo.MaximumPoint.X) / 2 - lw / 2;
                var ty = pos == "above" ? bo.MaximumPoint.Y + gapT : bo.MinimumPoint.Y - gapT - lh;
                vp.LabelOffset = vp.LabelOffset + new XYZ(tx - lo.MinimumPoint.X, ty - lo.MinimumPoint.Y, 0);
                doc.Regenerate();
            }
        }
        else if (pos != "default") throw new HostError(ErrorCodes.BadRequest, "title_position must be above | below | default.");
    }

    private static JsonNode PlaceSchedule(OpContext ctx)
    {
        var sheet = Resolve.Element<ViewSheet>(ctx.Doc, Json.Long(ctx.Args, "sheet_id", true), "Sheet");
        ctx.RequireModifiable(sheet, "Sheet");
        var sch = Resolve.Element<ViewSchedule>(ctx.Doc, Json.Long(ctx.Args, "schedule_id", true), "Schedule");
        var f = Frame(ctx.Doc, sheet);
        List<XYZ> cands;
        // stacked directly under / above an existing schedule on the same sheet, left edges aligned (e.g. the ADSK
        // 'Материалы' table under the rebar specification); measured from the actual bounds, independent of format/scale
        BoundingBoxXYZ? relTo = null;
        var relSide = "";
        ElementId? relInstanceId = null;
        foreach (var (key, side) in new[] { ("below_instance_id", "below"), ("above_instance_id", "above") })
        {
            if (Json.Long(ctx.Args, key, false) is not { } refId) continue;
            if (relTo != null) throw new HostError(ErrorCodes.BadRequest, "Give either below_instance_id or above_instance_id.");
            var other = ctx.Doc.GetElement(Resolve.Id(refId)) as ScheduleSheetInstance
                ?? throw new HostError(ErrorCodes.NotFound, $"Schedule instance {refId} not found.");
            if (other.OwnerViewId != sheet.Id) throw new HostError(ErrorCodes.BadRequest, "The reference schedule is on another sheet.");
            relTo = other.get_BoundingBox(sheet) ?? throw new HostError(ErrorCodes.RevitApiError, "Reference schedule has no bounds.");
            relSide = side;
            relInstanceId = other.Id;
        }
        var relGap = Units.FromMm(Json.Dbl(ctx.Args, "gap_mm", false) ?? 0);
        if (relTo != null) cands = new List<XYZ> { new XYZ(relTo.Min.X, relTo.Min.Y, 0) };
        else if (ctx.Args["auto"] is JsonObject) cands = new List<XYZ> { new XYZ(f.Min.X, f.Max.Y, 0) };
        else cands = Candidates(ctx, "top_left_from_frame_ll_mm", "candidates_from_frame_ll_mm", f);
        var keep = KeepOuts(ctx, f);
        return ctx.Tx("place schedule", () =>
        {
            var si = ScheduleSheetInstance.Create(ctx.Doc, sheet.Id, sch.Id, cands[0]);
            var tried = new JsonArray();
            var chosen = -1;
            BoundingBoxXYZ? bb = null;
            ElementId? stackedOn = null;
            if (relTo != null)
            {
                // exact stacking (IA-02): a schedule instance's bounding box is its printed frame inflated by a margin m on
                // every side, and m = box top - insertion point (measured, B2.2 run 1: 2.12 mm; frame width 185 = 189.23 - 2m);
                // row heights from TableData are not used because wrapped header rows grow on the sheet
                var other = (ScheduleSheetInstance)ctx.Doc.GetElement(relInstanceId!);
                ctx.Doc.Regenerate();
                var b0 = si.get_BoundingBox(sheet) ?? throw new HostError(ErrorCodes.RevitApiError, "Schedule has no bounds.");
                var mOther = relTo.Max.Y - other.Point.Y;
                var mMine = b0.Max.Y - si.Point.Y;
                var dx = (relTo.Min.X + mOther) - (b0.Min.X + mMine);
                var dy = relSide == "below"
                    ? (relTo.Min.Y + mOther - relGap) - (b0.Max.Y - mMine)
                    : (relTo.Max.Y - mOther + relGap) - (b0.Min.Y + mMine);
                cands = new List<XYZ> { si.Point + new XYZ(dx, dy, 0) };
                stackedOn = other.Id;
            }
            else if (ctx.Args["auto"] is JsonObject autoS)
            {
                ctx.Doc.Regenerate();
                var b0 = si.get_BoundingBox(sheet) ?? throw new HostError(ErrorCodes.RevitApiError, "Schedule has no bounds.");
                var offs = AutoOffset((b0.Min, b0.Max), f, SheetOccupants(ctx.Doc, sheet, si.Id).ToList(), keep, autoS);
                if (offs == null)
                    throw new HostError(ErrorCodes.BadRequest, "No free position on the sheet for this schedule. Rolled back.",
                        new JsonObject { ["size_mm"] = new JsonArray(Units.ToMm(b0.Max.X - b0.Min.X), Units.ToMm(b0.Max.Y - b0.Min.Y)) });
                cands = new List<XYZ> { si.Point + offs };
            }
            for (var i = 0; i < cands.Count; i++)
            {
                si.Point = cands[i];
                ctx.Doc.Regenerate();
                bb = si.get_BoundingBox(sheet);
                // the table it is stacked on touches it by design (their margins overlap); every other occupant is checked
                var occ = SheetOccupants(ctx.Doc, sheet, si.Id).Where(o => stackedOn == null || o.Id != stackedOn);
                var why = bb == null ? "no bounds" : Conflict((bb.Min, bb.Max), f, occ, keep);
                tried.Add(new JsonObject { ["candidate"] = i, ["box_min_mm"] = bb == null ? null : Rel(bb.Min, f), ["box_max_mm"] = bb == null ? null : Rel(bb.Max, f), ["rejected"] = why });
                if (why == null) { chosen = i; break; }
            }
            if (chosen < 0)
                throw new HostError(ErrorCodes.BadRequest, "No candidate position fits the schedule (frame, other elements, reserved areas). Rolled back.",
                    new JsonObject { ["frame"] = FrameJson(f), ["tried"] = tried });
            Ownership.Stamp(si, ctx.RequestId, "schedule_instance");
            return (JsonNode)new JsonObject { ["instance_id"] = si.Id.Value, ["frame"] = FrameJson(f), ["chosen_candidate"] = chosen, ["tried"] = tried,
                ["box_min_mm"] = Units.PointJson(bb!.Min), ["box_max_mm"] = Units.PointJson(bb.Max) };
        });
    }

    /// <summary>Printed table height: header (incl. title) + body row heights, sheet units.</summary>
    internal static double TableHeight(ViewSchedule s)
    {
        var td = s.GetTableData();
        double h = 0;
        foreach (var st in new[] { SectionType.Header, SectionType.Body })
        {
            var sd = td.GetSectionData(st);
            if (sd == null || sd.HideSection) continue;
            for (var r = sd.FirstRowNumber; r <= sd.LastRowNumber; r++) h += sd.GetRowHeight(r);
        }
        return h;
    }

    private static JsonNode ExportPdf(OpContext ctx)
    {
        var ids = (ctx.Args["sheet_ids"] as JsonArray ?? throw new HostError(ErrorCodes.BadRequest, "sheet_ids required")).Select(n => n!.GetValue<long>()).ToList();
        var name = Json.Str(ctx.Args, "file_name", true)!;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new HostError(ErrorCodes.BadRequest, "file_name contains invalid characters.");
        var docDir = Path.GetDirectoryName(Path.GetFullPath(ctx.Doc.PathName))!;
        var folder = Path.GetFullPath(Path.Combine(docDir, "..", "pdf"));
        Directory.CreateDirectory(folder);
        var list = new List<ElementId>();
        foreach (var id in ids)
        {
            var s = Resolve.Element<ViewSheet>(ctx.Doc, id, "Sheet");
            list.Add(s.Id);
        }
        var color = Json.Str(ctx.Args, "color", false) ?? "color";
        var opts = new PDFExportOptions { FileName = name, Combine = true, ZoomType = ZoomType.Zoom, ZoomPercentage = 100, PaperFormat = ExportPaperFormat.Default,
            HideCropBoundaries = true, HideScopeBoxes = true, HideReferencePlane = true, HideUnreferencedViewTags = true,
            // black_lines: native Revit print setting (all lines and text black) for GOST monochrome sheets (IA-02);
            // color is kept for the pen calibration exports that identify views by colour
            ColorDepth = color switch
            {
                "black_lines" => ColorDepthType.BlackLine, "grayscale" => ColorDepthType.GrayScale, "color" => ColorDepthType.Color,
                _ => throw new HostError(ErrorCodes.BadRequest, "color must be black_lines | grayscale | color."),
            } };
        var target = Path.Combine(folder, name + ".pdf");
        var existed = File.Exists(target);
        if (existed) throw new HostError(ErrorCodes.NameConflict, "Target PDF already exists; choose a new file_name (no overwrite).");
        ctx.Effects.BeginExternal("pdf export");    // an exception inside Export leaves the file state unproven (AUD-006)
        var ok = ctx.Doc.Export(folder, list, opts);
        ctx.Effects.EndExternal("pdf export", applied: File.Exists(target));
        if (!ok || !File.Exists(target)) throw new HostError(ErrorCodes.RevitApiError, "PDF export reported failure or produced no file.");
        return new JsonObject { ["pdf"] = target, ["bytes"] = new FileInfo(target).Length, ["sheets"] = ids.Count, ["color"] = color,
            ["folder_rule"] = "<document folder>/../pdf, no overwrite" };
    }
}
