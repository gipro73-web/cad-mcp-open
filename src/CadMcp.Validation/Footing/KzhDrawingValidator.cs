using System.Globalization;
using System.Text.Json.Nodes;
using CadMcp.Validation.Common;

namespace CadMcp.Validation.Footing;

/// <summary>
/// Independent validation of isolated-footing documentation (views, associative dimensions, spots, tags, MRA, sheet, schedule,
/// and optional pre-extracted PDF summary). Exact port of <c>core/cadmcp/validation/kzh_drawing.py</c>.
/// </summary>
public static class KzhDrawingValidator
{
    public const double Tol = 0.5;

    public static JsonObject Validate(
        JsonObject fixtureInput,
        JsonObject profile,
        JsonObject snapshot,
        JsonObject? pdfCheck,
        JsonObject names,
        double widthMm)
    {
        var fx = ValidationJson.RequireObject(fixtureInput["fixture"], "fixture");
        var d = ValidationJson.RequireObject(snapshot["data"], "snapshot.data");
        var rules = new List<JsonObject>();

        var mark = ValidationJson.RequireString(fx["mark"], "fixture.mark");
        var found = ValidationJson.RequireArray(d["foundations"], "data.foundations")
            .OfType<JsonObject>()
            .FirstOrDefault(f => string.Equals(ValidationJson.GetOptionalString(f, "mark"), mark, StringComparison.Ordinal));
        var fid = found is not null ? ValidationJson.GetOptionalInt64(found, "id") : null;
        var rebar = found is not null
            ? ValidationJson.RequireArray(d["rebar"], "data.rebar")
                .OfType<JsonObject>()
                .FirstOrDefault(r => ValidationJson.GetOptionalInt64(r, "host_id") == fid)
            : null;
        var rebarId = rebar is not null ? ValidationJson.GetOptionalInt64(rebar, "id") : null;

        var views = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var v in ValidationJson.RequireArray(d["views"], "data.views").OfType<JsonObject>())
            views[ValidationJson.RequireString(v["name"], "view.name")] = v;

        var planName = ValidationJson.RequireString(names["plan"], "names.plan");
        var secXName = ValidationJson.RequireString(names["sec_x"], "names.sec_x");
        var secYName = ValidationJson.RequireString(names["sec_y"], "names.sec_y");
        var sheetNum = ValidationJson.RequireString(names["sheet"], "names.sheet");
        var schedName = ValidationJson.RequireString(names["schedule"], "names.schedule");
        var wantViews = new[] { planName, secXName, secYName };

