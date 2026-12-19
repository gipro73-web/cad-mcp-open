using System.Globalization;
using System.Text.Json.Nodes;
using CadMcp.Validation.Common;
using CadMcp.Validation.Vrs;

namespace CadMcp.Validation.Footing;

/// <summary>
/// Independent validation of the pad-footing drawing (non-PDF rules: views, sections, native dimensions,
/// spot elevations, multi-rebar annotations, tags, rebar plan content, grid extents, sheet frame/layout,
/// title block, and native ВРС semantics/completeness).
/// Exact port of the non-PDF portions of <c>core/cadmcp/validation/kzh_pad_footing_drawing.py</c>.
/// PDF-dependent checks (<c>PDF-001..PDF-011</c>, <c>DOC-SECMARK-001</c>) are deferred to DM-04
/// (<c>CadMcp.Validation.Pdf</c>) and never reported as <c>PASS</c>.
/// </summary>
/// <summary>
/// Pure data context passed to an optional PDF evaluator (e.g. <c>CadMcp.Validation.Pdf</c>)
/// so <c>CadMcp.Validation</c> itself remains strictly free of PDF library dependencies.
/// </summary>
public sealed record PadFootingPdfContext(
    string PdfPath,
    JsonObject? Sheet,
    IReadOnlyDictionary<string, string> Roles,
    JsonObject Names,
    JsonObject Input,
    JsonNode VrsDetail,
    JsonObject? Profile,
    JsonObject? Decisions);

public static class KzhPadFootingDrawingValidator
{
    public const double Tol = 0.5;
    public const string DeferredPdfMessage =
        "PDF-dependent checks (PDF-001..PDF-011, DOC-SECMARK-001) are deferred to DM-04 (CadMcp.Validation.Pdf); not verified in DM-03";

    private static List<double?> DimVals(JsonObject dim)
    {
        var list = new List<double?>();
        if (!dim.TryGetPropertyValue("value_mm", out var v) || v is null)
        {
            list.Add(null);
            return list;
        }
        if (v is JsonArray arr)
        {
            foreach (var item in arr)
                list.Add(ValidationJson.TryGetDouble(item, out var d) ? d : null);
            return list;
        }
        list.Add(ValidationJson.TryGetDouble(v, out var single) ? single : null);
        return list;
    }

    private static string? Axis(JsonNode? directionNode)
    {
        if (directionNode is not JsonArray dir || dir.Count < 3)
            return null;
        string[] axes = ["x", "y", "z"];
        for (var i = 0; i < 3; i++)
        {
            if (ValidationJson.TryGetDouble(dir[i], out var v) && Math.Abs(Math.Abs(v) - 1.0) < 1e-3)
                return axes[i];
        }
        return null;
    }

    private static string FormatDimValueList(IReadOnlyList<(double Value, bool ForceFloat)> vals)
    {
        var parts = new List<string>(vals.Count);
        foreach (var (v, forceFloat) in vals)
        {
            if (forceFloat)
                parts.Add(ValidationJson.FormatPyFloat(v));
            else
                parts.Add(ValidationJson.FormatDiameter(v));
        }
        return "[" + string.Join(", ", parts) + "]";
    }

