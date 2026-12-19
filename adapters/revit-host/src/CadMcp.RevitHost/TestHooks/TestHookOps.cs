using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExternalService;
using CadMcp.Host.Core;
using static CadMcp.RevitHost.Fixtures;

namespace CadMcp.RevitHost;

/// <summary>
/// Test-only operations (STABILIZATION-01 S2, AUD-012/023), moved here unchanged from OpsTransfer, OpsKr and OpsTagParams:
///  - test.foreign_edit: changes an owned annotation/viewport in a plain transaction WITHOUT refreshing the ownership
///    digest — exactly what an engineer's manual edit or another add-in does. Honoured only when the environment variable
///    CADMCP_TEST_FOREIGN_EDIT=1 is set for this Revit process and the document is a disposable fixture.
///    STABILIZATION-01 S1 live checkpoint: the engineer's copy / delete of an element, a project parameter binding edit,
///    a FreeForm set drawn by hand and Undo / Redo (posted to Revit) — same gate, plain transactions, no host operation.
///    S5 (live check of the S2 stamps): also a mirrored copy and a linear array without association.
///    POST-STAB-FIX-01 (REAUD-007): a tag or a bar dimension drawn by hand (annotate) and a read of annotations
///    (inspect_annotations) for the live check of the cascade guard.
///  - test.tag_param_updater: suspend / resume the tag parameter updater, inject updater failures (fail_next).
///  - schedule.probe_formula_api: KR-01 research probe of the schedule formula API, always rolled back.
/// </summary>
internal static class TestHookOps
{
    public static readonly Dictionary<string, Func<OpContext, JsonNode>> Table = new(StringComparer.Ordinal)
    {
        ["test.foreign_edit"] = ForeignEdit,
        ["test.tag_param_updater"] = TestUpdater,
        ["schedule.probe_formula_api"] = ProbeFormulaApi,
    };

    private static JsonNode ForeignEdit(OpContext ctx)
    {
        if (Environment.GetEnvironmentVariable("CADMCP_TEST_FOREIGN_EDIT") != "1")
            throw new HostError(ErrorCodes.Unsupported, "test.foreign_edit is available only in a test session (CADMCP_TEST_FOREIGN_EDIT=1).");
        if (!IsFixture(ctx.Doc.PathName ?? ""))
            throw new HostError(ErrorCodes.WriteNotApproved, "test.foreign_edit runs only on disposable fixtures under the policy roots.");
        if (Json.Str(ctx.Args, "post_command", false) is { } pc) return ForeignPostCommand(ctx, pc);
        if (ctx.Args["binding"] is JsonObject be) return ForeignBindingEdit(ctx, be);
        if (ctx.Args["inspect_annotations"] is JsonArray ia) return InspectAnnotations(ctx, ia);
        var e = ctx.Doc.GetElement(Resolve.Id(Json.Long(ctx.Args, "element_id", true)!.Value))
            ?? throw new HostError(ErrorCodes.NotFound, "Element not found.");
        if (ctx.Args["annotate"] is JsonObject an) return ForeignAnnotate(ctx, e, an);
        if (e is Autodesk.Revit.DB.Structure.Rebar rb && ctx.Args["rebar"] is JsonObject re)
            return ForeignRebarEdit(ctx, rb, re);
        if (ctx.Args["param"] is JsonObject pe) return ForeignParamEdit(ctx, e, pe);
        if (ctx.Args["create_rebar"] is JsonObject cr) return ForeignCreateRebar(ctx, e, cr);
        if (ctx.Args["create_freeform"] is JsonObject ff) return ForeignCreateFreeForm(ctx, e, ff);
        if (ctx.Args["copy_offset_mm"] is JsonObject co) return ForeignCopy(ctx, e, co);
        if (ctx.Args["mirror"] is JsonObject mi) return ForeignMirror(ctx, e, mi);
        if (ctx.Args["array"] is JsonObject ar) return ForeignArray(ctx, e, ar);
        if ((bool?)ctx.Args["delete"] == true) return ForeignDelete(ctx, e);
        var off =Json.Obj(ctx.Args, "offset_mm", true);
        var d = new XYZ(Units.FromMm(Json.Dbl(off, "x", false) ?? 0), Units.FromMm(Json.Dbl(off, "y", false) ?? 0), Units.FromMm(Json.Dbl(off, "z", false) ?? 0));
        string kind;
        using (var t = new Transaction(ctx.Doc, "test: foreign edit (no digest refresh)"))
        {
            if (t.Start() != TransactionStatus.Started) throw new HostError(ErrorCodes.TransactionNotCommitted, "Could not start.");
            switch (e)
            {
                case IndependentTag tag:
                    tag.TagHeadPosition = tag.TagHeadPosition + d; kind = "tag_head"; break;
                case Viewport vp:
                    vp.SetBoxCenter(vp.GetBoxCenter() + d); kind = "viewport_centre"; break;
                case Dimension dim when dim.NumberOfSegments > 0:
                    var seg = dim.Segments.Cast<DimensionSegment>().FirstOrDefault(s => s.IsTextPositionAdjustable())
                        ?? throw new HostError(ErrorCodes.Unsupported, "No adjustable segment text.");
                    seg.TextPosition = seg.TextPosition + d; kind = "dimension_segment_text"; break;
                case Dimension dim1 when dim1.IsTextPositionAdjustable():
                    dim1.TextPosition = dim1.TextPosition + d; kind = "dimension_text"; break;
                default:
                    throw new HostError(ErrorCodes.Unsupported, $"Foreign edit of {e.GetType().Name} is not simulated.");
            }
            var cs = t.Commit(); ctx.NoteRawTransaction(t.GetName(), cs);
            if (cs != TransactionStatus.Committed) throw new HostError(ErrorCodes.TransactionNotCommitted, "Not committed.");
        }
        var st = Ownership.Read(e);
        return new JsonObject { ["element_id"] = e.Id.Value, ["kind"] = kind, ["digest_matches_after"] = (bool?)st?["digest_matches"] };
    }