        var viewsActual = new JsonObject();
        foreach (var n in wantViews)
        {
            if (views.TryGetValue(n, out var v))
                viewsActual[n] = new JsonArray(ValidationJson.DeepClone(v["type"]), ValidationJson.DeepClone(v["scale"]));
        }
        var wantViewsArr = new JsonArray(wantViews.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
        rules.Add(KzhFootingValidator.MakeRule(
            "DOC-VIEW-001", "plan and two local sections exist (native views)",
            wantViews.All(views.ContainsKey) ? "PASS" : "FAIL",
            wantViewsArr, viewsActual, "collector.views"));

        var mraDims = ValidationJson.RequireArray(d["multi_reference_annotations"], "data.multi_reference_annotations")
            .OfType<JsonObject>()
            .Select(m => ValidationJson.GetOptionalInt64(m, "dimension_id"))
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .ToHashSet();

        var fuid = found is not null ? (ValidationJson.GetOptionalString(found, "unique_id") ?? "?") : "?";
        var allDims = ValidationJson.RequireArray(d["dimensions"], "data.dimensions").OfType<JsonObject>().ToList();

        List<JsonObject> DimsIn(string view) =>
            allDims.Where(x =>
                string.Equals(ValidationJson.GetOptionalString(x, "view"), view, StringComparison.Ordinal) &&
                !mraDims.Contains(ValidationJson.GetOptionalInt64(x, "id") ?? long.MinValue)).ToList();

        bool FaceRefsOnly(JsonObject dim)
        {
            var refs = dim["references"] as JsonArray;
            if (refs is null || refs.Count == 0)
                return false;
            return refs.OfType<JsonObject>().All(r =>
            {
                var st = ValidationJson.NodeAsString(r["stable"]) ?? "";
                return st.StartsWith(fuid + ":0:INSTANCE:", StringComparison.Ordinal) &&
                       st.EndsWith(":SURFACE", StringComparison.Ordinal);
            });
        }

        foreach (var view in wantViews)
        {
            var ds = DimsIn(view);
            var ok = ds.Count > 0 && ds.All(FaceRefsOnly);
            var actArr = new JsonArray();
            foreach (var x in ds)
            {
                var refsArr = new JsonArray();
                foreach (var r in (x["references"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    var st = ValidationJson.NodeAsString(r["stable"]) ?? "";
                    refsArr.Add(st.Length > 60 ? st[^60..] : st);
                }
                actArr.Add(new JsonObject
                {
                    ["value_mm"] = ValidationJson.DeepClone(x["value_mm"]),
                    ["refs"] = refsArr,
                });
            }
            rules.Add(KzhFootingValidator.MakeRule(
                "DOC-DIM-001", $"dimensions in '{view}' reference real faces of the footing (associative)",
                ok ? "PASS" : "FAIL", "all references = instance SURFACE of the footing", actArr,
                "Dimension.References -> ConvertToStableRepresentation"));
        }

        var footing = ValidationJson.RequireArray(fx["footing"], "fixture.footing");
        var L = ValidationJson.RequireDouble(footing[0], "footing[0]");
        var H = ValidationJson.RequireDouble(footing[2], "footing[2]");
        var ph = ValidationJson.RequireDouble(ValidationJson.RequireArray(fx["pedestal"], "fixture.pedestal")[2], "pedestal[2]");

        bool HasValue(string view, double[]? expectedList, double? expectedScalar)
        {
            foreach (var x in DimsIn(view))
            {
                var vals = ExtractValues(x["value_mm"]);
                if (expectedList is not null)
                {
                    if (vals.Count == expectedList.Length &&
                        Enumerable.Range(0, expectedList.Length).All(i => vals[i].HasValue && Math.Abs(vals[i]!.Value - expectedList[i]) <= Tol))
                    {
                        return true;
                    }
                }
                else if (expectedScalar.HasValue && vals.Any(a => a.HasValue && Math.Abs(a.Value - expectedScalar.Value) <= Tol))
                {
                    return true;
                }
            }
            return false;
        }

        var dimChecks = new (string View, double[]? ListVal, double? ScalarVal, JsonNode ExpectedNode, string What)[]
        {
            (secXName, null, L, ValidationJson.NumberNode(L), "length along section 1-1"),
            (secXName, new[] { H, ph }, null, new JsonArray(ValidationJson.NumberNode(H), ValidationJson.NumberNode(ph)), "footing + pedestal heights chain"),
            (secYName, null, widthMm, ValidationJson.NumberNode(widthMm), "width along section 2-2 (follows revision)"),
            (planName, null, L, ValidationJson.NumberNode(L), "plan length"),
            (planName, null, widthMm, ValidationJson.NumberNode(widthMm), "plan width (follows revision)"),
        };

        foreach (var (view, listVal, scalarVal, expNode, what) in dimChecks)
        {
            var actArr = new JsonArray();
            foreach (var x in DimsIn(view))
                actArr.Add(ValidationJson.DeepClone(x["value_mm"]));
            rules.Add(KzhFootingValidator.MakeRule(
                "DOC-DIM-002", $"dimension value: {what}",
                HasValue(view, listVal, scalarVal) ? "PASS" : "FAIL",
                expNode, actArr, $"view '{view}'"));
        }

        var spots = ValidationJson.RequireArray(d["spot_dimensions"], "data.spot_dimensions")
            .OfType<JsonObject>()
            .Where(s => string.Equals(ValidationJson.GetOptionalString(s, "view"), secXName, StringComparison.Ordinal))
            .ToList();
        rules.Add(KzhFootingValidator.MakeRule(
            "DOC-SPOT-001", "native spot elevations (top and bottom) in section 1-1",
            spots.Count >= 2 ? "PASS" : "FAIL", ">= 2", spots.Count, "SpotDimension elements owned by the view"));

        var tags = ValidationJson.RequireArray(d["tags"], "data.tags").OfType<JsonObject>().ToList();
        var tf = tags.Where(t =>
            string.Equals(ValidationJson.GetOptionalString(t, "view"), planName, StringComparison.Ordinal) &&
            fid.HasValue && ContainsInt64(t["tagged"] as JsonArray, fid.Value)).ToList();
        var tr = tags.Where(t =>
            rebarId.HasValue && ContainsInt64(t["tagged"] as JsonArray, rebarId.Value)).ToList();

        var tfArr = new JsonArray();
        foreach (var t in tf)
            tfArr.Add(new JsonArray(ValidationJson.DeepClone(t["type"]), ValidationJson.DeepClone(t["text"])));
        rules.Add(KzhFootingValidator.MakeRule(
            "DOC-TAG-001", "native footing tag in plan", tf.Count > 0 ? "PASS" : "FAIL",
            "IndependentTag -> footing", tfArr, "IndependentTag.GetTaggedLocalElementIds"));

        var trArr = new JsonArray();
        foreach (var t in tr)
            trArr.Add(new JsonArray(ValidationJson.DeepClone(t["view"]), ValidationJson.DeepClone(t["type"]), ValidationJson.DeepClone(t["text"])));
        rules.Add(KzhFootingValidator.MakeRule(
            "DOC-TAG-002", "native rebar tag (visible target)", tr.Count > 0 ? "PASS" : "FAIL",
            "IndependentTag -> rebar set", trArr, "IndependentTag.GetTaggedLocalElementIds"));

        var mra = ValidationJson.RequireArray(d["multi_reference_annotations"], "data.multi_reference_annotations")
            .OfType<JsonObject>()
            .Where(m => string.Equals(ValidationJson.GetOptionalString(m, "view"), secYName, StringComparison.Ordinal))
            .ToList();
        rules.Add(KzhFootingValidator.MakeRule(
            "DOC-MRA-001", "native multi-rebar annotation in section 2-2",
            mra.Count >= 1 ? "PASS" : "FAIL", ">= 1", mra.Count, "MultiReferenceAnnotation"));

        var detailCurves = d["detail_curves_by_view"] as JsonObject ?? new JsonObject();
        var imitObj = new JsonObject();
        var anyImit = false;
        foreach (var v in wantViews)
        {
            var cnt = ValidationJson.GetOptionalInt64(detailCurves, v) ?? 0;
            imitObj[v] = cnt;
            if (cnt != 0) anyImit = true;
        }
        var notes = ValidationJson.RequireArray(d["text_notes"], "data.text_notes")
            .OfType<JsonObject>()
            .Where(t => wantViews.Contains(ValidationJson.GetOptionalString(t, "view") ?? "", StringComparer.Ordinal))
            .ToList();
        rules.Add(KzhFootingValidator.MakeRule(
            "DOC-IMIT-001", "no detail lines / text notes imitating annotations in QA views",
            !anyImit && notes.Count == 0 ? "PASS" : "FAIL",
            0, new JsonObject { ["detail_curves"] = imitObj, ["text_notes"] = notes.Count },
            "CurveElement.ViewSpecific / TextNote by owner view"));

        var sheet = ValidationJson.RequireArray(d["sheets"], "data.sheets")
            .OfType<JsonObject>()
            .FirstOrDefault(s => string.Equals(ValidationJson.GetOptionalString(s, "number"), sheetNum, StringComparison.Ordinal));
        if (sheet is not null)
        {
            var tb = ValidationJson.RequireObject(ValidationJson.RequireArray(sheet["titleblock_bbox"], "sheet.titleblock_bbox")[0], "tb");
            var tbMin = ValidationJson.RequireArray(tb["min"], "tb.min");
            var tbMax = ValidationJson.RequireArray(tb["max"], "tb.max");
            var tMinX = ValidationJson.RequireDouble(tbMin[0], "tb.min[0]");
            var tMinY = ValidationJson.RequireDouble(tbMin[1], "tb.min[1]");
            var tMaxX = ValidationJson.RequireDouble(tbMax[0], "tb.max[0]");
            var tMaxY = ValidationJson.RequireDouble(tbMax[1], "tb.max[1]");

            var vps = ValidationJson.RequireArray(sheet["viewports"], "sheet.viewports").OfType<JsonObject>().ToList();
            var inside = vps.All(vp =>
            {
                var oMin = ValidationJson.RequireArray(vp["outline_min"], "vp.outline_min");
                var oMax = ValidationJson.RequireArray(vp["outline_max"], "vp.outline_max");
                return tMinX - Tol <= ValidationJson.RequireDouble(oMin[0], "oMin[0]") &&
                       tMinY - Tol <= ValidationJson.RequireDouble(oMin[1], "oMin[1]") &&
                       ValidationJson.RequireDouble(oMax[0], "oMax[0]") <= tMaxX + Tol &&
                       ValidationJson.RequireDouble(oMax[1], "oMax[1]") <= tMaxY + Tol;
            });

            var vpsArr = new JsonArray();
            foreach (var vp in vps)
                vpsArr.Add(new JsonArray(ValidationJson.DeepClone(vp["view"]), ValidationJson.DeepClone(vp["outline_min"]), ValidationJson.DeepClone(vp["outline_max"])));

            var tbNames = ValidationJson.RequireArray(sheet["titleblocks"], "sheet.titleblocks");
            var tbNamesRepr = "[" + string.Join(", ", tbNames.Select(n => $"'{ValidationJson.NodeAsString(n)}'")) + "]";
            rules.Add(KzhFootingValidator.MakeRule(
                "SHEET-001", "all viewports inside the actual title-block frame",
                inside && vps.Count == 3 ? "PASS" : "FAIL",
                new JsonObject { ["frame"] = ValidationJson.DeepClone(tb), ["viewports"] = 3 },
                vpsArr, $"title block {tbNamesRepr}"));
        }
        else
        {
            rules.Add(KzhFootingValidator.MakeRule("SHEET-001", "sheet exists", "FAIL", sheetNum, null, "collector.sheets"));
        }

        var sch = ValidationJson.RequireArray(d["schedules"], "data.schedules")
            .OfType<JsonObject>()
            .FirstOrDefault(s => string.Equals(ValidationJson.GetOptionalString(s, "name"), schedName, StringComparison.Ordinal));
        var rb = ValidationJson.RequireObject(fx["rebar"], "fixture.rebar");
        var rbClass = ValidationJson.RequireString(rb["class"], "fixture.rebar.class");
        var rbDia = ValidationJson.RequireDouble(rb["diameter"], "fixture.rebar.diameter");
        var rbDiaKey = ValidationJson.FormatDiameter(rbDia);
        var rc = ValidationJson.RequireObject(ValidationJson.RequireObject(profile["rebar_classes"], "rebar_classes")[rbClass], $"rebar_classes.{rbClass}");
        var nlmObj = rc["nominal_linear_mass_kg_m"] as JsonObject;
        var lin = nlmObj?[rbDiaKey] as JsonObject;

        if (sch is not null && sch["body_rows"] is JsonArray bodyRows)
        {
            var pos = rb["position"] is JsonNode posNode ? ValidationJson.NodeAsString(posNode)! : "1";
            var dataRows = new List<JsonArray>();
            foreach (var rowNode in bodyRows.OfType<JsonArray>())
            {
                var nonEmpty = rowNode.Select(c => (ValidationJson.NodeAsString(c) ?? "").Trim()).Where(s => s.Length > 0).ToList();
                if (nonEmpty.Count > 0 && string.Equals(nonEmpty[0], pos, StringComparison.Ordinal))
                    dataRows.Add(rowNode);
            }

            var cells = dataRows.Count > 0
                ? dataRows[0].Select(c => ValidationJson.NodeAsString(c) ?? "").Where(s => s.Trim().Length > 0).ToList()
                : new List<string>();
            var cellsArr = new JsonArray(cells.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
            var countStr = ValidationJson.RequireInt64(rb["count"], "rb.count").ToString(CultureInfo.InvariantCulture);

            rules.Add(KzhFootingValidator.MakeRule(
                "SCH-001", "ADSK template spec (duplicated) shows the position and quantity",
                dataRows.Count > 0 && cells.Contains("1", StringComparer.Ordinal) && cells.Contains(countStr, StringComparer.Ordinal) ? "PASS" : "FAIL",
                new JsonObject { ["position"] = "1", ["quantity"] = countStr },
                cellsArr, $"schedule '{schedName}' body rows"));

            if (lin is null)
            {
                rules.Add(KzhFootingValidator.MakeRule(
                    "SCH-002", "unit mass vs independent nominal linear mass", "UNKNOWN",
                    "source-bound nominal linear mass", null,
                    "profile has no engineer-confirmed nominal linear mass for this class/diameter"));
            }
            else
            {
                var startX = ValidationJson.RequireDouble(rb["centerline_start_x"], "centerline_start_x");
                var endX = ValidationJson.RequireDouble(rb["centerline_end_x"], "centerline_end_x");
                var lengthM = (endX - startX) / 1000.0;
                var linVal = ValidationJson.RequireDouble(lin["value"], "lin.value");
                var exp = ValidationJson.RoundEven(lengthM * linVal, 2);
                var expStr = exp.ToString("F2", CultureInfo.InvariantCulture);
                var ok = cells.Any(c => string.Equals(c.Replace(',', '.').Trim(), expStr, StringComparison.Ordinal));
                var linSrc = ResolveLinearMassSource(nlmObj, lin);
                rules.Add(KzhFootingValidator.MakeRule(
                    "SCH-002", "unit mass vs independent nominal linear mass", ok ? "PASS" : "FAIL",
                    $"{expStr} ({ValidationJson.FormatPyFloat(lengthM)} m x {ValidationJson.FormatPyFloat(linVal)} kg/m, {linSrc})",
                    cellsArr.DeepClone(), "printed cell text"));
            }
        }
        else
        {
            rules.Add(KzhFootingValidator.MakeRule(
                "SCH-001", "duplicated ADSK spec readable", "FAIL",
                schedName, sch is not null ? ValidationJson.DeepClone(sch["body_rows"]) : null, "collector.schedules"));
        }

        if (pdfCheck is not null)
        {
            var p = ValidationJson.RequireObject(ValidationJson.RequireArray(pdfCheck["pages"], "pdf_check.pages")[0], "page[0]");
            var sizeMm = ValidationJson.RequireArray(p["size_mm"], "page.size_mm");
            var sw = ValidationJson.RequireDouble(sizeMm[0], "size_mm[0]");
            var sh = ValidationJson.RequireDouble(sizeMm[1], "size_mm[1]");
            var sizeOk = Math.Abs(sw - 420.0) <= 1.0 && Math.Abs(sh - 297.0) <= 1.0;
            var fonts = ValidationJson.RequireArray(p["fonts"], "page.fonts");
            var hasGost = fonts.Any(fn => (ValidationJson.NodeAsString(fn) ?? "").Contains("GOST", StringComparison.Ordinal));
            rules.Add(KzhFootingValidator.MakeRule(
                "PDF-001", "PDF page is A3 landscape and embeds GOST Common",
                sizeOk && hasGost ? "PASS" : "FAIL",
                "420 x 297, GOST-Common",
                new JsonObject { ["size"] = ValidationJson.DeepClone(sizeMm), ["fonts"] = ValidationJson.DeepClone(fonts) },
                ValidationJson.DeepClone(pdfCheck["file"])));

            var spans = ValidationJson.RequireArray(p["spans"], "page.spans").OfType<JsonObject>();
            var texts = string.Join(" ", spans.Select(s => ValidationJson.NodeAsString(s["text"]) ?? ""));
            var tokens = new[]
            {
                ValidationJson.FormatDiameter(L),
                ((long)widthMm).ToString(CultureInfo.InvariantCulture),
                ValidationJson.FormatDiameter(H),
                ValidationJson.FormatDiameter(ph),
            };
            var missing = tokens.Where(tok => !texts.Contains(tok, StringComparison.Ordinal)).ToList();
            rules.Add(KzhFootingValidator.MakeRule(
                "PDF-002", "printed dimension texts present", missing.Count == 0 ? "PASS" : "FAIL",
                new JsonArray(tokens.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
                new JsonObject { ["missing"] = new JsonArray(missing.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()) },
                "PyMuPDF spans"));
        }

        var rep = KzhFootingValidator.BuildReport(fixtureInput, profile, snapshot, rules, revised: true);
        rep["state"] = $"documentation, width {ValidationJson.FormatPyFloat(widthMm)} mm";
        return rep;
    }

    private static string ResolveLinearMassSource(JsonObject? nlmObj, JsonObject lin)
    {
        string? itemSrc = null;
        if (lin.TryGetPropertyValue("source", out var itemNode) && itemNode is not null)
        {
            var s = ValidationJson.RequireString(itemNode, "nominal_linear_mass_kg_m[d].source");
            if (string.IsNullOrWhiteSpace(s))
                throw new ArgumentException("nominal_linear_mass_kg_m[d].source must be a non-empty string.");
            itemSrc = s;
        }

        string? parentSrc = null;
        if (nlmObj is not null && nlmObj.TryGetPropertyValue("source", out var parentNode) && parentNode is not null)
        {
            var s = ValidationJson.RequireString(parentNode, "nominal_linear_mass_kg_m.source");
            if (string.IsNullOrWhiteSpace(s))
                throw new ArgumentException("nominal_linear_mass_kg_m.source must be a non-empty string.");
            parentSrc = s;
        }

        if (itemSrc is not null && parentSrc is not null)
        {
            if (!string.Equals(itemSrc, parentSrc, StringComparison.Ordinal))
                throw new ArgumentException($"Conflicting nominal_linear_mass_kg_m source: per-diameter '{itemSrc}' vs parent '{parentSrc}'.");
            return itemSrc;
        }

        if (itemSrc is not null)
            return itemSrc;
        if (parentSrc is not null)
            return parentSrc;

        throw new KeyNotFoundException("Missing nominal_linear_mass_kg_m source on both per-diameter entry and parent object.");
    }

    private static List<double?> ExtractValues(JsonNode? valueMm)
    {
        if (valueMm is JsonArray arr)
            return arr.Select(x => ValidationJson.TryGetDouble(x, out var v) ? (double?)v : null).ToList();
        return new List<double?> { ValidationJson.TryGetDouble(valueMm, out var s) ? s : null };
    }

    private static bool ContainsInt64(JsonArray? arr, long target) =>
        arr is not null && arr.Any(x => ValidationJson.TryGetInt64(x, out var v) && v == target);
}
