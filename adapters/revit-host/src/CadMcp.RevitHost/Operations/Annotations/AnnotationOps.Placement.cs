using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using CadMcp.Host.Core;
using static CadMcp.RevitHost.ViewHelpers;

namespace CadMcp.RevitHost;

internal static partial class AnnotationOps
{
    private static double TypeTextSizeFt(Element dimOrType, Document doc)
    {
        var t = doc.GetElement(dimOrType.GetTypeId()) ?? dimOrType;
        var p = t.get_Parameter(BuiltInParameter.TEXT_SIZE);
        return p != null && p.HasValue && p.AsDouble() > 0 ? p.AsDouble() : Units.FromMm(2.5);
    }

    private static double TypeWidthFactor(Element dim, Document doc)
    {
        var t = doc.GetElement(dim.GetTypeId());
        var p = t?.get_Parameter(BuiltInParameter.TEXT_WIDTH_SCALE);
        return p != null && p.HasValue && p.AsDouble() > 0 ? p.AsDouble() : 1.0;
    }


    /// <summary>
    /// Leaders of multi-rebar annotations in a view, approximated as the segment from the tag head to the nearer end of
    /// the annotation's dimension line: the MRA draws this leader itself, it is not part of the tag's box (B2.2 run 13:
    /// a '50' moved outside sat on the leader of 'поз.2').
    /// </summary>
    internal static List<(XYZ A, XYZ B, long Id)> MraLeaders(Document doc, View v)
    {
        var res = new List<(XYZ, XYZ, long)>();
        foreach (var m in new FilteredElementCollector(doc, v.Id).OfClass(typeof(MultiReferenceAnnotation)).Cast<MultiReferenceAnnotation>())
        {
            if (doc.GetElement(m.TagId) is not IndependentTag mt || doc.GetElement(m.DimensionId) is not Dimension md || md.Curve is not Line ml) continue;
            var dir = ml.Direction.Normalize();
            XYZ e0, e1;
            if (md.NumberOfSegments > 0)
            {
                var segs = md.Segments.Cast<DimensionSegment>().ToList();
                e0 = segs[0].Origin - dir * ((segs[0].Value ?? 0) / 2);
                e1 = segs[^1].Origin + dir * ((segs[^1].Value ?? 0) / 2);
            }
            else
            {
                e0 = md.Origin - dir * ((md.Value ?? 0) / 2);
                e1 = md.Origin + dir * ((md.Value ?? 0) / 2);
            }
            XYZ head;
            try { head = mt.TagHeadPosition; } catch (Exception) { continue; }
            res.Add((head, head.DistanceTo(e0) <= head.DistanceTo(e1) ? e0 : e1, m.Id.Value));
        }
        return res;
    }