    /// <summary>
    /// KR-06 tag parameters: an engineer's manual edit of a rebar set in a plain transaction (no host operation, no digest
    /// refresh), exactly as in the Revit UI (dynamic updaters run): quantity of a fixed-number set; layout rule
    /// (fixed_number / maximum_spacing / number_with_spacing / single); exclusion or inclusion of one bar position; first /
    /// last bar switches; bar type (diameter); rebar shape (segments appear / disappear); a shape parameter (geometry).
    /// </summary>
    private static JsonNode ForeignRebarEdit(OpContext ctx, Autodesk.Revit.DB.Structure.Rebar rb, JsonObject re)
    {
        var kinds = new List<string>();
        using (var t = new Transaction(ctx.Doc, "test: foreign rebar edit (no digest refresh)"))
        {
            if (t.Start() != TransactionStatus.Started) throw new HostError(ErrorCodes.TransactionNotCommitted, "Could not start.");
            var acc = rb.IsRebarShapeDriven() ? rb.GetShapeDrivenAccessor() : null;
            if (Json.Long(re, "quantity", false) is { } q)
            {
                if (acc == null || rb.LayoutRule != Autodesk.Revit.DB.Structure.RebarLayoutRule.FixedNumber)
                    throw new HostError(ErrorCodes.Unsupported, $"Quantity edit needs a shape-driven fixed-number layout (is {rb.LayoutRule}).");
                acc.SetLayoutAsFixedNumber((int)q, acc.ArrayLength, acc.BarsOnNormalSide, rb.IncludeFirstBar, rb.IncludeLastBar);
                kinds.Add("rebar_quantity");
            }
            if (re["layout"] is JsonObject lo)
            {
                if (acc == null) throw new HostError(ErrorCodes.Unsupported, "Rebar is not shape-driven.");
                var rule = Json.Str(lo, "rule", true)!;
                var arrayLen = Json.Dbl(lo, "array_mm", false) is { } am ? Units.FromMm(am) : acc.ArrayLength;
                var n = (int)(Json.Long(lo, "count", false) ?? 2);
                var sp = Json.Dbl(lo, "spacing_mm", false) is { } sm ? Units.FromMm(sm) : 0;
                switch (rule)
                {
                    case "fixed_number": acc.SetLayoutAsFixedNumber(n, arrayLen, acc.BarsOnNormalSide, true, true); break;
                    case "maximum_spacing": acc.SetLayoutAsMaximumSpacing(sp, arrayLen, acc.BarsOnNormalSide, true, true); break;
                    case "number_with_spacing": acc.SetLayoutAsNumberWithSpacing(n, sp, acc.BarsOnNormalSide, true, true); break;
                    case "single": acc.SetLayoutAsSingle(); break;
                    default: throw new HostError(ErrorCodes.BadRequest, "layout.rule: fixed_number | maximum_spacing | number_with_spacing | single.");
                }
                kinds.Add("rebar_layout_" + rule);
            }
            if (Json.Long(re, "exclude_bar", false) is { } xb) { rb.SetBarIncluded(false, (int)xb); kinds.Add("rebar_exclude_bar"); }
            if (Json.Long(re, "include_bar", false) is { } ib) { rb.SetBarIncluded(true, (int)ib); kinds.Add("rebar_include_bar"); }
            if ((bool?)re["include_first"] is { } inf) { rb.IncludeFirstBar = inf; kinds.Add("rebar_include_first"); }
            if ((bool?)re["include_last"] is { } inl) { rb.IncludeLastBar = inl; kinds.Add("rebar_include_last"); }
            if (Json.Str(re, "bar_type", false) is { } btName)
            {
                var bt = new FilteredElementCollector(ctx.Doc).OfClass(typeof(Autodesk.Revit.DB.Structure.RebarBarType))
                    .FirstOrDefault(x => x.Name == btName) ?? throw new HostError(ErrorCodes.NotFound, $"Bar type '{btName}' not found.");
                rb.ChangeTypeId(bt.Id);
                kinds.Add("rebar_bar_type");
            }
            if (Json.Str(re, "shape", false) is { } shapeName)
            {
                var shape = new FilteredElementCollector(ctx.Doc).OfClass(typeof(Autodesk.Revit.DB.Structure.RebarShape))
                    .FirstOrDefault(x => x.Name == shapeName) ?? throw new HostError(ErrorCodes.NotFound, $"Rebar shape '{shapeName}' not found.");
                var sp2 = rb.get_Parameter(BuiltInParameter.REBAR_SHAPE) ?? throw new HostError(ErrorCodes.Unsupported, "No Shape parameter.");
                if (sp2.IsReadOnly || !sp2.Set(shape.Id)) throw new HostError(ErrorCodes.RevitApiError, $"Revit refused shape '{shapeName}'.");
                kinds.Add("rebar_shape");
            }
            if (re["shape_param"] is JsonObject spp)
            {
                var name = Json.Str(spp, "name", true)!;
                var ps = rb.GetParameters(name);
                if (ps.Count != 1) throw new HostError(ErrorCodes.Ambiguous, $"{ps.Count} parameters '{name}' on the rebar.");
                if (!ps[0].Set(Units.FromMm(Json.Dbl(spp, "mm", true)!.Value))) throw new HostError(ErrorCodes.RevitApiError, $"Revit refused {name}.");
                kinds.Add("rebar_shape_param");
            }
            if (kinds.Count == 0) throw new HostError(ErrorCodes.BadRequest, "rebar edit: nothing to do.");
            var cs = t.Commit(); ctx.NoteRawTransaction(t.GetName(), cs);
            if (cs != TransactionStatus.Committed) throw new HostError(ErrorCodes.TransactionNotCommitted, "Not committed.");
        }
        var st = Ownership.Read(rb);
        return new JsonObject
        {
            ["element_id"] = rb.Id.Value, ["kind"] = string.Join("+", kinds), ["digest_matches_after"] = (bool?)st?["digest_matches"],
            ["quantity"] = rb.Quantity, ["positions"] = rb.NumberOfBarPositions, ["layout_rule"] = rb.LayoutRule.ToString(),
            ["bar_type"] = ctx.Doc.GetElement(rb.GetTypeId())?.Name, ["shape"] = ctx.Doc.GetElement(rb.GetShapeId())?.Name,
            ["updater"] = TagParamUpdater.Stats(ctx.Doc),
        };
    }