    public static JsonObject Validate(
        JsonObject inp,
        JsonObject profile,
        JsonObject snap,
        JsonObject inv,
        string? pdfPath,
        JsonObject names,
        JsonObject? decisions = null,
        Func<PadFootingPdfContext, IReadOnlyList<JsonObject>>? pdfEvaluator = null)
    {
        var data = ValidationJson.RequireObject(snap["data"], "snap.data");
        var mark = ValidationJson.RequireString(inp["mark"], "input.mark");
        var concrete = ValidationJson.RequireObject(inp["concrete"], "input.concrete");
        var baseMm = ValidationJson.RequireArray(concrete["base_mm"], "concrete.base_mm");
        var pedMm = ValidationJson.RequireArray(concrete["pedestal_mm"], "concrete.pedestal_mm");
        var bl = ValidationJson.RequireDouble(baseMm[0], "base_mm[0]");
        var bw = ValidationJson.RequireDouble(baseMm[1], "base_mm[1]");
        var bh = ValidationJson.RequireDouble(baseMm[2], "base_mm[2]");
        var pl = ValidationJson.RequireDouble(pedMm[0], "pedestal_mm[0]");
        var pw = ValidationJson.RequireDouble(pedMm[1], "pedestal_mm[1]");
        var ph = ValidationJson.RequireDouble(pedMm[2], "pedestal_mm[2]");
        var el = ValidationJson.RequireObject(concrete["elevations_m"], "concrete.elevations_m");
        var zb = ValidationJson.RoundInt(ValidationJson.RequireDouble(el["bottom_base"], "bottom_base") * 1000.0);
        var ztb = ValidationJson.RoundInt(ValidationJson.RequireDouble(el["top_base"], "top_base") * 1000.0);
        var ztp = ValidationJson.RoundInt(ValidationJson.RequireDouble(el["top_pedestal"], "top_pedestal") * 1000.0);

        var rules = new List<JsonObject>();
        var foundations = (data["foundations"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        var f = foundations.FirstOrDefault(x => string.Equals(ValidationJson.GetOptionalString(x, "mark"), mark, StringComparison.Ordinal));
        if (f is null)
        {
            rules.Add(KzhPadFootingValidator.MakeRule("DOC-SCOPE-001", "foundation with the mark", "FAIL", mark, null, "collector"));
            return Done(inp, profile, snap, inv, rules);
        }

        var fId = ValidationJson.RequireInt64(f["id"], "foundation.id");
        var fuid = ValidationJson.RequireString(f["unique_id"], "foundation.unique_id");
        var grids = new Dictionary<long, JsonObject>();
        var gridList = (data["grids"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        foreach (var g in gridList)
            grids[ValidationJson.RequireInt64(g["id"], "grid.id")] = g;

        var rebarList = (data["rebar"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        var rebarIds = new HashSet<long>();
        foreach (var r in rebarList)
        {
            if (ValidationJson.GetOptionalInt64(r, "host_id") == fId)
                rebarIds.Add(ValidationJson.RequireInt64(r["id"], "rebar.id"));
        }

        var invData = ValidationJson.RequireObject(inv["data"], "inv.data");
        var posOf = new Dictionary<long, string?>();
        foreach (var r in (invData["rebar_instances"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var rid = ValidationJson.RequireInt64(r["id"], "rebar_instance.id");
            var pm = KzhPadFootingValidator.ParamMap(r["params"] as JsonArray);
            posOf[rid] = pm.TryGetValue("ADSK_Позиция", out var pObj) ? ValidationJson.NodeAsString(pObj["value"]) : null;
        }

        var viewList = (data["views"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        var views = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var v in viewList)
            views[ValidationJson.RequireString(v["name"], "view.name")] = v;

        string[] roleOrder = ["plan", "plan_rb", "s11", "s22"];
        var roles = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rk in roleOrder)
            roles[rk] = ValidationJson.RequireString(names[rk], $"names.{rk}");
        var roleNameSet = new HashSet<string>(roles.Values, StringComparer.Ordinal);
        var scaleNode = names["scale"];
        double? scaleVal = ValidationJson.TryGetDouble(scaleNode, out var scParsed) ? scParsed : null;
        var scaleLabel = scaleNode is null ? "None" : ValidationJson.NodeAsString(scaleNode) ?? "None";

        // ---------------- views: existence, type, scale, no spurious sections
        var vinfo = new JsonObject();
        var vinfoMap = new Dictionary<string, JsonObject?>(StringComparer.Ordinal);
        var vok = true;
        foreach (var role in roleOrder)
        {
            var vn = roles[role];
            views.TryGetValue(vn, out var v);
            var ok = false;
            if (v is not null)
            {
                var vType = ValidationJson.GetOptionalString(v, "type");
                var typeOk = role.StartsWith("s", StringComparison.Ordinal)
                    ? string.Equals(vType, "Section", StringComparison.Ordinal)
                    : vType is "EngineeringPlan" or "FloorPlan" or "Section";
                var vScale = ValidationJson.GetOptionalDouble(v, "scale");
                var scaleOk = !scaleVal.HasValue || (vScale.HasValue && Math.Abs(vScale.Value - scaleVal.Value) < 1e-9);
                ok = typeOk && scaleOk;
                if (ok && role.StartsWith("plan", StringComparison.Ordinal) && string.Equals(vType, "Section", StringComparison.Ordinal))
                {
                    var vd0 = v["view_direction"] as JsonArray;
                    var vz = vd0 is not null && vd0.Count >= 3 && ValidationJson.TryGetDouble(vd0[2], out var vzv) ? vzv : 0.0;
                    ok = Math.Abs(Math.Abs(vz) - 1.0) < 1e-3;
                }
            }
            vok &= ok;
            if (v is null)
            {
                vinfo[role] = null;
                vinfoMap[role] = null;
            }
            else
            {
                var infoObj = new JsonObject
                {
                    ["name"] = vn,
                    ["type"] = ValidationJson.DeepClone(v["type"]),
                    ["scale"] = ValidationJson.DeepClone(v["scale"]),
                    ["template_id"] = ValidationJson.DeepClone(v["template_id"]),
                };
                vinfo[role] = infoObj;
                vinfoMap[role] = infoObj;
            }
        }
        var rolesExpected = new JsonObject();
        foreach (var role in roleOrder)
            rolesExpected[role] = roles[role];
        rules.Add(KzhPadFootingValidator.MakeRule(
            "DOC-VIEW-001",
            $"role views exist with the right type and scale 1:{scaleLabel}",
            KzhPadFootingValidator.Ok(vok),
            rolesExpected,
            vinfo,
            "collector.views"));

        var sheetName = ValidationJson.RequireString(names["sheet"], "names.sheet");
        var sheets = (data["sheets"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        var onSheet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in sheets)
        {
            if (string.Equals(ValidationJson.GetOptionalString(s, "number"), sheetName, StringComparison.Ordinal))
            {
                foreach (var vp in (s["viewports"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    var vpn = ValidationJson.GetOptionalString(vp, "view");
                    if (vpn is not null) onSheet.Add(vpn);
                }
            }
        }
        var extra = viewList
            .Where(v => string.Equals(ValidationJson.GetOptionalString(v, "type"), "Section", StringComparison.Ordinal))
            .Select(v => ValidationJson.RequireString(v["name"], "view.name"))
            .Where(vn => !roleNameSet.Contains(vn) && (vn.Contains(mark, StringComparison.Ordinal) || onSheet.Contains(vn)))
            .OrderBy(vn => vn, StringComparer.Ordinal)
            .ToList();
        var extraArr = new JsonArray();
        foreach (var e in extra) extraArr.Add(e);
        rules.Add(KzhPadFootingValidator.MakeRule(
            "DOC-VIEW-002",
            "no spurious section views of this structure (by mark) or on this sheet",
            KzhPadFootingValidator.Ok(extra.Count == 0),
            new JsonArray(),
            extraArr,
            "Section views whose name carries the mark or that are placed on the sheet"));

        // ---------------- sections: orientation and cut plane from source decisions
        var solidExt = ValidationJson.RequireObject(f["solid_extent"], "foundation.solid_extent");
        var extMin = ValidationJson.RequireArray(solidExt["min"], "solid_extent.min");
        var extMax = ValidationJson.RequireArray(solidExt["max"], "solid_extent.max");
        var centre = new double[3];
        for (var i = 0; i < 3; i++)
            centre[i] = (ValidationJson.RequireDouble(extMin[i], "min") + ValidationJson.RequireDouble(extMax[i], "max")) / 2.0;

        var sec = new JsonObject();
        var sok = true;
        var secRoles = new List<string> { "s11", "s22" };
        if (views.TryGetValue(roles["plan_rb"], out var planRbView) &&
            string.Equals(ValidationJson.GetOptionalString(planRbView, "type"), "Section", StringComparison.Ordinal))
        {
            secRoles.Add("plan_rb");
        }
        var decIdMap = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["s11"] = "SEC-1-1",
            ["s22"] = "SEC-2-2",
            ["plan_rb"] = "REBAR-PLAN-VIEW",
        };
        var lookMap = new Dictionary<string, double[]>(StringComparer.Ordinal)
        {
            ["+x"] = [-1, 0, 0],
            ["-x"] = [1, 0, 0],
            ["+y"] = [0, -1, 0],
            ["-y"] = [0, 1, 0],
            ["down"] = [0, 0, 1],
        };

        foreach (var role in secRoles)
        {
            views.TryGetValue(roles[role], out var v);
            var dec = KzhPadFootingValidator.FindDecision(decisions, decIdMap[role]);
            var want = dec?["value"] as JsonObject;
            var cp = v?["cut_point"] as JsonArray;
            var fp = v?["far_point"] as JsonArray;
            var vd = v?["view_direction"] as JsonArray;
            if (!ValidationJson.IsTruthy(cp) || !ValidationJson.IsTruthy(fp) || !ValidationJson.IsTruthy(vd) || !ValidationJson.IsTruthy(want))
            {
                sok = false;
                var missArr = new JsonArray();
                if (!ValidationJson.IsTruthy(cp)) missArr.Add("cut_point");
                if (!ValidationJson.IsTruthy(vd)) missArr.Add("view_direction");
                if (!ValidationJson.IsTruthy(want)) missArr.Add("decision");
                sec[role] = new JsonObject { ["missing"] = missArr };
                continue;
            }
            var lookingKey = ValidationJson.GetOptionalString(want, "looking") ?? "down";
            var look = lookMap[lookingKey];
            var vdVec = new[]
            {
                ValidationJson.RequireDouble(vd![0], "vd[0]"),
                ValidationJson.RequireDouble(vd[1], "vd[1]"),
                ValidationJson.RequireDouble(vd[2], "vd[2]"),
            };
            var cpVec = new[]
            {
                ValidationJson.RequireDouble(cp![0], "cp[0]"),
                ValidationJson.RequireDouble(cp[1], "cp[1]"),
                ValidationJson.RequireDouble(cp[2], "cp[2]"),
            };
            var fpVec = new[]
            {
                ValidationJson.RequireDouble(fp![0], "fp[0]"),
                ValidationJson.RequireDouble(fp[1], "fp[1]"),
                ValidationJson.RequireDouble(fp[2], "fp[2]"),
            };

            var dirOk = Math.Abs(vdVec[0] - look[0]) < 1e-3 &&
                        Math.Abs(vdVec[1] - look[1]) < 1e-3 &&
                        Math.Abs(vdVec[2] - look[2]) < 1e-3;
            double off, depth, need;
            var kind = ValidationJson.GetOptionalString(want, "kind");
            if (kind is "horizontal" or "horizontal_section")
            {
                var cutZ = ValidationJson.RequireDouble(want!["cut_z_mm"], "want.cut_z_mm");
                off = Math.Abs(cpVec[2] - cutZ);
                depth = Math.Abs(cpVec[2] - fpVec[2]);
                need = cutZ - (string.Equals(ValidationJson.GetOptionalString(want, "fit"), "base", StringComparison.Ordinal) ? zb : ztb);
            }
            else
            {
                off = Math.Abs((cpVec[0] - centre[0]) * vdVec[0] + (cpVec[1] - centre[1]) * vdVec[1] + (cpVec[2] - centre[2]) * vdVec[2]);
                depth = Math.Abs((fpVec[0] - cpVec[0]) * vdVec[0] + (fpVec[1] - cpVec[1]) * vdVec[1] + (fpVec[2] - cpVec[2]) * vdVec[2]);
                need = (look[1] != 0 ? bw : bl) / 2.0;
            }
            var ok = dirOk && off <= 1.0 && depth >= need - 1.0;
            sok &= ok;
            sec[role] = new JsonObject
            {
                ["looking_ok"] = dirOk,
                ["view_direction"] = ValidationJson.DeepClone(vd),
                ["cut_offset_mm"] = ValidationJson.RoundEven(off, 3),
                ["depth_mm"] = ValidationJson.RoundEven(depth, 1),
                ["needed_mm"] = ValidationJson.NumberNode(need),
                ["decision"] = $"{ValidationJson.GetOptionalString(dec, "id")} ({ValidationJson.GetOptionalString(dec, "status")})",
            };
        }
        rules.Add(KzhPadFootingValidator.MakeRule(
            "DOC-SEC-001",
            "sections: looking direction and cut plane per source (1-1 vertical through the centre, 2-2 horizontal)",
            KzhPadFootingValidator.Ok(sok),
            new JsonObject
            {
                ["1-1"] = ValidationJson.DeepClone(KzhPadFootingValidator.FindDecision(decisions, "SEC-1-1")?["value"]),
                ["2-2"] = ValidationJson.DeepClone(KzhPadFootingValidator.FindDecision(decisions, "SEC-2-2")?["value"]),
            },
            sec,
            "view crop box: cut plane at Max.Z (BasisZ = ViewDirection), separate process"));

        // ---------------- dimensions: references, values by direction, unique dimensions
        var mraList = (data["multi_reference_annotations"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        var mraDims = new HashSet<long>();
        foreach (var m in mraList)
        {
            var did = ValidationJson.GetOptionalInt64(m, "dimension_id");
            if (did.HasValue) mraDims.Add(did.Value);
        }
        var allDims = (data["dimensions"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        var dims = new Dictionary<string, List<JsonObject>>(StringComparer.Ordinal);
        foreach (var role in roleOrder)
        {
            var vn = roles[role];
            dims[role] = allDims
                .Where(d => string.Equals(ValidationJson.GetOptionalString(d, "view"), vn, StringComparison.Ordinal) &&
                            !mraDims.Contains(ValidationJson.RequireInt64(d["id"], "dim.id")))
                .ToList();
        }

        string RefKind(JsonObject r)
        {
            var s = ValidationJson.NodeAsString(r["stable"]) ?? "";
            if (s.StartsWith(fuid + ":0:INSTANCE:", StringComparison.Ordinal) && s.EndsWith(":SURFACE", StringComparison.Ordinal))
                return "face";
            var eid = ValidationJson.GetOptionalInt64(r, "element_id");
            if (eid.HasValue && grids.ContainsKey(eid.Value))
                return "grid";
            if (eid.HasValue && rebarIds.Contains(eid.Value))
                return "bar";
            return "other";
        }

        var bad = new JsonArray();
        foreach (var role in roleOrder)
        {
            foreach (var d in dims[role])
            {
                var refs = d["references"] as JsonArray ?? new JsonArray();
                var kinds = new List<string>(refs.Count);
                foreach (var r in refs.OfType<JsonObject>())
                    kinds.Add(RefKind(r));
                if (refs.Count < 2 || kinds.Contains("other"))
                {
                    var kindsArr = new JsonArray();
                    foreach (var k in kinds) kindsArr.Add(k);
                    bad.Add(new JsonObject
                    {
                        ["view"] = roles[role],
                        ["id"] = ValidationJson.DeepClone(d["id"]),
                        ["refs"] = kindsArr,
                    });
                }
            }
        }
        rules.Add(KzhPadFootingValidator.MakeRule(
            "DOC-DIM-001",
            "every dimension has >= 2 references, each a footing face, a grid or a bar of this footing",
            KzhPadFootingValidator.Ok(bad.Count == 0 && dims.Values.Any(l => l.Count > 0)),
            "face/grid/bar references",
            bad.Count > 0 ? bad : JsonValue.Create("all"),
            "Dimension.References (empty reference lists fail)"));

        var halfB = bl / 2.0;
        var halfP = pl / 2.0;
        var req = new List<(string Role, string Axis, List<(double Value, bool ForceFloat)> Vals, string What)>
        {
            ("plan", "x", [(halfB, true), (halfB, true)], "edge-axis-edge"),
            ("plan", "x", [(halfP, true), (halfP, true)], "pedestal-axis-pedestal"),
            ("plan", "x", [(bl, false)], "overall"),
            ("plan", "x", [(pl, false)], "pedestal"),
            ("plan", "y", [(halfB, true), (halfB, true)], "edge-axis-edge"),
            ("plan", "y", [(halfP, true), (halfP, true)], "pedestal-axis-pedestal"),
            ("plan", "y", [(bw, false)], "overall"),
            ("plan", "y", [(pw, false)], "pedestal"),
            ("s11", "x", [(bl, false)], "overall"),
            ("s11", "z", [(bh, false), (ph, false)], "base + pedestal heights"),
            ("s11", "z", [(bh + ph, false)], "total height"),
        };

        var used = new HashSet<long>();
        var dimExp = new JsonArray();
        var miss = new JsonArray();
        foreach (var (role, ax, vals, what) in req)
        {
            JsonObject? hit = null;
            foreach (var d in dims[role])
            {
                var did = ValidationJson.RequireInt64(d["id"], "dim.id");
                if (used.Contains(did) || Axis(d["direction"]) != ax)
                    continue;
                var dv = DimVals(d);
                if (dv.Count != vals.Count)
                    continue;
                var allClose = true;
                for (var i = 0; i < vals.Count; i++)
                {
                    if (!dv[i].HasValue || Math.Abs(dv[i]!.Value - vals[i].Value) > Tol)
                    {
                        allClose = false;
                        break;
                    }
                }
                if (allClose)
                {
                    hit = d;
                    used.Add(did);
                    break;
                }
            }
            dimExp.Add($"{role} {ax} {FormatDimValueList(vals)}");
            if (hit is null)
            {
                var vArr = new JsonArray();
                foreach (var (v, _) in vals) vArr.Add(ValidationJson.NumberNode(v));
                miss.Add(new JsonObject
                {
                    ["view"] = role,
                    ["axis"] = ax,
                    ["values"] = vArr,
                    ["what"] = what,
                    ["dimension_id"] = null,
                });
            }
        }
        rules.Add(KzhPadFootingValidator.MakeRule(
            "DOC-DIM-002",
            "required dimension chains per view and direction (each matched by a distinct dimension)",
            KzhPadFootingValidator.Ok(miss.Count == 0),
            dimExp,
            new JsonObject { ["missing"] = miss },
            "dimension direction + segment values; source decision PLAN-DIMS"));

        var reinfList = ValidationJson.RequireArray(inp["reinforcement_approved_c230968"], "reinforcement_approved_c230968")
            .OfType<JsonObject>().ToList();
        var qMesh = reinfList.First(q => string.Equals(ValidationJson.GetOptionalString(q, "role"), "base_mesh_xy", StringComparison.Ordinal));
        var covers = ValidationJson.RequireObject(inp["covers_mm"], "input.covers_mm");
        var edge = ValidationJson.RequireDouble(covers["base_edge_bar_offset"], "base_edge_bar_offset");
        var meshQty = ValidationJson.RequireInt64(qMesh["qty"], "q_mesh.qty");
        var meshStep = ValidationJson.RequireDouble(qMesh["step_mm"], "q_mesh.step_mm");
        var span = (meshQty / 2 - 1) * meshStep;

        var extNeed = new List<(string Role, string Axis, double[] Vals)>
        {
            ("plan_rb", "x", [edge, span, edge]),
            ("plan_rb", "y", [edge, span, edge]),
        };
        var rowsDec = KzhPadFootingValidator.FindDecision(decisions, "VERT-ROWS")?["value"] as JsonObject;
        if (ValidationJson.IsTruthy(rowsDec))
        {
            var perRow = ValidationJson.RequireInt64(rowsDec!["per_row"], "VERT-ROWS.per_row");
            var rowStep = ValidationJson.RequireDouble(rowsDec["step_mm"], "VERT-ROWS.step_mm");
            var rowOff = ValidationJson.RequireDouble(rowsDec["row_axis_offset_mm"], "VERT-ROWS.row_axis_offset_mm");
            var normalTo = ValidationJson.RequireString(rowsDec["rows_on_faces_normal_to"], "VERT-ROWS.rows_on_faces_normal_to");
            var vspan = (perRow - 1) * rowStep;
            extNeed.Add(("s22", normalTo == "x" ? "y" : "x", [rowOff, vspan, rowOff]));
        }

        var extNeedJson = new JsonArray();
        var extResJson = new JsonArray();
        var extAllOk = true;
        string[] wantRefKinds = ["face", "bar", "bar", "face"];
        foreach (var (role, ax, vals) in extNeed)
        {
            JsonObject? hit = null;
            foreach (var d in dims[role])
            {
                var did = ValidationJson.RequireInt64(d["id"], "dim.id");
                if (used.Contains(did) || Axis(d["direction"]) != ax)
                    continue;
                var dv = DimVals(d);
                if (dv.Count != 3 ||
                    !dv[0].HasValue || Math.Abs(dv[0]!.Value - vals[0]) > Tol ||
                    !dv[1].HasValue || Math.Abs(dv[1]!.Value - vals[1]) > Tol ||
                    !dv[2].HasValue || Math.Abs(dv[2]!.Value - vals[2]) > Tol)
                {
                    continue;
                }
                var refs = d["references"] as JsonArray ?? new JsonArray();
                if (refs.Count != 4)
                    continue;
                var refMatch = true;
                for (var i = 0; i < 4; i++)
                {
                    if (refs[i] is not JsonObject ro || RefKind(ro) != wantRefKinds[i])
                    {
                        refMatch = false;
                        break;
                    }
                }
                if (refMatch)
                {
                    hit = d;
                    used.Add(did);
                    break;
                }
            }
            var vArr1 = new JsonArray();
            var vArr2 = new JsonArray();
            foreach (var v in vals)
            {
                vArr1.Add(ValidationJson.NumberNode(v));
                vArr2.Add(ValidationJson.NumberNode(v));
            }
            extNeedJson.Add(new JsonArray { role, ax, vArr1 });
            extResJson.Add(new JsonObject
            {
                ["view"] = role,
                ["axis"] = ax,
                ["values"] = vArr2,
                ["dimension_id"] = hit is not null ? ValidationJson.DeepClone(hit["id"]) : null,
            });
            if (hit is null) extAllOk = false;
        }
        rules.Add(KzhPadFootingValidator.MakeRule(
            "DOC-DIM-003",
            "rebar extent chains face | outer bar | outer bar | face (e.g. 50 | 2600 | 50)",
            KzhPadFootingValidator.Ok(extAllOk),
            extNeedJson,
            extResJson,
            "dimension references to faces and bars"));

        // ---------------- spot elevations: exact values, sign, face, no duplicates, no leader
        var spots = (data["spot_dimensions"] as JsonArray ?? new JsonArray())
            .OfType<JsonObject>()
            .Where(s => string.Equals(ValidationJson.GetOptionalString(s, "view"), roles["s11"], StringComparison.Ordinal))
            .ToList();
        long[] wantZ = [ztp, ztb, zb];
        var sres = new JsonArray();
        var sok2 = true;
        foreach (var z in wantZ)
        {
            var hits = spots
                .Where(s => s["origin"] is JsonArray orig && orig.Count >= 3 &&
                            ValidationJson.TryGetDouble(orig[2], out var oz) && Math.Abs(oz - z) <= Tol)
                .ToList();
            var txtList = new List<string?>();
            var numList = new List<double?>();
            foreach (var s in hits)
            {
                var t = ValidationJson.GetOptionalString(s, "value_text");
                txtList.Add(t);
                double? nv;
                if (!string.IsNullOrEmpty(t))
                {
                    nv = ValidationJson.ParseNumber(t);
                }
                else if (ValidationJson.GetOptionalDouble(s, "value_m") is double vm)
                {
                    nv = ValidationJson.RoundEven(vm, 6);
                }
                else
                {
                    var oz = ValidationJson.RequireDouble((s["origin"] as JsonArray)![2], "spot.origin[2]");
                    nv = ValidationJson.RoundEven(oz / 1000.0, 6);
                }
                numList.Add(nv);
            }
            var lead = hits.Count > 0 ? (txtList[0] ?? "").Trim() : "";
            lead = lead.Length > 0 ? lead[..1] : "";
            bool signOk;
            if (hits.Count > 0 && txtList[0] is null)
                signOk = true;
            else if (z < 0)
                signOk = "-−".Contains(lead, StringComparison.Ordinal);
            else if (z > 0)
                signOk = "+".Contains(lead, StringComparison.Ordinal);
            else
                signOk = "±0".Contains(lead, StringComparison.Ordinal);

            var valOk = hits.Count == 1 && numList[0].HasValue &&
                        Math.Abs(numList[0]!.Value - z / 1000.0) < 1e-6 &&
                        (txtList[0] is null || signOk);
            var refOk = hits.Count == 1 &&
                        (hits[0]["references"] as JsonArray ?? new JsonArray())
                        .OfType<JsonObject>()
                        .Any(r => ValidationJson.GetOptionalInt64(r, "element_id") == fId);
            var leadOk = hits.Count == 1 && ValidationJson.GetOptionalBool(hits[0], "has_leader") == false;
            sok2 &= valOk && refOk && leadOk;

            var txtArr = new JsonArray();
            foreach (var t in txtList) txtArr.Add(t is null ? null : JsonValue.Create(t));
            var numArr = new JsonArray();
            foreach (var nv in numList) numArr.Add(nv.HasValue ? JsonValue.Create(nv.Value) : null);
            sres.Add(new JsonObject
            {
                ["z_mm"] = z,
                ["count"] = hits.Count,
                ["text"] = txtArr,
                ["value_m"] = numArr,
                ["value_sign_ok"] = valOk,
                ["references_footing"] = refOk,
                ["no_leader"] = leadOk,
            });
        }
        var wantZExp = new JsonArray();
        foreach (var z in wantZ) wantZExp.Add(z / 1000.0);
        rules.Add(KzhPadFootingValidator.MakeRule(
            "DOC-SPOT-001",
            "section 1-1: exactly one native spot elevation per footing level (pedestal top, base top, base bottom), signed, on the footing, no leader",
            KzhPadFootingValidator.Ok(sok2 && spots.Count == 3),
            wantZExp,
            new JsonObject { ["spots"] = sres, ["total_in_view"] = spots.Count },
            "SpotDimension value text, origin, references"));

        // ---------------- multi-rebar annotations: each set, its interval count, step and direction
        var dimsById = new Dictionary<long, JsonObject>();
        foreach (var d in allDims)
            dimsById[ValidationJson.RequireInt64(d["id"], "dim.id")] = d;

        var mres = new JsonArray();
        var mresAllOk = true;
        var mresCount = 0;
        var mraOkPositions = new List<string?>();
        foreach (var r in rebarList)
        {
            var rid = ValidationJson.RequireInt64(r["id"], "rebar.id");
            var qty = ValidationJson.RequireInt64(r["quantity"], "rebar.quantity");
            if (!rebarIds.Contains(rid) || qty < 2)
                continue;
            JsonObject? found = null;
            var foundOk = false;
            foreach (var m in mraList)
            {
                var mv = ValidationJson.GetOptionalString(m, "view");
                if (mv is null || !roleNameSet.Contains(mv))
                    continue;
                var did = ValidationJson.GetOptionalInt64(m, "dimension_id");
                if (!did.HasValue || !dimsById.TryGetValue(did.Value, out var d))
                    d = new JsonObject();
                var refs = d["references"] as JsonArray ?? new JsonArray();
                var refElIds = new HashSet<long?>();
                foreach (var x in refs.OfType<JsonObject>())
                    refElIds.Add(ValidationJson.GetOptionalInt64(x, "element_id"));
                if (refElIds.Count != 1 || !refElIds.Contains(rid))
                    continue;

                var seg = DimVals(d);
                var step = ValidationJson.GetOptionalDouble(r, "max_spacing_mm");
                var roundedVals = seg.Where(v => v.HasValue).Select(v => ValidationJson.RoundEven(v!.Value, 1)).Distinct().OrderBy(v => v).ToList();
                var valsArr = new JsonArray();
                foreach (var rv in roundedVals) valsArr.Add(rv);
                foundOk = refs.Count == qty && seg.Count == qty - 1 &&
                          (!step.HasValue || (roundedVals.Count == 1 && Math.Abs(roundedVals[0] - ValidationJson.RoundEven(step.Value, 1)) < 1e-9));
                found = new JsonObject
                {
                    ["view"] = mv,
                    ["references"] = refs.Count,
                    ["segments"] = seg.Count,
                    ["values"] = valsArr,
                    ["axis"] = Axis(d["direction"]),
                    ["ok"] = foundOk,
                };
                if (foundOk)
                    break;
            }
            posOf.TryGetValue(rid, out var rPos);
            mres.Add(new JsonObject
            {
                ["set"] = rid,
                ["pos"] = rPos is null ? null : JsonValue.Create(rPos),
                ["bars"] = qty,
                ["annotation"] = found,
            });
            mresCount++;
            if (!foundOk) mresAllOk = false;
            else mraOkPositions.Add(rPos);
        }
        rules.Add(KzhPadFootingValidator.MakeRule(
            "DOC-MRA-001",
            "every rebar set has a native multi-rebar annotation referencing exactly its bars (intervals = bars - 1, step)",
            KzhPadFootingValidator.Ok(mresCount > 0 && mresAllOk),
            "one per set",
            mres,
            "MultiReferenceAnnotation dimension references and segments"));

        var tagged = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var tagsList = (data["tags"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        foreach (var t in tagsList)
        {
            var tv = ValidationJson.GetOptionalString(t, "view");
            if (tv is null || !roleNameSet.Contains(tv))
                continue;
            foreach (var eNode in t["tagged"] as JsonArray ?? new JsonArray())
            {
                if (ValidationJson.TryGetInt64(eNode, out var eid) && posOf.TryGetValue(eid, out var pName) && pName is not null)
                {
                    if (!tagged.TryGetValue(pName, out var sSet)) { sSet = new HashSet<string>(StringComparer.Ordinal); tagged[pName] = sSet; }
                    sSet.Add("tag");
                }
            }
        }
        foreach (var pName in mraOkPositions)
        {
            if (pName is null) continue;
            if (!tagged.TryGetValue(pName, out var sSet)) { sSet = new HashSet<string>(StringComparer.Ordinal); tagged[pName] = sSet; }
            sSet.Add("mra");
        }
        var needPos = reinfList.Select(q => ValidationJson.RequireString(q["pos"], "reinf.pos")).Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToList();
        var needPosArr = new JsonArray();
        foreach (var np in needPos) needPosArr.Add(np);
        var taggedObj = new JsonObject();
        foreach (var kv in tagged.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            var a = new JsonArray();
            foreach (var v in kv.Value.OrderBy(s => s, StringComparer.Ordinal)) a.Add(v);
            taggedObj[kv.Key] = a;
        }
        rules.Add(KzhPadFootingValidator.MakeRule(
            "DOC-POS-001",
            "every position is annotated natively (tag or multi-rebar annotation)",
            KzhPadFootingValidator.Ok(needPos.All(p => tagged.ContainsKey(p))),
            needPosArr,
            taggedObj,
            "tags + validated MRAs"));

        var ft = tagsList
            .Where(t => string.Equals(ValidationJson.GetOptionalString(t, "view"), roles["plan"], StringComparison.Ordinal) &&
                        (t["tagged"] as JsonArray ?? new JsonArray()).Any(x => ValidationJson.TryGetInt64(x, out var eid) && eid == fId))
            .ToList();
        var ftTexts = new JsonArray();
        foreach (var t in ft) ftTexts.Add(ValidationJson.DeepClone(t["text"]));
        rules.Add(KzhPadFootingValidator.MakeRule(
            "DOC-TAG-001",
            "native footing tag in the formwork plan shows the mark",
            KzhPadFootingValidator.Ok(ft.Any(t => string.Equals(ValidationJson.GetOptionalString(t, "text"), mark, StringComparison.Ordinal))),
            mark,
            ftTexts,
            "IndependentTag"));

        var allowedNotes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var an in names["allowed_text_notes"] as JsonArray ?? new JsonArray())
        {
            var s = ValidationJson.NodeAsString(an);
            if (s is not null) allowedNotes.Add(s);
        }
        var dcByView = data["detail_curves_by_view"] as JsonObject ?? new JsonObject();
        var imitObj = new JsonObject();
        var anyImit = false;
        foreach (var role in roleOrder)
        {
            var vn = roles[role];
            var cnt = ValidationJson.GetOptionalInt64(dcByView, vn) ?? 0;
            imitObj[vn] = cnt;
            if (cnt != 0) anyImit = true;
        }
        var badNotes = (data["text_notes"] as JsonArray ?? new JsonArray())
            .OfType<JsonObject>()
            .Where(t =>
            {
                var tv = ValidationJson.GetOptionalString(t, "view");
                var tx = ValidationJson.GetOptionalString(t, "text") ?? "";
                return tv is not null && roleNameSet.Contains(tv) && !allowedNotes.Contains(tx);
            })
            .ToList();
        var allowedNotesArr = new JsonArray();
        foreach (var an in allowedNotes.OrderBy(s => s, StringComparer.Ordinal)) allowedNotesArr.Add(an);
        var badNotesArr = new JsonArray();
        foreach (var tn in badNotes) badNotesArr.Add(ValidationJson.DeepClone(tn["text"]));
        rules.Add(KzhPadFootingValidator.MakeRule(
            "DOC-IMIT-001",
            "no detail lines or unapproved text notes in the drawing views",
            KzhPadFootingValidator.Ok(!anyImit && badNotes.Count == 0),
            new JsonObject { ["detail_curves"] = 0, ["allowed_notes"] = allowedNotesArr },
            new JsonObject { ["detail_curves"] = imitObj, ["text_notes"] = badNotesArr },
            "view-specific curves and text notes"));

        // ---------------- rebar plan content: only the base mesh is shown (pedestal sets hidden)
        views.TryGetValue(roles["plan_rb"], out var vrb);
        var ped = new List<long>();
        foreach (var r in rebarList)
        {
            var rid = ValidationJson.RequireInt64(r["id"], "rebar.id");
            if (!rebarIds.Contains(rid)) continue;
            posOf.TryGetValue(rid, out var rPos);
            var rl = reinfList.FirstOrDefault(q => string.Equals(ValidationJson.GetOptionalString(q, "pos"), rPos, StringComparison.Ordinal));
            var roleStr = ValidationJson.GetOptionalString(rl, "role");
            if (roleStr is "pedestal_vertical" or "pedestal_transverse_straight")
                ped.Add(rid);
        }
        ped.Sort();
        var hiddenNode = vrb?["hidden_rebar_ids"];
        if (hiddenNode is null)
        {
            var pedArr = new JsonArray();
            foreach (var p in ped) pedArr.Add(p);
            rules.Add(KzhPadFootingValidator.MakeRule(
                "DOC-RBPLAN-001",
                "rebar plan shows only the base mesh (pedestal bars hidden)",
                "UNKNOWN",
                pedArr,
                null,
                "snapshot without per-view hidden rebar (collector before B2.1 run 4)"));
        }
        else
        {
            var hiddenSet = new HashSet<long>();
            foreach (var h in hiddenNode as JsonArray ?? new JsonArray())
            {
                if (ValidationJson.TryGetInt64(h, out var hid)) hiddenSet.Add(hid);
            }
            var shown = ped.Where(i => !hiddenSet.Contains(i)).ToList();
            var pedArr = new JsonArray();
            foreach (var p in ped) pedArr.Add(p);
            var shownArr = new JsonArray();
            foreach (var s in shown) shownArr.Add(s);
            rules.Add(KzhPadFootingValidator.MakeRule(
                "DOC-RBPLAN-001",
                "rebar plan shows only the base mesh (pedestal bars hidden)",
                KzhPadFootingValidator.Ok(shown.Count == 0),
                new JsonObject { ["hidden"] = pedArr },
                new JsonObject { ["pedestal_sets_visible"] = shownArr },
                "Element.IsHidden(view) per rebar set"));
        }

        // ---------------- grid heads outside every dimension chain, free ends just beyond the contour (paper distances)
        var docCfg = profile["documentation"] as JsonObject;
        var pc = docCfg?["print_checks"] as JsonObject;
        var gClear = ValidationJson.GetOptionalDouble(pc, "grid_head_clear_mm") ?? 3.0;
        var gOver = ValidationJson.GetOptionalDouble(pc, "grid_free_end_overhang_max_mm") ?? 6.0;
        var vertsArr = (f["solid_mesh"] as JsonObject)?["vertices_mm"] as JsonArray;
        var verts = new List<(double X, double Y)>();
        if (vertsArr is not null)
        {
            foreach (var vItem in vertsArr.OfType<JsonArray>())
            {
                if (vItem.Count >= 2)
                    verts.Add((ValidationJson.RequireDouble(vItem[0], "v[0]"), ValidationJson.RequireDouble(vItem[1], "v[1]")));
            }
        }
        var gres = new JsonArray();
        var gok = true;
        var gseen = false;
        foreach (var role in new[] { "plan", "plan_rb" })
        {
            var vn = roles[role];
            var vi = vinfoMap[role];
            if (vi is null || verts.Count == 0)
                continue;
            var sc = ValidationJson.RequireDouble(vi["scale"], "vi.scale");
            var boxes = allDims
                .Where(d => string.Equals(ValidationJson.GetOptionalString(d, "view"), vn, StringComparison.Ordinal) &&
                            ValidationJson.IsTruthy(d["bbox_view"]))
                .Select(d => ValidationJson.RequireObject(d["bbox_view"], "dim.bbox_view"))
                .ToList();
            foreach (var g in gridList)
            {
                var iv = (g["in_views"] as JsonArray ?? new JsonArray())
                    .OfType<JsonObject>()
                    .FirstOrDefault(x => string.Equals(ValidationJson.GetOptionalString(x, "view"), vn, StringComparison.Ordinal) &&
                                         x.ContainsKey("start"));
                if (iv is null || ValidationJson.IsTruthy(iv["hidden"]))
                    continue;
                gseen = true;
                var oArr = ValidationJson.RequireArray(iv["start"], "grid.start");
                var eArr = ValidationJson.RequireArray(iv["end"], "grid.end");
                var ox = ValidationJson.RequireDouble(oArr[0], "o[0]");
                var oy = ValidationJson.RequireDouble(oArr[1], "o[1]");
                var ex = ValidationJson.RequireDouble(eArr[0], "e[0]");
                var ey = ValidationJson.RequireDouble(eArr[1], "e[1]");
                var len = Math.Sqrt((ex - ox) * (ex - ox) + (ey - oy) * (ey - oy));
                var ux = (ex - ox) / len;
                var uy = (ey - oy) / len;

                double Proj(double px, double py) => (px - ox) * ux + (py - oy) * uy;

                var dts = new List<double>();
                foreach (var b in boxes)
                {
                    var bmn = ValidationJson.RequireArray(b["min"], "bbox.min");
                    var bmx = ValidationJson.RequireArray(b["max"], "bbox.max");
                    var x0 = ValidationJson.RequireDouble(bmn[0], "min[0]");
                    var y0 = ValidationJson.RequireDouble(bmn[1], "min[1]");
                    var x1 = ValidationJson.RequireDouble(bmx[0], "max[0]");
                    var y1 = ValidationJson.RequireDouble(bmx[1], "max[1]");
                    dts.Add(Proj(x0, y0));
                    dts.Add(Proj(x1, y1));
                    dts.Add(Proj(x0, y1));
                    dts.Add(Proj(x1, y0));
                }
                var cts = verts.Select(v => Proj(v.X, v.Y)).ToList();
                var allTs = dts.Concat(cts).ToList();

                var endsArr = new JsonArray();
                (string Name, double T, bool Head, int Side)[] endSpecs =
                [
                    ("start", 0.0, ValidationJson.IsTruthy(iv["head_start"]), -1),
                    ("end", len, ValidationJson.IsTruthy(iv["head_end"]), 1),
                ];
                foreach (var (endName, t, head, side) in endSpecs)
                {
                    bool ok;
                    if (head)
                    {
                        var extreme = side > 0 ? allTs.Max() : allTs.Min();
                        var lim = extreme + side * gClear * sc;
                        ok = (t - lim) * side >= -Tol;
                        endsArr.Add(new JsonObject
                        {
                            ["end"] = endName,
                            ["head"] = true,
                            ["beyond_last_dimension_mm_paper"] = ValidationJson.RoundEven(((t - extreme) * side) / sc, 2),
                            ["ok"] = ok,
                        });
                    }
                    else
                    {
                        var extreme = side > 0 ? cts.Max() : cts.Min();
                        var beyond = (t - extreme) * side;
                        ok = -Tol <= beyond && beyond <= gOver * sc + Tol;
                        endsArr.Add(new JsonObject
                        {
                            ["end"] = endName,
                            ["head"] = false,
                            ["beyond_contour_mm_paper"] = ValidationJson.RoundEven(beyond / sc, 2),
                            ["ok"] = ok,
                        });
                    }
                    gok &= ok;
                }
                gres.Add(new JsonObject
                {
                    ["view"] = role,
                    ["grid"] = ValidationJson.DeepClone(g["name"]),
                    ["ends"] = endsArr,
                });
            }
        }
        rules.Add(KzhPadFootingValidator.MakeRule(
            "DOC-GRID-001",
            $"plan grids: heads >= {ValidationJson.FormatDiameter(gClear)} mm (paper) beyond every dimension, free ends <= {ValidationJson.FormatDiameter(gOver)} mm beyond the contour",
            gseen ? KzhPadFootingValidator.Ok(gok) : "UNKNOWN",
            new JsonObject { ["clear_mm"] = ValidationJson.NumberNode(gClear), ["free_end_max_mm"] = ValidationJson.NumberNode(gOver) },
            gres.Count > 0 ? gres : JsonValue.Create("collector without view-specific grid extents"),
            "collector grids.in_views + dimensions.bbox_view, footing mesh"));

        // ---------------- sheet
        var sheet = sheets.FirstOrDefault(s => string.Equals(ValidationJson.GetOptionalString(s, "number"), sheetName, StringComparison.Ordinal));
        var tbp = ValidationJson.RequireObject(ValidationJson.RequireObject(profile["documentation"], "documentation")["title_block"], "title_block");
        var fmt = names["format"] as JsonObject ?? new JsonObject { ["a"] = 2, ["multiplicity"] = 1, ["portrait"] = false };
        var fmtA = (int)ValidationJson.RequireInt64(fmt["a"], "format.a");
        var fmtMult = (int)(ValidationJson.GetOptionalInt64(fmt, "multiplicity") ?? 1);
        var fmtPort = ValidationJson.IsTruthy(fmt["portrait"]);
        var (expW, expH) = SheetFrameReference.FrameSize(fmtA, fmtMult, fmtPort);
        if (sheet is null)
        {
            rules.Add(KzhPadFootingValidator.MakeRule("SHEET-001", "sheet exists", "FAIL", sheetName, null, "collector.sheets"));
        }
        else
        {
            var tbBboxArr = sheet["titleblock_bbox"] as JsonArray;
            var tb = tbBboxArr is not null && tbBboxArr.Count > 0 ? tbBboxArr[0] as JsonObject : null;
            double[]? size = null;
            if (tb is not null)
            {
                var tbMin = ValidationJson.RequireArray(tb["min"], "tb.min");
                var tbMax = ValidationJson.RequireArray(tb["max"], "tb.max");
                size =
                [
                    ValidationJson.RoundEven(ValidationJson.RequireDouble(tbMax[0], "tb.max[0]") - ValidationJson.RequireDouble(tbMin[0], "tb.min[0]"), 1),
                    ValidationJson.RoundEven(ValidationJson.RequireDouble(tbMax[1], "tb.max[1]") - ValidationJson.RequireDouble(tbMin[1], "tb.min[1]"), 1),
                ];
            }
            var tbn = (sheet["titleblocks"] as JsonArray ?? new JsonArray()).Select(ValidationJson.NodeAsString).ToList();
            var wantTb = $"{ValidationJson.RequireString(tbp["family"], "tbp.family")}: {ValidationJson.RequireString(tbp["type"], "tbp.type")}";
            var paramsObj = sheet["titleblock_params"] as JsonObject ?? new JsonObject();
            var fp = tbp["format_parameters"] as JsonObject ?? new JsonObject();
            var keyA = ValidationJson.GetOptionalString(fp, "format_a") ?? "Формат А";
            var keyMult = ValidationJson.GetOptionalString(fp, "multiplicity") ?? "Кратность";
            var keyPort = ValidationJson.GetOptionalString(fp, "portrait") ?? "Книжная ориентация";

            var pA = ValidationJson.GetOptionalInt64(paramsObj, keyA);
            var pMult = paramsObj.ContainsKey(keyMult) ? ValidationJson.GetOptionalInt64(paramsObj, keyMult) : 1;
            var pPort = paramsObj.ContainsKey(keyPort) && ValidationJson.IsTruthy(paramsObj[keyPort]);

            var ok1 = tb is not null &&
                      tbn.Count == 1 && string.Equals(tbn[0], wantTb, StringComparison.Ordinal) &&
                      size is not null && Math.Abs(size[0] - expW) <= 1.0 && Math.Abs(size[1] - expH) <= 1.0 &&
                      pA == fmtA && pMult == fmtMult && pPort == fmtPort;

            var tbnArr = new JsonArray();
            foreach (var x in tbn) tbnArr.Add(x is null ? null : JsonValue.Create(x));
            JsonNode? sizeNode = size is null ? null : new JsonArray { size[0], size[1] };
            rules.Add(KzhPadFootingValidator.MakeRule(
                "SHEET-001",
                "exactly one title block of the profile, frame size of the requested format (GOST 2.301)",
                KzhPadFootingValidator.Ok(ok1),
                new JsonObject
                {
                    ["title_block"] = wantTb,
                    ["format"] = ValidationJson.DeepClone(fmt),
                    ["size"] = new JsonArray { ValidationJson.NumberNode(expW), ValidationJson.NumberNode(expH) },
                },
                new JsonObject
                {
                    ["title_blocks"] = tbnArr,
                    ["size"] = sizeNode,
                    ["params"] = ValidationJson.DeepClone(paramsObj),
                },
                "collector.sheets + sheet_format.frame_size"));

            var keepRects = new List<double[]>();
            if (names["keep_out_from_frame_ll_mm"] is JsonArray customKeep && customKeep.Count > 0)
            {
                foreach (var k in customKeep.OfType<JsonArray>())
                {
                    keepRects.Add([
                        ValidationJson.RequireDouble(k[0], "k[0]"),
                        ValidationJson.RequireDouble(k[1], "k[1]"),
                        ValidationJson.RequireDouble(k[2], "k[2]"),
                        ValidationJson.RequireDouble(k[3], "k[3]"),
                    ]);
                }
            }
            else if (size is not null)
            {
                foreach (var rect in SheetFrameReference.KeepOuts(size[0], size[1], tbp))
                    keepRects.Add([rect.X0, rect.Y0, rect.X1, rect.Y1]);
            }

            var sheetBoxes = new List<(string Name, double[]? Min, double[]? Max)>();
            var sheetVps = (sheet["viewports"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
            foreach (var vp in sheetVps)
            {
                var omn = ValidationJson.RequireArray(vp["outline_min"], "vp.outline_min");
                var omx = ValidationJson.RequireArray(vp["outline_max"], "vp.outline_max");
                var mn = new[] { ValidationJson.RequireDouble(omn[0], "mn0"), ValidationJson.RequireDouble(omn[1], "mn1") };
                var mx = new[] { ValidationJson.RequireDouble(omx[0], "mx0"), ValidationJson.RequireDouble(omx[1], "mx1") };
                if (vp["label_outline"] is JsonObject lab)
                {
                    var lmn = ValidationJson.RequireArray(lab["min"], "lab.min");
                    var lmx = ValidationJson.RequireArray(lab["max"], "lab.max");
                    mn[0] = Math.Min(mn[0], ValidationJson.RequireDouble(lmn[0], "lmn0"));
                    mn[1] = Math.Min(mn[1], ValidationJson.RequireDouble(lmn[1], "lmn1"));
                    mx[0] = Math.Max(mx[0], ValidationJson.RequireDouble(lmx[0], "lmx0"));
                    mx[1] = Math.Max(mx[1], ValidationJson.RequireDouble(lmx[1], "lmx1"));
                }
                sheetBoxes.Add((ValidationJson.RequireString(vp["view"], "vp.view"), mn, mx));
            }
            var sheetScheds = (sheet["schedules"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
            foreach (var s in sheetScheds)
            {
                var bb = s["bbox"] as JsonObject;
                double[]? mn = bb?["min"] is JsonArray bmn && bmn.Count >= 2
                    ? [ValidationJson.RequireDouble(bmn[0], "smin0"), ValidationJson.RequireDouble(bmn[1], "smin1")]
                    : null;
                double[]? mx = bb?["max"] is JsonArray bmx && bmx.Count >= 2
                    ? [ValidationJson.RequireDouble(bmx[0], "smax0"), ValidationJson.RequireDouble(bmx[1], "smax1")]
                    : null;
                sheetBoxes.Add((ValidationJson.RequireString(s["schedule"], "s.schedule"), mn, mx));
            }
            double[]? tbMinPt = null, tbMaxPt = null;
            if (tb is not null)
            {
                var tmn = ValidationJson.RequireArray(tb["min"], "tb.min");
                var tmx = ValidationJson.RequireArray(tb["max"], "tb.max");
                tbMinPt = [ValidationJson.RequireDouble(tmn[0], "tmn0"), ValidationJson.RequireDouble(tmn[1], "tmn1")];
                tbMaxPt = [ValidationJson.RequireDouble(tmx[0], "tmx0"), ValidationJson.RequireDouble(tmx[1], "tmx1")];
                for (var i = 0; i < keepRects.Count; i++)
                {
                    var k = keepRects[i];
                    sheetBoxes.Add(($"reserved#{i}", [tbMinPt[0] + k[0], tbMinPt[1] + k[1]], [tbMinPt[0] + k[2], tbMinPt[1] + k[3]]));
                }
            }

            var inside = tbMinPt is not null && tbMaxPt is not null && sheetBoxes.All(b =>
                b.Min is not null && b.Max is not null &&
                tbMinPt[0] - Tol <= b.Min[0] && tbMinPt[1] - Tol <= b.Min[1] &&
                b.Max[0] <= tbMaxPt[0] + Tol && b.Max[1] <= tbMaxPt[1] + Tol);

            var overlaps = new JsonArray();
            for (var i = 0; i < sheetBoxes.Count; i++)
            {
                var a = sheetBoxes[i];
                for (var j = i + 1; j < sheetBoxes.Count; j++)
                {
                    var b = sheetBoxes[j];
                    if (a.Name.StartsWith("reserved#", StringComparison.Ordinal) && b.Name.StartsWith("reserved#", StringComparison.Ordinal))
                        continue;
                    if (a.Min is not null && a.Max is not null && b.Min is not null && b.Max is not null &&
                        a.Min[0] < b.Max[0] - Tol && b.Min[0] < a.Max[0] - Tol &&
                        a.Min[1] < b.Max[1] - Tol && b.Min[1] < a.Max[1] - Tol)
                    {
                        overlaps.Add(new JsonArray { a.Name, b.Name });
                    }
                }
            }

            var placed = sheetVps.Select(vp => ValidationJson.RequireString(vp["view"], "vp.view")).OrderBy(s => s, StringComparer.Ordinal).ToList();
            var schedNames = sheetScheds.Select(s => ValidationJson.RequireString(s["schedule"], "s.schedule")).OrderBy(s => s, StringComparer.Ordinal).ToList();
            var wantScheds = new[] { ValidationJson.GetOptionalString(names, "spec"), ValidationJson.GetOptionalString(names, "materials"), ValidationJson.GetOptionalString(names, "vrs") }
                .Where(x => !string.IsNullOrEmpty(x))
                .Select(x => x!)
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToList();
            var wantViewsSorted = roles.Values.OrderBy(s => s, StringComparer.Ordinal).ToList();
            var ok2 = inside && overlaps.Count == 0 && placed.SequenceEqual(wantViewsSorted, StringComparer.Ordinal) && schedNames.SequenceEqual(wantScheds, StringComparer.Ordinal);

            var wvArr = new JsonArray(); foreach (var x in wantViewsSorted) wvArr.Add(x);
            var wsArr = new JsonArray(); foreach (var x in wantScheds) wsArr.Add(x);
            var plArr = new JsonArray(); foreach (var x in placed) plArr.Add(x);
            var scArr = new JsonArray(); foreach (var x in schedNames) scArr.Add(x);
            rules.Add(KzhPadFootingValidator.MakeRule(
                "SHEET-002",
                "exactly the role views and the schedules on the sheet, inside the frame, no overlaps (incl. view titles, stamp and margins)",
                KzhPadFootingValidator.Ok(ok2),
                new JsonObject { ["views"] = wvArr, ["schedules"] = wsArr },
                new JsonObject { ["placed"] = plArr, ["schedules"] = scArr, ["inside"] = inside, ["overlaps"] = overlaps },
                "viewport + label outlines, schedule boxes, reserved areas"));

            var dn = new JsonObject();
            var dnMap = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var vp in sheetVps)
            {
                var vName = ValidationJson.RequireString(vp["view"], "vp.view");
                var dnum = ValidationJson.GetOptionalString(vp, "detail_number");
                dn[vName] = dnum is null ? null : JsonValue.Create(dnum);
                dnMap[vName] = dnum;
            }
            var ok3 = dnMap.TryGetValue(roles["s11"], out var dn1) && dn1 == "1" &&
                      dnMap.TryGetValue(roles["s22"], out var dn2) && dn2 == "2";
            rules.Add(KzhPadFootingValidator.MakeRule(
                "SHEET-003",
                "section viewports numbered 1 and 2 (section heads)",
                KzhPadFootingValidator.Ok(ok3),
                new JsonObject { [roles["s11"]] = "1", [roles["s22"]] = "2" },
                dn,
                "VIEWPORT_DETAIL_NUMBER"));
        }

        var pn = (ValidationJson.GetOptionalString(data, "project_name") ?? "").Trim();
        var tbStatus = string.IsNullOrEmpty(pn)
            ? "UNKNOWN"
            : (pn.Contains(mark, StringComparison.Ordinal) && !pn.Contains("QA-A-PLUS-01", StringComparison.Ordinal) ? "PASS" : "FAIL");
        rules.Add(KzhPadFootingValidator.MakeRule(
            "DOC-TB-001",
            "title block project field names the object (empty -> UNKNOWN, foreign -> FAIL)",
            tbStatus,
            $"contains '{mark}'",
            pn,
            "Project Information"));

        // ---------------- ВРС: semantic columns, values, class, marks
        var vrsName = ValidationJson.GetOptionalString(names, "vrs");
        JsonObject? vrs = null;
        if (!string.IsNullOrEmpty(vrsName))
        {
            vrs = (data["schedules"] as JsonArray ?? new JsonArray())
                .OfType<JsonObject>()
                .FirstOrDefault(s => string.Equals(ValidationJson.GetOptionalString(s, "name"), vrsName, StringComparison.Ordinal));
        }
        var (vrsStatus, vrsDetail) = CheckVrs(inp, vrs, mark);
        rules.Add(KzhPadFootingValidator.MakeRule(
            "DOC-VRS-001",
            "native ВРС: class/diameter columns of the input class, values per diameter, class total and grand total = input; no other class, no other mark",
            vrsStatus,
            ValidationJson.DeepClone(inp["steel_consumption_vrs_kg"]),
            vrsDetail,
            "schedule visible fields mapped to columns; values compared at the input precision (0.1 kg)"));

        // ---------------- ВРС completeness against the model's actual rebar (KR-02, template-neutral, blocking)
        if (profile["vrs_scheme"] is JsonObject vrsScheme && vrsScheme.Count > 0)
        {
            var profileId = ValidationJson.GetOptionalString(profile, "profile_id") ?? ValidationJson.GetOptionalString(profile, "id") ?? "";
            var bars = VrsCompletenessValidator.BarsFromCollector(snap, vrsScheme);
            var crep = VrsCompletenessValidator.Check(bars, vrs, mark, vrsScheme, profileId: profileId);
            var cRuleMap = new JsonObject();
            foreach (var r in (crep["rules"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                cRuleMap[ValidationJson.RequireString(r["rule"], "vrs.rule")] = ValidationJson.DeepClone(r["status"]);
            rules.Add(KzhPadFootingValidator.MakeRule(
                "DOC-VRS-002",
                "ВРС complete for the model's rebar: every class/diameter, class totals and 'Всего' = model x ГОСТ 34028 mass; nothing hidden, foreign or doubled",
                ValidationJson.RequireString(crep["status"], "crep.status"),
                ValidationJson.DeepClone(crep["rounding"]),
                cRuleMap,
                "core/cadmcp/validation/vrs_completeness.py; FAIL/UNKNOWN blocks readiness of the ВРС"));
        }

        // ---------------- PDF boundary (missing PDF -> exact FAIL parity; existing PDF -> optional evaluator or truthful UNKNOWN)
        if (string.IsNullOrWhiteSpace(pdfPath) || !File.Exists(pdfPath))
        {
            foreach (var rid in new[] { "PDF-001", "PDF-002", "PDF-003" })
            {
                rules.Add(KzhPadFootingValidator.MakeRule(
                    rid,
                    "PDF evidence",
                    "FAIL",
                    "exported PDF of this run",
                    null,
                    "PDF missing: validation not skipped"));
            }
        }
        else if (pdfEvaluator is not null)
        {
            var pdfCtx = new PadFootingPdfContext(pdfPath, sheet, roles, names, inp, vrsDetail, profile, decisions);
            rules.AddRange(pdfEvaluator(pdfCtx));
        }
        else
        {
            foreach (var rid in new[] { "PDF-001", "PDF-002", "PDF-003" })
            {
                rules.Add(KzhPadFootingValidator.MakeRule(
                    rid,
                    "PDF evidence (deferred to DM-04)",
                    "UNKNOWN",
                    "exported PDF verified by CadMcp.Validation.Pdf (DM-04)",
                    null,
                    DeferredPdfMessage));
            }
        }

        return Done(inp, profile, snap, inv, rules);
    }

    public static (string Status, JsonNode Detail) CheckVrs(JsonObject inp, JsonObject? vrs, string mark)
    {
        var want = inp["steel_consumption_vrs_kg"] as JsonObject ?? new JsonObject();
        var reinfList = ValidationJson.RequireArray(inp["reinforcement_approved_c230968"], "reinforcement_approved_c230968")
            .OfType<JsonObject>().ToList();
        var cls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var q in reinfList)
        {
            var sf = ValidationJson.RequireString(q["steel_fok"], "steel_fok");
            var idx = sf.IndexOf('(');
            var c = (idx >= 0 ? sf[..idx] : sf).Trim().Replace("A500C", "А500С", StringComparison.Ordinal);
            cls.Add(c);
        }
        var clsSorted = cls.OrderBy(s => s, StringComparer.Ordinal).ToList();

        if (vrs is null)
            return ("FAIL", JsonValue.Create("ВРС schedule not found in the snapshot")!);

        var vis = (vrs["fields"] as JsonArray ?? new JsonArray())
            .OfType<JsonObject>()
            .Where(fld => !ValidationJson.IsTruthy(fld["hidden"]))
            .Select(fld => ValidationJson.RequireString(fld["name"], "field.name"))
            .ToList();
        var rows = vrs["body_rows"] as JsonArray;
        if (rows is null || rows.Count == 0 || rows[0] is not JsonArray row0 || row0.Count != vis.Count)
        {
            return ("FAIL", new JsonObject
            {
                ["cannot map columns"] = new JsonObject
                {
                    ["visible_fields"] = vis.Count,
                    ["columns"] = rows is not null && rows.Count > 0 && rows[0] is JsonArray r0 ? r0.Count : null,
                },
            });
        }

        var keyIdx = vis.IndexOf("Расч_Метка основы");
        var dataRows = new List<JsonArray>();
        var othersSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in rows.OfType<JsonArray>())
        {
            if (keyIdx < 0 || keyIdx >= r.Count) continue;
            var cell = ValidationJson.NodeAsString(r[keyIdx]) ?? "";
            if (string.Equals(cell, mark, StringComparison.Ordinal))
                dataRows.Add(r);
            else if (!string.IsNullOrEmpty(cell) && !string.Equals(cell, "Марка элемента", StringComparison.Ordinal))
                othersSet.Add(cell);
        }
        var others = othersSet.OrderBy(s => s, StringComparer.Ordinal).ToList();
        if (dataRows.Count != 1)
        {
            var oArr = new JsonArray();
            foreach (var o in others) oArr.Add(o);
            return ("FAIL", new JsonObject { ["rows_for_mark"] = dataRows.Count, ["other_marks"] = oArr });
        }

        var row = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < vis.Count; i++)
            row[vis[i]] = ValidationJson.NodeAsString(dataRows[0][i]) ?? "";

        var problems = new JsonArray();
        var got = new JsonObject();
        foreach (var (k, vNode) in want)
        {
            if (k == "total") continue;
            var v = ValidationJson.RequireDouble(vNode, $"steel_consumption_vrs_kg.{k}");
            var d = k.Length > 1 ? k[1..] : "";
            var cols = vis.Where(n =>
            {
                if (!n.StartsWith($"Ø{d} ", StringComparison.Ordinal)) return false;
                var sp = n.IndexOf(' ');
                return sp >= 0 && cls.Contains(n[(sp + 1)..]);
            }).ToList();
            if (cols.Count != 1)
            {
                var clsStr = "[" + string.Join(", ", clsSorted.Select(x => $"'{x}'")) + "]";
                problems.Add(new JsonObject { [k] = $"{cols.Count} column(s) for Ø{d} {clsStr}" });
                continue;
            }
            var val = ValidationJson.ParseNumber(row[cols[0]]);
            got[cols[0]] = row[cols[0]];
            if (!val.HasValue || Math.Abs(val.Value - v) > 0.05)
                problems.Add(new JsonObject { [cols[0]] = row[cols[0]], ["expected"] = ValidationJson.DeepClone(vNode) });
        }

        var wantTotalNode = want["total"];
        var wantTotal = ValidationJson.GetOptionalDouble(want, "total") ?? -1.0;
        foreach (var cName in clsSorted)
        {
            var n = $"Итого {cName}";
            if (!row.TryGetValue(n, out var cell))
            {
                problems.Add(new JsonObject { [n] = "column missing" });
            }
            else
            {
                got[n] = cell;
                var parsed = ValidationJson.ParseNumber(cell);
                if (!parsed.HasValue || Math.Abs(parsed.Value - wantTotal) > 0.05)
                    problems.Add(new JsonObject { [n] = cell, ["expected"] = ValidationJson.DeepClone(wantTotalNode) });
            }
        }
        if (!row.TryGetValue("Всего", out var grandCell))
        {
            problems.Add(new JsonObject { ["Всего"] = "column missing" });
        }
        else
        {
            got["Всего"] = grandCell;
            var parsed = ValidationJson.ParseNumber(grandCell);
            if (!parsed.HasValue || Math.Abs(parsed.Value - wantTotal) > 0.05)
                problems.Add(new JsonObject { ["Всего"] = grandCell, ["expected"] = ValidationJson.DeepClone(wantTotalNode) });
        }

        var foreign = new JsonObject();
        foreach (var n in vis)
        {
            if (!(n.StartsWith("Ø", StringComparison.Ordinal) || n.StartsWith("Итого ", StringComparison.Ordinal)))
                continue;
            if (cls.Any(cName => n.EndsWith(" " + cName, StringComparison.Ordinal)))
                continue;
            if ((ValidationJson.ParseNumber(row[n]) ?? 0.0) != 0.0)
                foreign[n] = row[n];
        }
        if (foreign.Count > 0)
            problems.Add(new JsonObject { ["other class columns non-zero"] = foreign });
        if (others.Count > 0)
        {
            var oArr = new JsonArray();
            foreach (var o in others) oArr.Add(o);
            problems.Add(new JsonObject { ["other marks"] = oArr });
        }

        return (KzhPadFootingValidator.Ok(problems.Count == 0), new JsonObject { ["values"] = got, ["problems"] = problems });
    }

    private static JsonObject Done(JsonObject inp, JsonObject profile, JsonObject snap, JsonObject inv, List<JsonObject> rules)
    {
        var rep = KzhPadFootingValidator.BuildReport(inp, profile, snap, inv, rules);
        rep["validator"] = "kzh_pad_footing_drawing";
        var mv = ValidationJson.DeepClone(rep["model_valid"]);
        rep.Remove("model_valid");
        rep["drawing_valid"] = mv;
        return rep;
    }
}