    /// <summary>
    /// For each owned dimension (and dimensions of owned multi-rebar annotations) in the view: a value whose estimated
    /// paper extent (characters x 0.62 x text height x width factor) does not fit between its witness lines + gaps is
    /// moved outside next to the nearer end (first/last segment) or stacked above the line (inner segment); a value
    /// crossed by a grid line of the view is slid along the dimension line just clear of it. Estimates are conservative;
    /// the printed result is verified independently from the PDF (PDF-007, PDF-009).
    /// </summary>
    private static JsonNode AdjustDimensionText(OpContext ctx)
    {
        var v = OwnedView(ctx);
        var scale = v.Scale;
        var gap = Units.FromMm((Json.Dbl(ctx.Args, "gap_mm", false) ?? 1.0) * scale);
        var dims = new List<Dimension>();
        // dimensions the engineer edited (moved value, line, overrides) are kept as they are and reported (rerun safety)
        var kept = new JsonArray();
        var pass = new DigestContext(ctx.Doc);   // S4: the document is not changed before the transaction below
        foreach (var e in new FilteredElementCollector(ctx.Doc, v.Id).OfClass(typeof(Dimension)).Cast<Dimension>())
        {
            if (e is SpotDimension) continue;
            if (Ownership.Read(e, pass) is { } st && (string?)st["owner"] == Ownership.Owner)
            {
                if (Ownership.EditedByUser(st)) { kept.Add(e.Id.Value); continue; }
                dims.Add(e);
            }
        }
        foreach (var m in new FilteredElementCollector(ctx.Doc, v.Id).OfClass(typeof(MultiReferenceAnnotation)).Cast<MultiReferenceAnnotation>())
            if (Ownership.Read(m, pass) is { } st && (string?)st["owner"] == Ownership.Owner && ctx.Doc.GetElement(m.DimensionId) is Dimension md && !dims.Contains(md))
            {
                if (Ownership.EditedByUser(st) || Ownership.EditedByUser(md, pass)) { kept.Add(m.Id.Value); continue; }
                dims.Add(md);
            }
        var grids = new FilteredElementCollector(ctx.Doc, v.Id).OfClass(typeof(Grid)).Cast<Grid>()
            .SelectMany(g => g.GetCurvesInView(DatumExtentType.ViewSpecific, v)).OfType<Line>().ToList();
        var plans = new List<(Dimension D, DimensionSegment? S, XYZ Pos, string Why)>();
        var notAdjustable = new JsonArray();
        // tags in the view (incl. multi-rebar annotation tags with their leaders): a value moved outside must not land on
        // one (B2.2 run 12: a '50' moved outside sat on the leader of 'поз.2')
        var tagBoxes = new FilteredElementCollector(ctx.Doc, v.Id).OfClass(typeof(IndependentTag)).Cast<IndependentTag>()
            .Select(t => t.get_BoundingBox(v)).Where(b => b != null).Select(b => Box2(b!, v, gap / 2)).ToList();
        var mraLeaders = MraLeaders(ctx.Doc, v);
        bool ClearOfTags(XYZ p, XYZ dir, XYZ perp, double w, double h)
        {
            var cs = new[] { p + dir * (w / 2) + perp * (h / 2), p - dir * (w / 2) - perp * (h / 2) };
            double x0 = cs.Min(q => q.DotProduct(v.RightDirection)), x1 = cs.Max(q => q.DotProduct(v.RightDirection));
            double y0 = cs.Min(q => q.DotProduct(v.UpDirection)), y1 = cs.Max(q => q.DotProduct(v.UpDirection));
            if (tagBoxes.Any(b => b.Item1 < x1 && x0 < b.Item2 && b.Item3 < y1 && y0 < b.Item4)) return false;
            return !mraLeaders.Any(l => SegmentHitsBox(l.A, l.B, v, x0 - gap / 2, x1 + gap / 2, y0 - gap / 2, y1 + gap / 2));
        }
        foreach (var d in dims)
        {
            if (d.Curve is not Line dl) continue;
            var dir = dl.Direction.Normalize();
            var perp = v.ViewDirection.CrossProduct(dir).Normalize();
            var h = TypeTextSizeFt(d, ctx.Doc) * scale;
            var wf = TypeWidthFactor(d, ctx.Doc);
            var segs = d.NumberOfSegments > 0 ? d.Segments.Cast<DimensionSegment>().ToList() : new List<DimensionSegment>();
            // an equality chain (e.g. a multi-rebar annotation '200x4=800') prints one text for the whole chain; when no
            // segment text is adjustable, try that text as one value centred on the chain (B2.2 run 11: it sat on grid A)
            if (segs.Count > 1 && segs.All(x => !x.IsTextPositionAdjustable()))
            {
                var o0 = segs[0].Origin; var o1 = segs[^1].Origin;
                var mid = (o0 + o1) / 2;
                var total = segs.Sum(x => x.Value ?? 0);
                var label = $"{segs[0].ValueString}x{segs.Count}={Math.Round(Units.ToMm(total))}";
                XYZ? tpos = null;
                try { tpos = d.TextPosition; } catch (Exception) { /* not exposed for this chain */ }
                if (tpos == null) { notAdjustable.Add(d.Id.Value); continue; }
                var we = label.Length * 0.62 * TypeTextSizeFt(d, ctx.Doc) * wf * scale;
                var pe = tpos;
                foreach (var gl in grids)
                {
                    var gd = gl.Direction.Normalize();
                    if (Math.Abs(gd.DotProduct(dir)) > 0.99) continue;
                    var nrm = v.ViewDirection.CrossProduct(gd).Normalize();
                    var denom = dir.DotProduct(nrm);
                    if (Math.Abs(denom) < 1e-9) continue;
                    var tCross = (gl.Origin - mid).DotProduct(nrm) / denom;
                    var tText = (pe - mid).DotProduct(dir);
                    if (Math.Abs(tCross - tText) < we / 2 + gap)
                    {
                        var right = tCross + we / 2 + gap; var left = tCross - we / 2 - gap;
                        var t = Math.Abs(right - tText) <= Math.Abs(left - tText) ? right : left;
                        pe = mid + dir * t + (pe - mid - dir * tText);
                    }
                }
                if (pe.DistanceTo(tpos) > 1e-6) plans.Add((d, null, pe, "equality text slid off a grid line"));
                continue;
            }
            int n = Math.Max(1, segs.Count);
            for (var i = 0; i < n; i++)
            {
                var s = segs.Count > 0 ? segs[i] : null;
                var canMove = s != null ? s.IsTextPositionAdjustable() : d.IsTextPositionAdjustable();
                if (!canMove) continue;
                var text = s != null ? (s.ValueString ?? "") : (d.ValueString ?? "");
                var len = (s != null ? s.Value : d.Value) ?? 0;
                var origin = s != null ? s.Origin : d.Origin;           // segment midpoint on the dimension line
                var pos = s != null ? s.TextPosition : d.TextPosition;
                var w = Math.Max(1, text.Length) * 0.62 * TypeTextSizeFt(d, ctx.Doc) * wf * scale;
                var along = (pos - origin).DotProduct(dir);
                var lift = pos - origin - dir * along;                  // keep the original side/offset of the value
                XYZ? target = null; string why = "";
                if (w + 2 * gap > len)
                {
                    var sign = segs.Count == 0 ? 1 : (i == 0 ? -1 : (i == n - 1 ? 1 : 0));
                    target = sign != 0
                        ? origin + dir * sign * (len / 2 + gap + w / 2) + lift
                        : origin + lift + perp * (h * 1.6);
                    why = sign != 0 ? "outside: does not fit between witness lines" : "stacked: inner segment too short";
                    if (sign != 0 && !ClearOfTags(target, dir, perp, w, h * 1.1))
                    {
                        // same end, the other side of the dimension line; then one more value width further out
                        var alts = new[] { (origin + dir * sign * (len / 2 + gap + w / 2) - lift, "outside, other side of the line: a tag was in the way"),
                                           (origin + dir * sign * (len / 2 + 2 * gap + 1.5 * w) + lift, "outside, further out: a tag was in the way") };
                        foreach (var (pa, wa) in alts)
                            if (ClearOfTags(pa, dir, perp, w, h * 1.1)) { target = pa; why = wa; break; }
                    }
                }
                var p0 = target ?? pos;
                foreach (var gl in grids)
                {
                    var gd = gl.Direction.Normalize();
                    if (Math.Abs(gd.DotProduct(dir)) > 0.99) continue;  // parallel to the dimension line: cannot cross the value
                    // where the grid line crosses the dimension line, in 'along' coordinates
                    var nrm = v.ViewDirection.CrossProduct(gd).Normalize();
                    var denom = dir.DotProduct(nrm);
                    if (Math.Abs(denom) < 1e-9) continue;
                    var tCross = (gl.Origin - origin).DotProduct(nrm) / denom;
                    var tText = (p0 - origin).DotProduct(dir);
                    if (Math.Abs(tCross - tText) < w / 2 + gap)
                    {
                        var right = tCross + w / 2 + gap; var left = tCross - w / 2 - gap;
                        var t = Math.Abs(right - tText) <= Math.Abs(left - tText) ? right : left;
                        p0 = origin + dir * t + (p0 - origin - dir * tText);
                        why = (why.Length > 0 ? why + "; " : "") + "slid off a grid line";
                    }
                }
                if (p0.DistanceTo(pos) > 1e-6) plans.Add((d, s, p0, why));
            }
        }
        return ctx.Tx("adjust dimension text", () =>
        {
            var res = new JsonArray();
            foreach (var (d, s, p, why) in plans)
            {
                try { if (s != null) s.TextPosition = p; else d.TextPosition = p; }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    // reported, never hidden: the printed check (PDF-009) will show the crossing if it remains
                    notAdjustable.Add(new JsonObject { ["dimension_id"] = d.Id.Value, ["error"] = ex.Message });
                    continue;
                }
                res.Add(new JsonObject { ["dimension_id"] = d.Id.Value, ["value"] = s?.ValueString ?? d.ValueString, ["text_position_mm"] = Units.PointJson(p), ["reason"] = why });
            }
            return (JsonNode)new JsonObject { ["view_id"] = v.Id.Value, ["moved"] = res, ["checked_dimensions"] = dims.Count,
                                              ["kept_manual_edits"] = kept, ["not_adjustable"] = notAdjustable };
        });
    }

    private static (double, double, double, double) Box2(BoundingBoxXYZ x, View v, double pad)
    {
        var r = v.RightDirection; var u = v.UpDirection;
        var pts = new[] { x.Min, x.Max, new XYZ(x.Min.X, x.Max.Y, x.Min.Z), new XYZ(x.Max.X, x.Min.Y, x.Max.Z),
                          new XYZ(x.Min.X, x.Min.Y, x.Max.Z), new XYZ(x.Max.X, x.Max.Y, x.Min.Z) };
        return (pts.Min(p => p.DotProduct(r)) - pad, pts.Max(p => p.DotProduct(r)) + pad, pts.Min(p => p.DotProduct(u)) - pad, pts.Max(p => p.DotProduct(u)) + pad);
    }

    /// <summary>2D segment (in the view plane) against an axis-aligned box: Liang–Barsky clipping.</summary>
    private static bool SegmentHitsBox(XYZ a, XYZ b, View v, double x0, double x1, double y0, double y1)
    {
        double ax = a.DotProduct(v.RightDirection), ay = a.DotProduct(v.UpDirection), bx = b.DotProduct(v.RightDirection), by = b.DotProduct(v.UpDirection);
        double t0 = 0, t1 = 1, dx = bx - ax, dy = by - ay;
        foreach (var (pp, qq) in new[] { (-dx, ax - x0), (dx, x1 - ax), (-dy, ay - y0), (dy, y1 - ay) })
        {
            if (Math.Abs(pp) < 1e-12) { if (qq < 0) return false; continue; }
            var t = qq / pp;
            if (pp < 0) { if (t > t1) return false; if (t > t0) t0 = t; }
            else { if (t < t0) return false; if (t < t1) t1 = t; }
        }
        return t0 <= t1;
    }

    private static bool Overlap(BoundingBoxXYZ a, BoundingBoxXYZ b, View v, double pad)
    {
        var r = v.RightDirection; var u = v.UpDirection;
        (double, double, double, double) Box(BoundingBoxXYZ x)
        {
            var pts = new[] { x.Min, x.Max, new XYZ(x.Min.X, x.Max.Y, x.Min.Z), new XYZ(x.Max.X, x.Min.Y, x.Max.Z),
                              new XYZ(x.Min.X, x.Min.Y, x.Max.Z), new XYZ(x.Max.X, x.Max.Y, x.Min.Z) };
            return (pts.Min(p => p.DotProduct(r)), pts.Max(p => p.DotProduct(r)), pts.Min(p => p.DotProduct(u)), pts.Max(p => p.DotProduct(u)));
        }
        var (ax0, ax1, ay0, ay1) = Box(a); var (bx0, bx1, by0, by1) = Box(b);
        return ax0 < bx1 + pad && bx0 < ax1 + pad && ay0 < by1 + pad && by0 < ay1 + pad;
    }

    /// <summary>
    /// Try candidate head positions (offsets from the tagged element's centre, paper mm x view scale) for an owned tag;
    /// keep the first where the tag box is clear (+ gap) of every other annotation box in the view (dimensions, spot
    /// elevations, tags, text, section/elevation marks, grid heads) — otherwise refuse and report the conflicts.
    /// </summary>
    private static JsonNode PlaceTagClear(OpContext ctx)
    {
        var v = OwnedView(ctx);
        var tag = Resolve.Element<IndependentTag>(ctx.Doc, Json.Long(ctx.Args, "tag_id", true), "Tag");
        ctx.RequireModifiable(tag, "Tag");
        var scale = v.Scale;
        var pad = Units.FromMm((Json.Dbl(ctx.Args, "gap_mm", false) ?? 1.0) * scale);
        var cands = (ctx.Args["candidates_mm"] as JsonArray ?? throw new HostError(ErrorCodes.BadRequest, "candidates_mm required"))
            .Select(n => (JsonObject)n!).ToList();
        var tagged = tag.GetTaggedLocalElementIds().Select(id => ctx.Doc.GetElement(id)).FirstOrDefault(x => x != null)
            ?? throw new HostError(ErrorCodes.NotFound, "Tagged element not found.");
        var tb = tagged.get_BoundingBox(v) ?? tagged.get_BoundingBox(null);
        var c = (tb.Min + tb.Max) / 2;
        // obstacles: compact annotations by their boxes; grids and dimension lines by their segments; dimension values by
        // their estimated text boxes (a grid's or a chain's box spans the whole view and would block every candidate)
        var compactCats = new List<BuiltInCategory> { BuiltInCategory.OST_SpotElevations, BuiltInCategory.OST_TextNotes, BuiltInCategory.OST_RebarTags,
                                                      BuiltInCategory.OST_StructuralFoundationTags, BuiltInCategory.OST_MultiCategoryTags };
        var compact = new FilteredElementCollector(ctx.Doc, v.Id).WherePasses(new ElementMulticategoryFilter(compactCats))
            .WhereElementIsNotElementType().Where(x => x.Id != tag.Id).ToList();
        // section / elevation marks shown in the view: a mark is a line with a head at each end; the heads (number,
        // arrow, sheet reference) are obstacles for tags and leaders — a position tag '2' beside the head of section
        // '2' reads as one label (B2.2 run 11). Boxes in view (right, up) coordinates, head size from the plan.
        var headHalf = Units.FromMm((Json.Dbl(ctx.Args, "section_head_mm", false) ?? 8.0) * scale) / 2;
        var heads = new List<(double X0, double X1, double Y0, double Y1, long Id)>();
        foreach (var mk in new FilteredElementCollector(ctx.Doc, v.Id).OfCategory(BuiltInCategory.OST_Viewers).WhereElementIsNotElementType())
        {
            if (mk.get_BoundingBox(v) is not { } mb) continue;
            var (mx0, mx1, my0, my1) = Box2(mb, v, 0);
            if (mx1 - mx0 >= my1 - my0)
            {
                var ym = (my0 + my1) / 2;
                heads.Add((mx0 - headHalf, mx0 + 2 * headHalf, ym - 2 * headHalf, ym + 2 * headHalf, mk.Id.Value));
                heads.Add((mx1 - 2 * headHalf, mx1 + headHalf, ym - 2 * headHalf, ym + 2 * headHalf, mk.Id.Value));
            }
            else
            {
                var xm = (mx0 + mx1) / 2;
                heads.Add((xm - 2 * headHalf, xm + 2 * headHalf, my0 - headHalf, my0 + 2 * headHalf, mk.Id.Value));
                heads.Add((xm - 2 * headHalf, xm + 2 * headHalf, my1 - 2 * headHalf, my1 + headHalf, mk.Id.Value));
            }
        }
        var segments = new List<(XYZ A, XYZ B, long Id)>();
        foreach (var g in new FilteredElementCollector(ctx.Doc, v.Id).OfClass(typeof(Grid)).Cast<Grid>())
            foreach (var gc in g.GetCurvesInView(DatumExtentType.ViewSpecific, v)) segments.Add((gc.GetEndPoint(0), gc.GetEndPoint(1), g.Id.Value));
        segments.AddRange(MraLeaders(ctx.Doc, v));
        var textBoxes = new List<(XYZ C, double W, double H, XYZ Dir, long Id)>();
        foreach (var d in new FilteredElementCollector(ctx.Doc, v.Id).OfClass(typeof(Dimension)).Cast<Dimension>())
        {
            if (d is SpotDimension || d.Curve is not Line dl) continue;
            var dir = dl.Direction.Normalize();
            var h = TypeTextSizeFt(d, ctx.Doc) * scale;
            var segs = d.NumberOfSegments > 0 ? d.Segments.Cast<DimensionSegment>().Select(x => (x.Origin, x.Value ?? 0, x.ValueString ?? "", (XYZ?)x.TextPosition)).ToList()
                                              : new List<(XYZ, double, string, XYZ?)> { (d.Origin, d.Value ?? 0, d.ValueString ?? "", d.TextPosition) };
            foreach (var (o, len, txt, tp) in segs)
            {
                segments.Add((o - dir * (len / 2), o + dir * (len / 2), d.Id.Value));
                var w = Math.Max(1, txt.Length) * 0.62 * h * TypeWidthFactor(d, ctx.Doc);
                // the value may sit on either side of its text position (drag point): the box covers both (2.2 x height);
                // B2.2 run 11: the leader of tag 3 crossed a '50' the centred box missed
                textBoxes.Add((tp ?? o, w, h * 2.2, dir, d.Id.Value));
            }
        }        return ctx.Tx("place tag clear", () =>
        {
            var tried = new JsonArray();
            foreach (var o in cands)
            {
                var head = c + v.RightDirection * Units.FromMm((Json.Dbl(o, "right", false) ?? 0) * scale) + v.UpDirection * Units.FromMm((Json.Dbl(o, "up", false) ?? 0) * scale);
                tag.TagHeadPosition = head;
                ctx.Doc.Regenerate();
                // the box of a tag with a leader spans the leader up to its attachment on the element (B2.2 run 7: the
                // attachment is not the element's centre — e.g. the top end of a vertical bar); measure it, then the head alone
                var full = tag.get_BoundingBox(v);
                var hadLeader = tag.HasLeader;
                if (hadLeader) tag.HasLeader = false;
                ctx.Doc.Regenerate();
                var mine = tag.get_BoundingBox(v);
                if (hadLeader) { tag.HasLeader = true; ctx.Doc.Regenerate(); }
                var hits = new List<long>();
                if (mine != null)
                {
                    hits.AddRange(compact.Where(x => x.get_BoundingBox(v) is { } ob && Overlap(mine, ob, v, pad)).Select(x => x.Id.Value));
                    var (bx0, bx1, by0, by1) = Box2(mine, v, pad);
                    foreach (var (a, b, id) in segments)
                        if (SegmentHitsBox(a, b, v, bx0, bx1, by0, by1)) hits.Add(id);
                    foreach (var hd in heads)
                        if (hd.X0 < bx1 && bx0 < hd.X1 && hd.Y0 < by1 && by0 < hd.Y1) hits.Add(hd.Id);
                    foreach (var (c0, w, h, dir, id) in textBoxes)
                    {
                        var perp = v.ViewDirection.CrossProduct(dir).Normalize();
                        var corners = new[] { c0 + dir * (w / 2) + perp * (h / 2), c0 - dir * (w / 2) + perp * (h / 2), c0 - dir * (w / 2) - perp * (h / 2), c0 + dir * (w / 2) - perp * (h / 2) };
                        var xs = corners.Select(q => q.DotProduct(v.RightDirection)).ToList(); var ys = corners.Select(q => q.DotProduct(v.UpDirection)).ToList();
                        if (xs.Min() < bx1 && bx0 < xs.Max() && ys.Min() < by1 && by0 < ys.Max()) hits.Add(id);
                    }
                    // the leader (head -> tagged element) may cross axis lines but must not run through values or other annotations
                    if (hadLeader && full != null)
                    {
                        // a straight leader ends at the corner of the full box outside the head box and starts at the head
                        // corner nearest to it (the end of the tag's shelf)
                        var (fx0, fx1, fy0, fy1) = Box2(full, v, 0);
                        var (hx0, hx1, hy0, hy1) = Box2(mine, v, 0);
                        var eps = Units.FromMm(0.05);
                        var ex = fx0 < hx0 - eps ? fx0 : fx1 > hx1 + eps ? fx1 : (hx0 + hx1) / 2;
                        var ey = fy0 < hy0 - eps ? fy0 : fy1 > hy1 + eps ? fy1 : (hy0 + hy1) / 2;
                        var sx = Math.Abs(ex - hx0) < Math.Abs(ex - hx1) ? hx0 : hx1;
                        var sy = Math.Abs(ey - hy0) < Math.Abs(ey - hy1) ? hy0 : hy1;
                        var target = v.RightDirection * ex + v.UpDirection * ey;
                        var start = v.RightDirection * sx + v.UpDirection * sy;
                        foreach (var (c0, w, h, dir, id) in textBoxes)
                        {
                            var perp = v.ViewDirection.CrossProduct(dir).Normalize();
                            var cs = new[] { c0 + dir * (w / 2) + perp * (h / 2), c0 - dir * (w / 2) - perp * (h / 2) };
                            var xs = cs.Select(q => q.DotProduct(v.RightDirection)).ToList(); var ys = cs.Select(q => q.DotProduct(v.UpDirection)).ToList();
                            if (SegmentHitsBox(start, target, v, xs.Min(), xs.Max(), ys.Min(), ys.Max())) hits.Add(id);
                        }
                        foreach (var x in compact)
                            if (x.get_BoundingBox(v) is { } ob)
                            {
                                var (ox0, ox1, oy0, oy1) = Box2(ob, v, 0);
                                if (SegmentHitsBox(start, target, v, ox0, ox1, oy0, oy1)) hits.Add(x.Id.Value);
                            }
                        foreach (var hd in heads)
                            if (SegmentHitsBox(start, target, v, hd.X0, hd.X1, hd.Y0, hd.Y1)) hits.Add(hd.Id);
                    }
                    hits = hits.Distinct().ToList();
                }
                tried.Add(new JsonObject { ["candidate"] = o.DeepClone(), ["conflicts"] = new JsonArray(hits.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray()) });
                if (hits.Count == 0)
                    return (JsonNode)new JsonObject { ["tag_id"] = tag.Id.Value, ["head_mm"] = Units.PointJson(head), ["tried"] = tried };
            }
            throw new HostError(ErrorCodes.PostconditionFailed, "No candidate head position is clear of the other annotations; rolled back.", new JsonObject { ["tried"] = tried });
        });
    }
}