    /// <summary>KR-06: the engineer types a value into a parameter (derived parameter override, or a parameter of another
    /// category bound to the same GUID) in a plain transaction.</summary>
    private static JsonNode ForeignParamEdit(OpContext ctx, Element e, JsonObject pe)
    {
        var name = Json.Str(pe, "name", true)!;
        var ps = e.GetParameters(name);
        if (ps.Count != 1) throw new HostError(ErrorCodes.Ambiguous, $"{ps.Count} parameters '{name}' on element {e.Id.Value}.");
        var p = ps[0];
        using (var t = new Transaction(ctx.Doc, "test: foreign parameter edit (no digest refresh)"))
        {
            if (t.Start() != TransactionStatus.Started) throw new HostError(ErrorCodes.TransactionNotCommitted, "Could not start.");
            var ok = Json.Dbl(pe, "mm", false) is { } mm ? p.Set(Units.FromMm(mm))
                : Json.Dbl(pe, "number", false) is { } num ? (p.StorageType == StorageType.Integer ? p.Set((int)num) : p.Set(num))
                : p.Set(Json.Str(pe, "text", false) ?? "");
            if (!ok) throw new HostError(ErrorCodes.RevitApiError, $"Revit refused the value of '{name}'.");
            var cs = t.Commit(); ctx.NoteRawTransaction(t.GetName(), cs);
            if (cs != TransactionStatus.Committed) throw new HostError(ErrorCodes.TransactionNotCommitted, "Not committed.");
        }
        var st = Ownership.Read(e);
        return new JsonObject
        {
            ["element_id"] = e.Id.Value, ["kind"] = "parameter", ["parameter"] = name, ["value"] = Params.Read(p),
            ["digest_matches_after"] = (bool?)st?["digest_matches"], ["updater"] = TagParamUpdater.Stats(ctx.Doc),
        };
    }

    /// <summary>KR-06: a rebar set drawn by the engineer (not host-owned) in a plain transaction, hosted by the element.</summary>
    private static JsonNode ForeignCreateRebar(OpContext ctx, Element host, JsonObject cr)
    {
        var btName = Json.Str(cr, "bar_type", true);
        var bt = new FilteredElementCollector(ctx.Doc).OfClass(typeof(Autodesk.Revit.DB.Structure.RebarBarType)).Cast<Autodesk.Revit.DB.Structure.RebarBarType>()
            .FirstOrDefault(x => x.Name == btName) ?? throw new HostError(ErrorCodes.NotFound, "Bar type not found.");
        var a = Units.Point(Json.Obj(cr, "start", true));
        var b = Units.Point(Json.Obj(cr, "end", true));
        var dirO = Json.Obj(cr, "array_direction", true);
        var dir = new XYZ(Json.Dbl(dirO, "x", true)!.Value, Json.Dbl(dirO, "y", true)!.Value, Json.Dbl(dirO, "z", false) ?? 0).Normalize();
        var n = (int)(Json.Long(cr, "count", false) ?? 3);
        var sp = Units.FromMm(Json.Dbl(cr, "spacing_mm", false) ?? 200);
        Autodesk.Revit.DB.Structure.Rebar rebar;
        using (var t = new Transaction(ctx.Doc, "test: foreign rebar creation (not host-owned)"))
        {
            if (t.Start() != TransactionStatus.Started) throw new HostError(ErrorCodes.TransactionNotCommitted, "Could not start.");
            using var terms = new Autodesk.Revit.DB.Structure.BarTerminationsData(ctx.Doc);
            rebar = Autodesk.Revit.DB.Structure.Rebar.CreateFromCurves(ctx.Doc, Autodesk.Revit.DB.Structure.RebarStyle.Standard, bt, host, dir,
                new List<Curve> { Line.CreateBound(a, b) }, terms, true, true) ?? throw new HostError(ErrorCodes.RevitApiError, "CreateFromCurves returned null.");
            rebar.GetShapeDrivenAccessor().SetLayoutAsFixedNumber(n, sp * (n - 1), true, true, true);
            var cs = t.Commit(); ctx.NoteRawTransaction(t.GetName(), cs);
            if (cs != TransactionStatus.Committed) throw new HostError(ErrorCodes.TransactionNotCommitted, "Not committed.");
        }
        return new JsonObject { ["rebar_id"] = rebar.Id.Value, ["kind"] = "foreign_rebar", ["owned"] = Ownership.Read(rebar) != null, ["updater"] = TagParamUpdater.Stats(ctx.Doc) };
    }

    private static Transaction Raw(OpContext ctx, string name)
    {
        var t = new Transaction(ctx.Doc, name);
        if (t.Start() != TransactionStatus.Started) { t.Dispose(); throw new HostError(ErrorCodes.TransactionNotCommitted, "Could not start."); }
        return t;
    }

    private static void Commit(OpContext ctx, Transaction t)
    {
        var cs = t.Commit(); ctx.NoteRawTransaction(t.GetName(), cs);
        if (cs != TransactionStatus.Committed) throw new HostError(ErrorCodes.TransactionNotCommitted, "Not committed.");
    }

    private static JsonArray Ids(IEnumerable<ElementId> ids) => new(ids.Select(i => (JsonNode)JsonValue.Create(i.Value)!).ToArray());

    /// <summary>The engineer copies an element (Ctrl+C / Ctrl+V or Copy): Extensible Storage entities travel with the copy.</summary>
    private static JsonNode ForeignCopy(OpContext ctx, Element e, JsonObject off)
    {
        var d = new XYZ(Units.FromMm(Json.Dbl(off, "x", false) ?? 0), Units.FromMm(Json.Dbl(off, "y", false) ?? 0), Units.FromMm(Json.Dbl(off, "z", false) ?? 0));
        ICollection<ElementId> made;
        using (var t = Raw(ctx, "test: engineer copies an element"))
        {
            made = ElementTransformUtils.CopyElement(ctx.Doc, e.Id, d);
            Commit(ctx, t);
        }
        return Copies(ctx, e, "copy", made);
    }

    /// <summary>The engineer mirrors an element with "Copy" ticked (STABILIZATION-01 S5, live check of the S2 stamps): a
    /// plane through <c>origin_mm</c> with the given normal; Extensible Storage entities travel with the mirrored copy.</summary>
    private static JsonNode ForeignMirror(OpContext ctx, Element e, JsonObject mi)
    {
        var origin = Units.Point(Json.Obj(mi, "origin_mm", true));
        var nO = Json.Obj(mi, "normal", true);
        var normal = new XYZ(Json.Dbl(nO, "x", true)!.Value, Json.Dbl(nO, "y", true)!.Value, Json.Dbl(nO, "z", false) ?? 0);
        if (normal.IsZeroLength()) throw new HostError(ErrorCodes.BadRequest, "mirror.normal must not be zero.");
        ICollection<ElementId> made;
        using (var t = Raw(ctx, "test: engineer mirrors an element (copy)"))
        {
            made = ElementTransformUtils.MirrorElements(ctx.Doc, new List<ElementId> { e.Id },
                Plane.CreateByNormalAndOrigin(normal.Normalize(), origin), true);
            Commit(ctx, t);
        }
        return Copies(ctx, e, "mirror", made);
    }

    /// <summary>The engineer makes a linear array of an element without "Group and Associate" (STABILIZATION-01 S5, live
    /// check of the S2 stamps): <c>count</c> members including the original, <c>step_mm</c> between neighbours, in the
    /// active view. Revit returns the ids of all array members, the original included; the original is not a copy and is
    /// left out of <c>copies</c> (S5 live run: the first "copy" was the source set itself).</summary>
    private static JsonNode ForeignArray(OpContext ctx, Element e, JsonObject ar)
    {
        var n = (int)(Json.Long(ar, "count", true) ?? 0);
        if (n is < 2 or > 10) throw new HostError(ErrorCodes.BadRequest, "array.count must be 2..10.");
        var step = Json.Obj(ar, "step_mm", true);
        var d = new XYZ(Units.FromMm(Json.Dbl(step, "x", false) ?? 0), Units.FromMm(Json.Dbl(step, "y", false) ?? 0), Units.FromMm(Json.Dbl(step, "z", false) ?? 0));
        var view = ctx.Doc.ActiveView ?? throw new HostError(ErrorCodes.Unsupported, "No active view for the array.");
        ICollection<ElementId> made;
        using (var t = Raw(ctx, "test: engineer arrays an element (no association)"))
        {
            made = LinearArray.ArrayElementWithoutAssociation(ctx.Doc, view, e.Id, n, d, ArrayAnchorMember.Second);
            Commit(ctx, t);
        }
        return Copies(ctx, e, "array", made.Where(i => i != e.Id).ToList());
    }

    private static JsonObject Copies(OpContext ctx, Element e, string kind, ICollection<ElementId> made)
    {
        var copies = new JsonArray(made.Select(i => ctx.Doc.GetElement(i)).Where(x => x != null).Select(x => (JsonNode)new JsonObject
        {
            ["element_id"] = x!.Id.Value, ["class"] = x.GetType().Name, ["ownership"] = Ownership.Read(x)?.DeepClone(),
        }).ToArray());
        return new JsonObject { ["element_id"] = e.Id.Value, ["kind"] = kind, ["copies"] = copies, ["updater"] = TagParamUpdater.Stats(ctx.Doc) };
    }

    /// <summary>
    /// POST-STAB-FIX-01 (REAUD-007): the engineer annotates an element by hand — plain transaction, no host stamp:
    ///  - "tag": an IndependentTag of the element, or of one bar of a rebar set (<c>subelement</c> index); the tag type is
    ///    the category default, or <c>tag_category</c> + <c>tag_type</c> {family, type};
    ///  - "dimension_bars": a dimension through bar references of a rebar set along its distribution path — "all" bars,
    ///    "first_last" or "last_two" (<c>refs</c>). The references come from a temporary multi-rebar annotation that is
    ///    deleted again in the same transaction, as the host's own dimension code takes them (documented Dimension.References).
    /// </summary>
    private static JsonNode ForeignAnnotate(OpContext ctx, Element e, JsonObject an)
    {
        var kind = Json.Str(an, "kind", true)!;
        var view = ctx.Doc.GetElement(Resolve.Id(Json.Long(an, "view_id", true)!.Value)) as View
            ?? throw new HostError(ErrorCodes.NotFound, "annotate.view_id is not a view.");
        Element made;
        using (var t = Raw(ctx, "test: engineer annotates by hand (not host-owned)"))
        {
            made = kind switch
            {
                "tag" => HandTag(ctx, view, e, an),
                "dimension_bars" => HandBarDimension(ctx, view, e, an),
                _ => throw new HostError(ErrorCodes.BadRequest, "annotate.kind: tag | dimension_bars."),
            };
            Commit(ctx, t);
        }
        return new JsonObject { ["element_id"] = e.Id.Value, ["kind"] = "annotate_" + kind, ["annotation"] = DescribeAnnotation(made) };
    }

    private static Element HandTag(OpContext ctx, View v, Element e, JsonObject an)
    {
        var r = new Reference(e);
        if (Json.Long(an, "subelement", false) is { } k)
        {
            var subs = e.GetSubelements();
            if (k < 0 || k >= subs.Count) throw new HostError(ErrorCodes.BadRequest, $"annotate.subelement must be 0..{subs.Count - 1}.");
            r = subs[(int)k].GetReference();
        }
        var bb = e.get_BoundingBox(v) ?? e.get_BoundingBox(null) ?? throw new HostError(ErrorCodes.NotFound, "The element has no bounding box.");
        var head = (bb.Min + bb.Max) / 2 + v.RightDirection * Units.FromMm(Json.Dbl(an, "head_right_mm", false) ?? 400)
                   + v.UpDirection * Units.FromMm(Json.Dbl(an, "head_up_mm", false) ?? 400);
        if (an["tag_type"] is JsonObject tt)
        {
            var sym = Resolve.FamilySymbol(ctx.Doc, Resolve.Category(Json.Str(an, "tag_category", true)), tt);
            if (!sym.IsActive) sym.Activate();
            return IndependentTag.Create(ctx.Doc, sym.Id, v.Id, r, true, TagOrientation.Horizontal, head)
                ?? throw new HostError(ErrorCodes.RevitApiError, "IndependentTag.Create returned null.");
        }
        return IndependentTag.Create(ctx.Doc, v.Id, r, true, TagMode.TM_ADDBY_CATEGORY, TagOrientation.Horizontal, head)
            ?? throw new HostError(ErrorCodes.RevitApiError, "IndependentTag.Create returned null.");
    }

    private static Element HandBarDimension(OpContext ctx, View v, Element e, JsonObject an)
    {
        if (e is not Autodesk.Revit.DB.Structure.Rebar rebar || !rebar.IsRebarShapeDriven())
            throw new HostError(ErrorCodes.BadRequest, "dimension_bars needs a shape-driven rebar set.");
        var types = new FilteredElementCollector(ctx.Doc).OfClass(typeof(MultiReferenceAnnotationType)).Cast<MultiReferenceAnnotationType>();
        var mraType = (Json.Str(an, "mra_type", false) is { } mn ? types.FirstOrDefault(x => x.Name == mn) : types.FirstOrDefault())
            ?? throw new HostError(ErrorCodes.NotFound, "No multi-reference annotation type in the document.");
        var path = rebar.GetShapeDrivenAccessor().GetDistributionPath();
        var dir = path.Direction.Normalize();
        if (Math.Abs(dir.DotProduct(v.ViewDirection)) > 1e-6) throw new HostError(ErrorCodes.BadRequest, "The bars are not distributed in the plane of this view.");
        var p = v.ViewDirection.CrossProduct(dir).Normalize();
        var bb = rebar.get_BoundingBox(v) ?? rebar.get_BoundingBox(null) ?? throw new HostError(ErrorCodes.NotFound, "The rebar set has no bounding box.");
        var c = (bb.Min + bb.Max) / 2;
        var half = (bb.Max - bb.Min) / 2;
        var hp = Math.Abs(p.X) * half.X + Math.Abs(p.Y) * half.Y + Math.Abs(p.Z) * half.Z;
        var off = Units.FromMm(Json.Dbl(an, "offset_mm", false) ?? 600);
        var o = new MultiReferenceAnnotationOptions(mraType)
        {
            DimensionLineOrigin = c - p * (hp + off),
            DimensionLineDirection = dir,
            DimensionPlaneNormal = v.ViewDirection,
            TagHeadPosition = c - p * (hp + off) - p * Units.FromMm(300),
        };
        o.SetElementsToDimension(new List<ElementId> { rebar.Id });
        var mra = MultiReferenceAnnotation.Create(ctx.Doc, v.Id, o) ?? throw new HostError(ErrorCodes.RevitApiError, "MultiReferenceAnnotation.Create returned null.");
        var md = ctx.Doc.GetElement(mra.DimensionId) as Dimension ?? throw new HostError(ErrorCodes.NotFound, "The temporary annotation has no dimension.");
        var refs = md.References.Cast<Reference>().ToList();
        if (refs.Count < 2) throw new HostError(ErrorCodes.NotFound, "Fewer than two bar references.");
        var pick = Json.Str(an, "refs", false) ?? "all";
        var chosen = pick switch
        {
            "all" => refs,
            "first_last" => new List<Reference> { refs[0], refs[^1] },
            "last_two" => new List<Reference> { refs[^2], refs[^1] },
            _ => throw new HostError(ErrorCodes.BadRequest, "annotate.refs: all | first_last | last_two."),
        };
        var ra = new ReferenceArray();
        foreach (var r in chosen) ra.Append(r);
        var basePt = c - p * (hp + off + Units.FromMm(400));
        var dim = ctx.Doc.Create.NewDimension(v, Line.CreateBound(basePt - dir * 10, basePt + dir * 10), ra)
            ?? throw new HostError(ErrorCodes.RevitApiError, "NewDimension returned null.");
        ctx.Doc.Delete(mra.Id);   // the temporary annotation only lent its bar references
        ctx.Doc.Regenerate();
        return dim;
    }

    /// <summary>REAUD-007: what an annotation shows now (no transaction): class, owner view, ownership, dimension segments and
    /// values, tag text and tagged references. Missing ids are reported as such.</summary>
    private static JsonNode InspectAnnotations(OpContext ctx, JsonArray ids)
    {
        var arr = new JsonArray();
        foreach (var n in ids)
        {
            var id = n!.GetValue<long>();
            var a = ctx.Doc.GetElement(Resolve.Id(id));
            arr.Add(a == null ? new JsonObject { ["id"] = id, ["exists"] = false } : DescribeAnnotation(a));
        }
        return new JsonObject { ["kind"] = "inspect_annotations", ["annotations"] = arr };
    }

    private static JsonObject DescribeAnnotation(Element a)
    {
        var o = new JsonObject
        {
            ["id"] = a.Id.Value, ["exists"] = true, ["class"] = a.GetType().Name, ["category"] = a.Category?.Name,
            ["owner_view_id"] = a.OwnerViewId.Value, ["ownership"] = Ownership.Read(a)?.DeepClone(),
        };
        switch (a)
        {
            case Dimension d:
                o["segments"] = d.NumberOfSegments;
                o["references"] = d.References.Size;
                o["reference_element_ids"] = Ids(d.References.Cast<Reference>().Select(r => r.ElementId).Distinct());
                o["values_mm"] = d.NumberOfSegments == 0
                    ? new JsonArray(JsonValue.Create(Units.ToMm(d.Value ?? 0)))
                    : new JsonArray(d.Segments.Cast<DimensionSegment>().Select(s => (JsonNode)JsonValue.Create(Units.ToMm(s.Value ?? 0))!).ToArray());
                break;
            case IndependentTag tg:
                o["text"] = tg.TagText;
                o["tagged_element_ids"] = Ids(tg.GetTaggedLocalElementIds());
                o["tagged_references"] = tg.GetTaggedReferences().Count;
                o["head_mm"] = Units.PointJson(tg.TagHeadPosition);
                break;
            case TextNote tn:
                o["text"] = tn.Text;
                break;
        }
        return o;
    }

    /// <summary>The engineer deletes an element.</summary>
    private static JsonNode ForeignDelete(OpContext ctx, Element e)
    {
        var id = e.Id.Value;
        ICollection<ElementId> gone;
        using (var t = Raw(ctx, "test: engineer deletes an element"))
        {
            gone = ctx.Doc.Delete(e.Id);
            Commit(ctx, t);
        }
        return new JsonObject { ["element_id"] = id, ["kind"] = "delete", ["deleted"] = Ids(gone), ["updater"] = TagParamUpdater.Stats(ctx.Doc) };
    }

    /// <summary>The engineer edits a parameter binding in Project Parameters: removes it, or adds / removes a category.</summary>
    private static JsonNode ForeignBindingEdit(OpContext ctx, JsonObject be)
    {
        if (!Guid.TryParse(Json.Str(be, "guid", true), out var g)) throw new HostError(ErrorCodes.BadRequest, "binding.guid must be a GUID.");
        var action = Json.Str(be, "action", true)!;
        var bound = TagParamOps.BindingsByGuid(ctx.Doc, out _);
        if (!bound.TryGetValue(g, out var x)) throw new HostError(ErrorCodes.NotFound, $"No binding for GUID {g}.");
        var before = x.Binding.Categories.Size;
        using (var t = Raw(ctx, "test: engineer edits a parameter binding"))
        {
            bool ok;
            if (action == "remove") ok = ctx.Doc.ParameterBindings.Remove(x.Def);
            else if (action is "add_category" or "remove_category")
            {
                var cn = Json.Str(be, "category", true)!;
                if (!Enum.TryParse<BuiltInCategory>(cn, out var bic)) throw new HostError(ErrorCodes.BadRequest, $"Unknown category '{cn}'.");
                var cat = Category.GetCategory(ctx.Doc, bic) ?? throw new HostError(ErrorCodes.NotFound, $"Category {cn} not found.");
                var cs = new CategorySet();
                foreach (Category c in x.Binding.Categories) if (action == "add_category" || c.Id != cat.Id) cs.Insert(c);
                if (action == "add_category") cs.Insert(cat);
                ElementBinding nb = x.Binding is TypeBinding ? new TypeBinding(cs) : new InstanceBinding(cs);
                ok = ctx.Doc.ParameterBindings.ReInsert(x.Def, nb, x.Def.GetGroupTypeId());
            }
            else throw new HostError(ErrorCodes.BadRequest, "binding.action: remove | add_category | remove_category.");
            if (!ok) throw new HostError(ErrorCodes.RevitApiError, $"Revit refused the binding edit '{action}'.");
            Commit(ctx, t);
        }
        var after = TagParamOps.BindingsByGuid(ctx.Doc, out _).TryGetValue(g, out var y) ? y.Binding.Categories.Size : (int?)null;
        return new JsonObject { ["guid"] = g.ToString(), ["kind"] = "binding_" + action, ["categories_before"] = before, ["categories_after"] = after,
            ["updater"] = TagParamUpdater.Stats(ctx.Doc) };
    }

    /// <summary>A FreeForm rebar set drawn by the engineer: one straight bar per item, lengths may differ (varying length).</summary>
    private static JsonNode ForeignCreateFreeForm(OpContext ctx, Element host, JsonObject ff)
    {
        var btName = Json.Str(ff, "bar_type", true);
        var bt = new FilteredElementCollector(ctx.Doc).OfClass(typeof(Autodesk.Revit.DB.Structure.RebarBarType)).Cast<Autodesk.Revit.DB.Structure.RebarBarType>()
            .FirstOrDefault(x => x.Name == btName) ?? throw new HostError(ErrorCodes.NotFound, "Bar type not found.");
        var bars = ff["bars"] as JsonArray ?? throw new HostError(ErrorCodes.BadRequest, "create_freeform.bars (array) is required.");
        var curves = bars.Select(b => (IList<Curve>)new List<Curve>
        {
            Line.CreateBound(Units.Point(Json.Obj((JsonObject)b!, "start", true)), Units.Point(Json.Obj((JsonObject)b!, "end", true))),
        }).ToList();
        Autodesk.Revit.DB.Structure.Rebar rebar;
        using (var t = Raw(ctx, "test: engineer draws a FreeForm rebar set (not host-owned)"))
        {
            var r = Autodesk.Revit.DB.Structure.Rebar.CreateFreeForm(ctx.Doc, bt, host, curves, Autodesk.Revit.DB.Structure.RebarStyle.Standard);
            rebar = r.Rebar ?? throw new HostError(ErrorCodes.RevitApiError, $"CreateFreeForm failed: {r.Error}.");
            Commit(ctx, t);
        }
        return new JsonObject
        {
            ["rebar_id"] = rebar.Id.Value, ["kind"] = "foreign_freeform", ["shape_driven"] = rebar.IsRebarShapeDriven(), ["quantity"] = rebar.Quantity,
            ["owned"] = Ownership.Read(rebar) != null, ["updater"] = TagParamUpdater.Stats(ctx.Doc),
        };
    }

    /// <summary>Undo / Redo as the engineer presses them: posted to Revit, executed after the host returns control (read
    /// the state with the next call). Revit does not run dynamic updaters on Undo / Redo.</summary>
    private static JsonNode ForeignPostCommand(OpContext ctx, string pc)
    {
        var cmd = pc switch
        {
            "undo" => Autodesk.Revit.UI.PostableCommand.Undo,
            "redo" => Autodesk.Revit.UI.PostableCommand.Redo,
            _ => throw new HostError(ErrorCodes.BadRequest, "post_command: undo | redo."),
        };
        var id = Autodesk.Revit.UI.RevitCommandId.LookupPostableCommandId(cmd);
        if (id == null || !ctx.App.CanPostCommand(id)) throw new HostError(ErrorCodes.Unsupported, $"Revit cannot post '{pc}' now.");
        ctx.App.PostCommand(id);
        return new JsonObject { ["kind"] = "post_command", ["command"] = pc, ["note"] = "executed by Revit after this call returns" };
    }

    private static JsonNode TestUpdater(OpContext ctx)
    {
        if (Environment.GetEnvironmentVariable("CADMCP_TEST_FOREIGN_EDIT") != "1")
            throw new HostError(ErrorCodes.Unsupported, "test.tag_param_updater is available only in a test session (CADMCP_TEST_FOREIGN_EDIT=1).");
        var en = (bool?)ctx.Args["enabled"];
        var fail = (int?)ctx.Args["fail_next"];
        if (en == null && fail == null) throw new HostError(ErrorCodes.BadRequest, "enabled (bool) or fail_next (int) is required.");
        if (fail is < 0 or > 10) throw new HostError(ErrorCodes.BadRequest, "fail_next must be 0..10.");
        // AUD-023: the switches belong to this fixture document only; other open documents keep their updater
        TagParamUpdater.SetTestSwitches(ctx.Doc, en, fail);
        return TagParamUpdater.Stats(ctx.Doc);
    }

    /// <summary>
    /// What the public API lets a client do with calculated (formula) fields of a schedule, tried live on an owned copy
    /// in a transaction that is always rolled back: AddField(Formula / Percentage) by type and as a SchedulableField,
    /// the schedulable field list, the body-cell calculated-value setter and the registered servers of the built-in
    /// CustomFieldService. Nothing can persist. FormulaManager is deliberately not called (it crashed Revit 27.4, see below).
    /// </summary>
    private static JsonNode ProbeFormulaApi(OpContext ctx)
    {
        var s = Resolve.Element<ViewSchedule>(ctx.Doc, Json.Long(ctx.Args, "schedule_id", true), "Schedule");
        ctx.RequireModifiable(s, "Schedule");
        var expr = Json.Str(ctx.Args, "expression", false) ?? "1 + 1";
        var res = new JsonObject { ["schedule_id"] = s.Id.Value, ["revit_build"] = ctx.App.Application.VersionBuild };
        var def = s.Definition;
        res["schedulable_field_types"] = new JsonObject(def.GetSchedulableFields().GroupBy(f => f.FieldType.ToString())
            .Select(g => KeyValuePair.Create(g.Key, (JsonNode?)JsonValue.Create(g.Count()))));
        res["calculated_fields"] = new JsonArray(Enumerable.Range(0, def.GetFieldCount()).Select(def.GetField).Where(f => f.IsCalculatedField)
            .Take(10).Select(f => (JsonNode)new JsonObject { ["name"] = f.GetName(), ["type"] = f.FieldType.ToString() }).ToArray());
        res["custom_field_service"] = Attempt(() =>
        {
            var svc = ExternalServiceRegistry.GetService(ExternalServices.BuiltInExternalServices.CustomFieldService);
            return new JsonObject
            {
                ["name"] = svc.Name, ["servers"] = svc.NumberOfServers,
                ["server_ids"] = new JsonArray(svc.GetRegisteredServerIds().Select(g => (JsonNode)JsonValue.Create(g.ToString())!).ToArray()),
            };
        });
        res["attempts"] = ctx.ProbeRolledBack("schedule formula API", () =>
        {
            var a = new JsonObject();
            a["add_field_formula_by_type"] = Attempt(() => Describe(def.AddField(ScheduleFieldType.Formula)));
            a["add_field_formula_schedulable"] = Attempt(() => Describe(def.AddField(new SchedulableField(ScheduleFieldType.Formula))));
            a["add_field_percentage_by_type"] = Attempt(() => Describe(def.AddField(ScheduleFieldType.Percentage)));
            a["add_field_custom_by_type"] = Attempt(() => Describe(def.AddField(ScheduleFieldType.CustomField)));
            var body = s.GetTableData().GetSectionData(SectionType.Body);
            a["body_get_calculated_value"] = Attempt(() =>
            {
                var cv = body.GetCellCalculatedValue(body.NumberOfRows - 1, 0);
                return new JsonObject { ["name"] = cv?.GetName() };
            });
            a["body_set_calculated_value"] = Attempt(() =>
            {
                var cv = body.GetCellCalculatedValue(body.NumberOfRows - 1, 0);
                body.SetCellCalculatedValue(body.NumberOfRows - 1, 0, cv);
                return new JsonObject { ["set"] = true };
            });
            // NOT called: FormulaManager.Validate(schedule id, doc, "1 + 1") terminated Revit 27.4.0.31 with an access violation
            // inside FormulaManager.validate (native, not catchable; run kr-a1, 27.11.2026, Windows event 1026). The manager
            // works on global / family parameters, not on schedule fields; calling it with a view id is unsafe.
            a["formula_manager"] = new JsonObject { ["outcome"] = "not_called", ["reason"] = "Validate(schedule id) crashed Revit 27.4 (run kr-a1); global/family parameters only" };
            return (JsonNode)a;
        });
        res["note"] = "every attempt ran inside a transaction that was rolled back; the schedule is unchanged";
        return res;
    }

    private static JsonObject Describe(ScheduleField f) => new()
    {
        ["created"] = true, ["name"] = f.GetName(), ["field_type"] = f.FieldType.ToString(), ["is_calculated"] = f.IsCalculatedField,
        ["note"] = "no public member sets or reads the formula text of a ScheduleField",
    };

    private static JsonNode Attempt(Func<JsonObject> f)
    {
        try { var o = f(); o["outcome"] ??= "ok"; return o; }
        catch (Exception ex) { return new JsonObject { ["outcome"] = "exception", ["exception"] = ex.GetType().Name, ["message"] = ex.Message }; }
    }
}
