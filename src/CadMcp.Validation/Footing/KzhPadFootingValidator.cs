using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CadMcp.Validation.Common;
using CadMcp.Validation.Geometry;

namespace CadMcp.Validation.Footing;

/// <summary>
/// Independent validation of a pad footing with pedestal (Fm1 structured input format) against collector, inventory,
/// and pristine baseline snapshots. Exact port of <c>core/cadmcp/validation/kzh_pad_footing.py</c>.
/// </summary>
public static class KzhPadFootingValidator
{
    public const double Tol = 0.5;
    public const double TolM3 = 0.005;

    public static JsonObject MakeRule(string rid, string title, string status, JsonNode? expected, JsonNode? actual, JsonNode? evidence) =>
        new()
        {
            ["rule"] = rid,
            ["title"] = title,
            ["status"] = status,
            ["expected"] = expected,
            ["actual"] = actual,
            ["evidence"] = evidence,
        };

    internal static string Ok(bool b) => b ? "PASS" : "FAIL";

    internal static Dictionary<string, JsonObject> ParamMap(JsonArray? paramsArr)
    {
        var map = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        if (paramsArr is null) return map;
        foreach (var p in paramsArr.OfType<JsonObject>())
            map[ValidationJson.RequireString(p["name"], "param.name")] = p;
        return map;
    }

    public static JsonObject? FindDecision(JsonObject? decisions, string id)
    {
        if (decisions?["decisions"] is not JsonArray arr)
            return null;
        foreach (var item in arr.OfType<JsonObject>())
            if (string.Equals(ValidationJson.GetOptionalString(item, "id"), id, StringComparison.Ordinal))
                return item;
        return null;
    }

    internal static (string Cls, string Std) ParseClass(string steel)
    {
        var open = steel.IndexOf('(');
        var raw = (open >= 0 ? steel[..open] : steel).Trim();
        var cls = raw == "A500C" ? "А500С" : raw;
        var std = "";
        if (open >= 0)
        {
            var close = steel.LastIndexOf(')');
            std = close > open ? steel[(open + 1)..close].Trim() : steel[(open + 1)..].Trim();
        }
        return (cls, std);
    }

    private static double? ParseKgPerM(JsonObject? param)
    {
        var disp = ValidationJson.GetOptionalString(param, "display") ?? "";
        var parts = disp.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 ? ValidationJson.ParseNumber(parts[0]) : null;
    }

    internal static JsonObject BuildReport(JsonObject inp, JsonObject profile, JsonObject snap, JsonObject inv, List<JsonObject> rules)
    {
        var pass = rules.Count(r => ValidationJson.GetOptionalString(r, "status") == "PASS");
        var fail = rules.Count(r => ValidationJson.GetOptionalString(r, "status") == "FAIL");
        var unknown = rules.Count(r => ValidationJson.GetOptionalString(r, "status") == "UNKNOWN");
        var rulesArr = new JsonArray();
        foreach (var r in rules)
            rulesArr.Add(r);

        return new JsonObject
        {
            ["schema"] = "cadmcp-validation-report-v1",
            ["validator"] = "kzh_pad_footing",
            ["input_sha256"] = ValidationJson.PythonCompatSha256(inp),
            ["profile_id"] = ValidationJson.RequireString(profile["profile_id"], "profile_id"),
            ["evidence"] = new JsonObject
            {
                ["collector"] = ValidationJson.DeepClone(snap["collector"]),
                ["inventory"] = ValidationJson.DeepClone(inv["inventory"]),
                ["revit_build"] = ValidationJson.DeepClone(snap["revit_build"]),
                ["model"] = ValidationJson.DeepClone(snap["model"]),
                ["collected_utc"] = ValidationJson.DeepClone(snap["started"]),
                ["inventory_utc"] = ValidationJson.DeepClone(inv["started"]),
                ["same_model_copy"] = ValidationJson.JsonDeepEquals(snap["model"], inv["model"]),
            },
            ["counts"] = new JsonObject { ["PASS"] = pass, ["FAIL"] = fail, ["UNKNOWN"] = unknown },
            ["model_valid"] = fail == 0 && unknown == 0,
            ["release_status"] = "DRAFT_NOT_FOR_ISSUE",
            ["release_note"] = "Issue requires all mandatory rules PASS, every UNKNOWN resolved by the engineer, and approval bound to this snapshot and PDF.",
            ["rules"] = rulesArr,
        };
    }

    public static JsonObject Validate(JsonObject inp, JsonObject profile, JsonObject snap, JsonObject inv, JsonObject baseline, JsonObject? decisions = null)
    {
        var D = ValidationJson.RequireObject(snap["data"], "snap.data");
        var I = ValidationJson.RequireObject(inv["data"], "inv.data");
        var B = ValidationJson.RequireObject(baseline["data"], "baseline.data");
        var mark = ValidationJson.RequireString(inp["mark"], "mark");
        var c = ValidationJson.RequireObject(inp["concrete"], "concrete");
        var baseArr = ValidationJson.RequireArray(c["base_mm"], "concrete.base_mm");
        var bl = ValidationJson.RequireDouble(baseArr[0], "bl");
        var bw = ValidationJson.RequireDouble(baseArr[1], "bw");
        var bh = ValidationJson.RequireDouble(baseArr[2], "bh");
        var pedArr = ValidationJson.RequireArray(c["pedestal_mm"], "concrete.pedestal_mm");
        var pl = ValidationJson.RequireDouble(pedArr[0], "pl");
        var pw = ValidationJson.RequireDouble(pedArr[1], "pw");
        var ph = ValidationJson.RequireDouble(pedArr[2], "ph");
        var el = ValidationJson.RequireObject(c["elevations_m"], "concrete.elevations_m");
        var zb = ValidationJson.RoundInt(ValidationJson.RequireDouble(el["bottom_base"], "bottom_base") * 1000.0);
        var ztb = ValidationJson.RoundInt(ValidationJson.RequireDouble(el["top_base"], "top_base") * 1000.0);
        var ztp = ValidationJson.RoundInt(ValidationJson.RequireDouble(el["top_pedestal"], "top_pedestal") * 1000.0);
        _ = ztb;

        var rules = new List<JsonObject>();

        // ---------------- concrete
        var found = ValidationJson.RequireArray(D["foundations"], "data.foundations")
            .OfType<JsonObject>()
            .Where(x => string.Equals(ValidationJson.GetOptionalString(x, "mark"), mark, StringComparison.Ordinal))
            .ToList();
        rules.Add(MakeRule("SCOPE-001", "exactly one foundation with the input mark", Ok(found.Count == 1), 1, found.Count, "collector.foundations"));
        if (found.Count != 1)
            return BuildReport(inp, profile, snap, inv, rules);

        var f = found[0];
        var fid = ValidationJson.RequireInt64(f["id"], "foundation.id");
        var role = ValidationJson.RequireObject(ValidationJson.RequireObject(profile["roles"], "roles")["isolated_footing_with_pedestal"], "role");
        var roleFam = ValidationJson.RequireString(role["family"], "role.family");
        rules.Add(MakeRule("TYPE-001", "native ADSK foundation family", Ok(string.Equals(ValidationJson.GetOptionalString(f, "family"), roleFam, StringComparison.Ordinal)),
            roleFam, ValidationJson.DeepClone(f["family"]), $"type {ValidationJson.GetOptionalString(f, "type")}"));

        var ext = ValidationJson.RequireObject(f["solid_extent"], "f.solid_extent");
        var expMin = new[] { -bl / 2.0, -bw / 2.0, (double)zb };
        var expMax = new[] { bl / 2.0, bw / 2.0, (double)ztp };
        var extMin = ValidationJson.RequireArray(ext["min"], "ext.min");
        var extMax = ValidationJson.RequireArray(ext["max"], "ext.max");
        var geoOk = Enumerable.Range(0, 3).All(i =>
            ValidationJson.Close(ValidationJson.TryGetDouble(extMin[i], out var mnv) ? mnv : null, expMin[i], Tol) &&
            ValidationJson.Close(ValidationJson.TryGetDouble(extMax[i], out var mxv) ? mxv : null, expMax[i], Tol));
        var expExt = new JsonObject
        {
            ["min"] = new JsonArray(expMin.Select(ValidationJson.NumberNode).ToArray()),
            ["max"] = new JsonArray(expMax.Select(ValidationJson.NumberNode).ToArray()),
        };
        rules.Add(MakeRule("GEO-001", "concrete extents from input sizes and elevations", Ok(geoOk), expExt, ValidationJson.DeepClone(ext), "solid geometry, separate process"));

        var td = f["type_dimensions_mm"] as JsonObject ?? new JsonObject();
        var tp = ValidationJson.RequireObject(role["type_parameters_mm"], "role.type_parameters_mm");
        var dimsPairs = new (string Key, double Val)[]
        {
            (ValidationJson.RequireString(tp["footing_length"], "tp.footing_length"), bl),
            (ValidationJson.RequireString(tp["footing_width"], "tp.footing_width"), bw),
            (ValidationJson.RequireString(tp["footing_height"], "tp.footing_height"), bh),
            (ValidationJson.RequireString(tp["pedestal_length"], "tp.pedestal_length"), pl),
            (ValidationJson.RequireString(tp["pedestal_width"], "tp.pedestal_width"), pw),
            (ValidationJson.RequireString(tp["pedestal_height"], "tp.pedestal_height"), ph),
        };
        var dimsExpObj = new JsonObject();
        var dimsActObj = new JsonObject();
        var dimsOk = true;
        foreach (var (k, v) in dimsPairs)
        {
            dimsExpObj[k] = ValidationJson.NumberNode(v);
            dimsActObj[k] = ValidationJson.DeepClone(td[k]);
            if (!ValidationJson.Close(ValidationJson.GetOptionalDouble(td, k), v, Tol))
                dimsOk = false;
        }
        rules.Add(MakeRule("GEO-002", "base and pedestal type dimensions", Ok(dimsOk), dimsExpObj, dimsActObj, "type parameters"));

        var vGeo = (bl * bw * bh + pl * pw * ph) / 1e9;
        var inputVol = ValidationJson.RequireDouble(c["volume_m3"], "concrete.volume_m3");
        var actVol = ValidationJson.GetOptionalDouble(f, "solid_volume_m3");
        rules.Add(MakeRule("VOL-001", "concrete volume = input (to 0.01 m3)",
            Ok(ValidationJson.Close(actVol, inputVol, TolM3) && ValidationJson.Close(actVol, vGeo, 0.001)),
            new JsonObject { ["input"] = ValidationJson.DeepClone(c["volume_m3"]), ["from_sizes"] = ValidationJson.RoundEven(vGeo, 4) },
            ValidationJson.DeepClone(f["solid_volume_m3"]), "solid volume"));

        var concCls = ValidationJson.RequireString(c["class"], "concrete.class");
        var conc = ValidationJson.RequireObject(ValidationJson.RequireObject(profile["concrete_classes"], "concrete_classes")[concCls], $"concrete_classes.{concCls}");
        var tsm = f["type_structural_material"] as JsonObject ?? new JsonObject();
        var nom = (tsm["adsk"] as JsonObject)?["ADSK_Материал наименование"] is JsonObject nomObj ? ValidationJson.GetOptionalString(nomObj, "str") : null;
        var expNom = ValidationJson.RequireString(ValidationJson.RequireObject(conc["nominal_identity_parameters"], "nominal")["ADSK_Материал наименование"], "exp_nom");
        var solidMats = f["solid_materials"] as JsonArray;
        var okMat = string.Equals(ValidationJson.GetOptionalString(tsm, "name"), ValidationJson.RequireString(conc["material"], "conc.material"), StringComparison.Ordinal) &&
                    string.Equals(nom, expNom, StringComparison.Ordinal) &&
                    solidMats is { Count: 1 } && ValidationJson.JsonDeepEquals(solidMats[0], tsm["id"]);
        rules.Add(MakeRule("MAT-NOM-001", $"nominal concrete class {concCls}", Ok(okMat), ValidationJson.DeepClone(conc["material"]), ValidationJson.DeepClone(tsm["name"]), "type material + faces"));
        rules.Add(MakeRule("MAT-PHYS-001", "physical properties of the concrete class", "UNKNOWN", "authorized class->asset mapping",
            ValidationJson.DeepClone((tsm["structural_asset"] as JsonObject)?["name"]), ValidationJson.DeepClone(conc["physical_note"])));

        // ---------------- reinforcement facts joined by id
        var rebar = ValidationJson.RequireArray(D["rebar"], "data.rebar")
            .OfType<JsonObject>()
            .Where(r => ValidationJson.GetOptionalInt64(r, "host_id") == fid)
            .ToList();

        var inst = new Dictionary<long, Dictionary<string, JsonObject>>();
        foreach (var r in ValidationJson.RequireArray(I["rebar_instances"], "inv.rebar_instances").OfType<JsonObject>())
            inst[ValidationJson.RequireInt64(r["id"], "ri.id")] = ParamMap(r["params"] as JsonArray);

        var btAfter = IndexByName(ValidationJson.RequireArray(I["rebar_bar_types"], "inv.rebar_bar_types"));
        var btBefore = IndexByName(ValidationJson.RequireArray(B["rebar_bar_types"], "base.rebar_bar_types"));
        var matsAfter = IndexByName(ValidationJson.RequireArray(I["materials"], "inv.materials"));
        var matsBefore = IndexByName(ValidationJson.RequireArray(B["materials"], "base.materials"));

        var byPos = new Dictionary<string, List<JsonObject>>(StringComparer.Ordinal);
        var byPosNull = new List<JsonObject>();
        foreach (var r in rebar)
        {
            var rid = ValidationJson.RequireInt64(r["id"], "rebar.id");
            string? pos = null;
            if (inst.TryGetValue(rid, out var pm) && pm.TryGetValue("ADSK_Позиция", out var po))
                pos = ValidationJson.NodeAsString(po["value"]);
            if (pos is null)
            {
                byPosNull.Add(r);
            }
            else
            {
                if (!byPos.TryGetValue(pos, out var lst))
                {
                    lst = new List<JsonObject>();
                    byPos[pos] = lst;
                }
                lst.Add(r);
            }
        }

        var reqs = ValidationJson.RequireArray(inp["reinforcement_approved_c230968"], "reinforcement_approved_c230968").OfType<JsonObject>().ToList();
        var reqPosSet = reqs.Select(r => ValidationJson.RequireString(r["pos"], "req.pos")).ToHashSet(StringComparer.Ordinal);
        var allActualPos = byPos.Keys.Select(k => (string?)k).ToList();
        if (byPosNull.Count > 0) allActualPos.Add(null);
        var extraPos = allActualPos.Where(p => p is null || !reqPosSet.Contains(p)).ToList();
        var sortedActualPos = allActualPos.OrderBy(p => p ?? "None", StringComparer.Ordinal).ToList();
        rules.Add(MakeRule(
            "RB-SCOPE-001", "every rebar set in the host has an input position", Ok(extraPos.Count == 0),
            new JsonArray(reqs.Select(r => (JsonNode)JsonValue.Create(ValidationJson.RequireString(r["pos"], "pos"))!).ToArray()),
            new JsonArray(sortedActualPos.Select(p => p is null ? null : (JsonNode)JsonValue.Create(p)!).ToArray()),
            "ADSK_Позиция of rebar instances"));

        var rebarSchedProf = ValidationJson.RequireObject(ValidationJson.RequireObject(profile["documentation"], "documentation")["rebar_schedule"], "rebar_schedule");
        var ks = rebarSchedProf["key_schedule"] as JsonObject;
        var keyRows = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        if (ks is not null)
        {
            var keyParam = ValidationJson.RequireString(ks["key_parameter"], "ks.key_parameter");
            var ksch = ValidationJson.RequireArray(I["schedules"], "inv.schedules")
                .OfType<JsonObject>()
                .Where(s => string.Equals(ValidationJson.GetOptionalString(s, "key_parameter_name"), keyParam, StringComparison.Ordinal))
                .ToList();
            var kprob = new JsonArray();
            var roleKeys = ValidationJson.RequireObject(ks["role_keys"], "ks.role_keys");
            var uniqueRoleKeys = roleKeys.Select(kv => ValidationJson.RequireString(kv.Value, "rk")).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
            if (ksch.Count != 1)
            {
                kprob.Add($"{ksch.Count} key schedules define '{keyParam}'");
            }
            else
            {
                var bodyRows = ksch[0]["body_rows"] as JsonArray;
                var hdr = bodyRows is { Count: > 0 } && bodyRows[0] is JsonArray h0
                    ? h0.Select(x => ValidationJson.NodeAsString(x) ?? "").ToList()
                    : new List<string>();
                if (bodyRows is not null)
                {
                    for (var i = 1; i < bodyRows.Count; i++)
                    {
                        if (bodyRows[i] is JsonArray rowArr && rowArr.Count > 0)
                        {
                            var rowDict = new Dictionary<string, string>(StringComparer.Ordinal);
                            for (var j = 0; j < Math.Min(hdr.Count, rowArr.Count); j++)
                                rowDict[hdr[j]] = ValidationJson.NodeAsString(rowArr[j]) ?? "";
                            keyRows[ValidationJson.NodeAsString(rowArr[0]) ?? ""] = rowDict;
                        }
                    }
                }
                var missingFields = ValidationJson.RequireArray(ks["key_driven_parameters"], "ks.key_driven_parameters")
                    .Select(x => ValidationJson.RequireString(x, "kdp"))
                    .Where(fName => !hdr.Contains(fName, StringComparer.Ordinal))
                    .ToList();
                if (missingFields.Count > 0)
                    kprob.Add($"key schedule lacks fields [{string.Join(", ", missingFields.Select(x => $"'{x}'"))}]");
                foreach (var rk in uniqueRoleKeys)
                    if (!keyRows.ContainsKey(rk))
                        kprob.Add($"key row '{rk}' missing");
            }
            rules.Add(MakeRule(
                "KEY-SCH-001", "ADSK key schedule, its key-driven fields and the profile keys exist", Ok(kprob.Count == 0),
                new JsonObject
                {
                    ["key_parameter"] = keyParam,
                    ["keys"] = new JsonArray(uniqueRoleKeys.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                },
                kprob.Count > 0 ? kprob : JsonValue.Create("present"),
                "inventory: key schedule rows"));
        }

        var rebarClasses = ValidationJson.RequireObject(profile["rebar_classes"], "rebar_classes");
        var stds = new SortedSet<(string Cls, string Std)>(Comparer<(string Cls, string Std)>.Create((a, b) =>
        {
            var cmp = string.CompareOrdinal(a.Cls, b.Cls);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Std, b.Std);
        }));

        foreach (var q in reqs)
        {
            var p = ValidationJson.RequireString(q["pos"], "q.pos");
            var d = ValidationJson.RequireDouble(q["diameter_mm"], "q.diameter_mm");
            var L = ValidationJson.RequireDouble(q["length_mm"], "q.length_mm");
            var n = ValidationJson.RequireInt64(q["qty"], "q.qty");
            var (cls, std) = ParseClass(ValidationJson.RequireString(q["steel_fok"], "q.steel_fok"));
            stds.Add((cls, std));
            var rc = rebarClasses[cls] as JsonObject ?? new JsonObject();
            var sets = byPos.TryGetValue(p, out var sl) ? sl : new List<JsonObject>();

            var qty = sets.Sum(r => ValidationJson.RequireInt64(r["quantity"], "r.quantity"));
            rules.Add(MakeRule($"RB-QTY-{p}", $"pos {p}: quantity", Ok(qty == n), n, qty, $"{sets.Count} rebar set(s)"));

            var lens = sets.Select(r => ValidationJson.RequireDouble(r["bar_length_mm"], "r.bar_length_mm")).Distinct().Order().ToList();
            rules.Add(MakeRule($"RB-LEN-{p}", $"pos {p}: bar length", Ok(lens.Count == 1 && lens[0] == L),
                ValidationJson.NumberNode(L), new JsonArray(lens.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()), "Rebar bar length"));

            var dias = sets.Select(r => ValidationJson.RequireDouble(r["model_bar_diameter_mm"], "r.model_bar_diameter_mm")).Distinct().Order().ToList();
            rules.Add(MakeRule($"RB-DIA-{p}", $"pos {p}: diameter", Ok(dias.Count == 1 && dias[0] == d),
                ValidationJson.NumberNode(d), new JsonArray(dias.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()), "BarModelDiameter"));

            var dStr = ValidationJson.FormatDiameter(d);
            var want = (ValidationJson.GetOptionalString(rc, "bar_type_pattern") ?? "?").Replace("{d}", dStr, StringComparison.Ordinal);
            var names = sets.Select(r => ValidationJson.RequireString(r["bar_type"], "r.bar_type")).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
            var ver = rc["verification"] as JsonObject ?? new JsonObject();
            btAfter.TryGetValue(want, out var bt);

            var problems = new JsonArray();
            if (names.Count != 1 || !string.Equals(names[0], want, StringComparison.Ordinal))
                problems.Add($"type names [{string.Join(", ", names.Select(x => $"'{x}'"))}]");
            if (bt is null)
            {
                problems.Add("type not found in inventory");
            }
            else
            {
                var matExact = ValidationJson.GetOptionalString(ver, "material_exact");
                var actualMat = ValidationJson.GetOptionalString(bt, "material");
                if (!string.Equals(actualMat, matExact, StringComparison.Ordinal))
                    problems.Add($"material {actualMat}");

                var pm = ParamMap(bt["params"] as JsonArray);
                if (ver["type_params_exact"] is JsonObject tpe)
                {
                    foreach (var (k, vNode) in tpe)
                    {
                        JsonNode? expectedVal = vNode;
                        if (vNode is JsonValue jv && jv.GetValueKind() == JsonValueKind.String)
                            expectedVal = JsonValue.Create(jv.GetValue<string>().Replace("{d}", dStr, StringComparison.Ordinal));

                        JsonNode? gotVal = null;
                        if (pm.TryGetValue(k, out var pObj))
                        {
                            if (pObj.TryGetPropertyValue("value", out var vv))
                                gotVal = vv;
                            else if (pObj.TryGetPropertyValue("value_internal", out var vi))
                                gotVal = vi;
                        }

                        bool eq;
                        if (ValidationJson.TryGetDouble(expectedVal, out var ev) && ValidationJson.TryGetDouble(gotVal, out var gv))
                            eq = Math.Abs(gv - ev) <= 1e-9;
                        else
                            eq = ValidationJson.JsonDeepEquals(gotVal, expectedVal);

                        if (!eq)
                            problems.Add($"{k}={FormatPyRepr(gotVal)}");
                    }
                }
            }

            var typeExp = new JsonObject { ["type"] = want };
            if (ver.Count > 0)
                typeExp["material"] = ValidationJson.DeepClone(ver["material_exact"]);
            rules.Add(MakeRule(
                $"RB-TYPE-{p}", $"pos {p}: bar type of class {cls} (name, own material, ADSK identity parameters)",
                problems.Count == 0 ? "PASS" : "FAIL",
                typeExp, problems.Count > 0 ? problems : JsonValue.Create("exact"),
                "inventory of RebarBarType + material, separate process"));

            var nomMassMap = rc["nominal_linear_mass_kg_m"] as JsonObject;
            var nmExp = (nomMassMap?[dStr] as JsonObject) is JsonObject nmEntry ? ValidationJson.GetOptionalDouble(nmEntry, "value") : null;
            var nmGot = bt is not null && ParamMap(bt["params"] as JsonArray).TryGetValue("ADSK_Масса на единицу длины", out var nmParam) ? ParseKgPerM(nmParam) : null;
            rules.Add(MakeRule(
                $"RB-MASS-{p}", $"pos {p}: ADSK_Масса на единицу длины = nominal",
                Ok(nmExp.HasValue && ValidationJson.Close(nmGot, nmExp, 1e-6)),
                nmExp.HasValue ? nmExp.Value : null,
                nmGot.HasValue ? nmGot.Value : null,
                ValidationJson.DeepClone(nomMassMap?["source"])));

            if (ks is not null)
            {
                var qRole = ValidationJson.RequireString(q["role"], "q.role");
                var roleKeys = ValidationJson.RequireObject(ks["role_keys"], "ks.role_keys");
                var wkey = ValidationJson.GetOptionalString(roleKeys, qRole);
                var keyParam = ValidationJson.RequireString(ks["key_parameter"], "ks.key_parameter");
                var keyDriven = ValidationJson.RequireArray(ks["key_driven_parameters"], "ks.key_driven_parameters").Select(x => ValidationJson.RequireString(x, "kdp")).ToList();
                var bad = new JsonArray();
                foreach (var r in sets)
                {
                    var rid = ValidationJson.RequireInt64(r["id"], "r.id");
                    var ridStr = rid.ToString(CultureInfo.InvariantCulture);
                    var ip = inst.TryGetValue(rid, out var ipm) ? ipm : new Dictionary<string, JsonObject>(StringComparer.Ordinal);
                    var keyDisp = ip.TryGetValue(keyParam, out var kpObj) ? ValidationJson.GetOptionalString(kpObj, "display") : null;
                    if (!string.Equals(keyDisp, wkey, StringComparison.Ordinal))
                        bad.Add(new JsonObject { [ridStr] = keyDisp });
                    if (wkey is null || !keyRows.TryGetValue(wkey, out var krow))
                    {
                        bad.Add(new JsonObject { [ridStr] = $"key row '{wkey}' not found" });
                        continue;
                    }
                    foreach (var kp in keyDriven)
                    {
                        if (!krow.TryGetValue(kp, out var expectedKp))
                        {
                            bad.Add(new JsonObject { [ridStr] = $"key field {kp} missing" });
                            continue;
                        }
                        var disp = (ip.TryGetValue(kp, out var dpObj) ? ValidationJson.GetOptionalString(dpObj, "display") : null) ?? "";
                        if (!string.Equals(expectedKp ?? "", disp, StringComparison.Ordinal))
                            bad.Add(new JsonObject { [ridStr] = $"{kp}='{disp}' vs key '{expectedKp}'" });
                    }
                }
                rules.Add(MakeRule(
                    $"RB-KEY-{p}", $"pos {p}: ADSK key '{wkey}' assigned and key-driven parameters follow it",
                    Ok(sets.Count > 0 && bad.Count == 0),
                    wkey, bad.Count > 0 ? bad : JsonValue.Create("all sets"),
                    "rebar instance parameters vs key schedule rows"));
            }
        }

        // ---------------- geometry
        rules.AddRange(GeometryRules(inp, f, rebar, byPos, decisions));

        // ---------------- unchanged sources and standards
        var changed = new JsonArray();
        var rcAll = stds
            .Select(s => rebarClasses[s.Cls] as JsonObject)
            .Where(rcObj => rcObj?["derivation"] is JsonObject)
            .ToList();
        foreach (var rcObj in rcAll)
        {
            var der = ValidationJson.RequireObject(rcObj!["derivation"], "derivation");
            var srcPat = ValidationJson.RequireString(der["source_bar_type_pattern"], "source_bar_type_pattern");
            foreach (var q in reqs)
            {
                var src = srcPat.Replace("{d}", ValidationJson.FormatDiameter(ValidationJson.RequireDouble(q["diameter_mm"], "d")), StringComparison.Ordinal);
                if (!btBefore.TryGetValue(src, out var a) || !btAfter.TryGetValue(src, out var b))
                    changed.Add($"{src} missing");
                else if (!StrippedEquals(a, b))
                    changed.Add(src);
            }

            var matObj = ValidationJson.RequireObject(der["material"], "derivation.material");
            var matNames = new HashSet<string>(StringComparer.Ordinal);
            if (ValidationJson.GetOptionalString(matObj, "duplicate_from") is string dupFrom)
                matNames.Add(dupFrom);
            if (ValidationJson.GetOptionalString(matObj, "name") is string mName && matsBefore.ContainsKey(mName))
                matNames.Add(mName);
            foreach (var mn in matNames)
            {
                if (!matsBefore.TryGetValue(mn, out var a) || !matsAfter.TryGetValue(mn, out var b) || !StrippedEquals(a, b))
                    changed.Add(mn);
            }
        }
        rules.Add(MakeRule("RB-SRC-001", "template source bar types and their material unchanged", Ok(changed.Count == 0),
            new JsonArray(), changed, "inventory: pristine fixture vs result, every parameter"));

        foreach (var (cl, std) in stds)
        {
            var note = ValidationJson.GetOptionalString(rebarClasses[cl] as JsonObject, "standard_note");
            if (!string.IsNullOrEmpty(note))
                rules.Add(MakeRule("RB-STD-001", $"{cl}: standard of the source ({std}) vs template designation", "UNKNOWN", std, "ГОСТ 34028-2016", note));
        }

        rules.Add(MakeRule("RB-PHYS-001", "physical steel properties of the bar material", "UNKNOWN",
            "authorized steel asset", "material asset shared with А500 (template)", "not asserted by the derivation"));

        if (ks is not null)
            rules.Add(MakeRule("KEY-ROLE-001", "role -> ADSK key mapping", "UNKNOWN",
                "engineer-confirmed key per role", ValidationJson.DeepClone(ks["role_keys"]), ValidationJson.DeepClone(ks["role_keys_note"])));

        // ---------------- ADSK specification and steel consumption
        var specName = $"QA КЖ Спецификация {mark}";
        var sch = ValidationJson.RequireArray(D["schedules"], "data.schedules")
            .OfType<JsonObject>()
            .FirstOrDefault(s => string.Equals(ValidationJson.GetOptionalString(s, "name"), specName, StringComparison.Ordinal));
        if (sch is null)
        {
            rules.Add(MakeRule("SCH-001", "ADSK specification for the mark exists", "FAIL", specName, null, "collector.schedules"));
        }
        else
        {
            var bodyRows = ValidationJson.RequireArray(sch["body_rows"], "sch.body_rows").OfType<JsonArray>().ToList();
            var rowsByPos = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var dup = new List<string>();
            foreach (var rowArr in bodyRows)
            {
                var strs = rowArr.Select(x => ValidationJson.NodeAsString(x) ?? "").ToList();
                var first = strs.FirstOrDefault(x => x.Trim().Length > 0) ?? "";
                if (reqPosSet.Contains(first))
                {
                    if (rowsByPos.ContainsKey(first))
                        dup.Add(first);
                    rowsByPos[first] = strs;
                }
            }

            var diffs = new JsonArray();
            if (dup.Count > 0)
            {
                diffs.Add(new JsonObject
                {
                    ["duplicate_rows_for_positions"] = new JsonArray(dup.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                });
            }
            var rnd = new JsonArray();
            foreach (var q in reqs)
            {
                var pos = ValidationJson.RequireString(q["pos"], "q.pos");
                var (cls, _) = ParseClass(ValidationJson.RequireString(q["steel_fok"], "q.steel_fok"));
                var d = ValidationJson.RequireDouble(q["diameter_mm"], "q.diameter_mm");
                var L = ValidationJson.RequireDouble(q["length_mm"], "q.length_mm");
                var n = ValidationJson.RequireInt64(q["qty"], "q.qty");
                var dStr = ValidationJson.FormatDiameter(d);
                var nm = (((rebarClasses[cls] as JsonObject)?["nominal_linear_mass_kg_m"] as JsonObject)?[dStr] as JsonObject) is JsonObject nmObj
                    ? ValidationJson.RequireDouble(nmObj["value"], "nm.value")
                    : 0.0;

                if (!rowsByPos.TryGetValue(pos, out var row))
                {
                    diffs.Add(new JsonObject { [pos] = "row missing" });
                    continue;
                }

                var want = new JsonObject
                {
                    ["name"] = $"{dStr} {cls}",
                    ["L"] = ValidationJson.FormatDiameter(L),
                    ["qty"] = n.ToString(CultureInfo.InvariantCulture),
                    ["std"] = "ГОСТ 34028-2016",
                };
                var got = new JsonObject
                {
                    ["name"] = row[8],
                    ["L"] = row[10],
                    ["qty"] = row[11],
                    ["std"] = row[2],
                };
                if (!ValidationJson.JsonDeepEquals(want, got))
                    diffs.Add(new JsonObject { [pos] = new JsonObject { ["expected"] = want, ["actual"] = got } });

                var unit = double.Parse(row[12].Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture);
                var expUnit = ValidationJson.RoundEven(nm * L / 1000.0 + 1e-9, 2);
                if (!ValidationJson.Close(unit, expUnit, 1e-9))
                    diffs.Add(new JsonObject { [pos] = new JsonObject { ["unit_mass"] = unit, ["expected"] = expUnit } });

                var tot = double.Parse(row[13].Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture);
                rnd.Add(new JsonObject
                {
                    ["pos"] = pos,
                    ["row_total"] = tot,
                    ["qty_x_rounded_unit"] = ValidationJson.RoundEven(n * unit, 2),
                    ["nominal"] = ValidationJson.RoundEven(n * L / 1000.0 * nm, 3),
                    ["fok_unit_mass"] = ValidationJson.DeepClone(q["unit_mass_kg"]),
                });
                if (!ValidationJson.Close(tot, ValidationJson.RoundEven(n * unit, 2), 1e-6))
                    diffs.Add(new JsonObject { [pos] = new JsonObject { ["row_total"] = tot, ["expected"] = ValidationJson.RoundEven(n * unit, 2) } });
            }

            rules.Add(MakeRule("SCH-001", "ADSK spec rows: position, designation, name, length, quantity, unit mass",
                Ok(diffs.Count == 0), "rows per input", diffs.Count > 0 ? diffs : JsonValue.Create("all rows"), "schedule body as displayed"));
            rules.Add(MakeRule("SCH-ROUND-001", "template rounds unit mass before multiplying (row totals differ from nominal)",
                "UNKNOWN", "engineer decision: template behaviour vs FOK steel consumption", rnd, "ADSK formula Расч_Масса ед.кг"));

            var mat = FindDecision(decisions, "SPEC-MATERIALS");
            if (mat is not null)
            {
                var wantMat = ValidationJson.RequireObject(mat["value"], "SPEC-MATERIALS.value");
                var concreteText = ValidationJson.RequireString(wantMat["concrete"], "SPEC-MATERIALS.concrete");
                var concKey = concreteText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[^1].Replace('B', 'В');
                var volF2 = ValidationJson.RequireDouble(wantMat["volume_m3"], "SPEC-MATERIALS.volume_m3").ToString("F2", CultureInfo.InvariantCulture);
                var volComma = volF2.Replace('.', ',');

                var scoped = ValidationJson.RequireArray(D["schedules"], "data.schedules")
                    .OfType<JsonObject>()
                    .Where(s => s["body_rows"] is JsonArray &&
                                (s["filters"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Any(flt =>
                                    string.Equals(ValidationJson.GetOptionalString(flt, "type"), "Equal", StringComparison.Ordinal) &&
                                    string.Equals(ValidationJson.GetOptionalString(flt, "value"), mark, StringComparison.Ordinal)))
                    .ToList();

                var hits = new List<JsonArray>();
                foreach (var s in scoped)
                {
                    foreach (var r in (s["body_rows"] as JsonArray ?? new JsonArray()).OfType<JsonArray>())
                    {
                        var cells = r.Select(x => ValidationJson.NodeAsString(x) ?? "").ToList();
                        if (cells.Any(cell => cell.Contains("Бетон", StringComparison.Ordinal) && cell.Replace('B', 'В').Contains(concKey, StringComparison.Ordinal)))
                            hits.Add(r);
                    }
                }
                var volOk = hits.Any(r => r.Select(x => ValidationJson.NodeAsString(x) ?? "").Any(cell => cell.Contains(volF2, StringComparison.Ordinal) || cell.Contains(volComma, StringComparison.Ordinal)));

                JsonNode rowsVal;
                if (hits.Count > 0)
                {
                    var hArr = new JsonArray();
                    for (var i = 0; i < Math.Min(2, hits.Count); i++)
                        hArr.Add(hits[i].DeepClone());
                    rowsVal = hArr;
                }
                else
                {
                    rowsVal = JsonValue.Create("no concrete row in the schedules of this mark")!;
                }

                rules.Add(MakeRule(
                    "SCH-MAT-001", "specification lists the concrete (source: 'Материалы', concrete class, volume in m3)",
                    Ok(hits.Count > 0 && volOk),
                    ValidationJson.DeepClone(wantMat),
                    new JsonObject
                    {
                        ["rows"] = rowsVal,
                        ["schedules_scoped_to_mark"] = new JsonArray(scoped.Select(s => (JsonNode)JsonValue.Create(ValidationJson.RequireString(s["name"], "s.name"))!).ToArray()),
                    },
                    $"source decision SPEC-MATERIALS ({ValidationJson.GetOptionalString(mat, "status")})"));
            }

            var order = new List<string>();
            foreach (var rowArr in bodyRows)
            {
                var first = rowArr.Select(x => ValidationJson.NodeAsString(x) ?? "").FirstOrDefault(x => x.Trim().Length > 0) ?? "";
                if (rowsByPos.ContainsKey(first))
                    order.Add(first);
            }
            var dord = FindDecision(decisions, "SPEC-ORDER");
            var wantOrder = dord?["value"] is JsonArray dordArr
                ? dordArr.Select(x => ValidationJson.RequireString(x, "SPEC-ORDER[]")).ToList()
                : reqs.Select(q => ValidationJson.RequireString(q["pos"], "q.pos")).ToList();

            var orderMatch = order.SequenceEqual(wantOrder, StringComparer.Ordinal);
            rules.Add(MakeRule(
                "SCH-ORDER-001", "specification rows in the approved position order",
                dord is not null ? (orderMatch ? "PASS" : "FAIL") : "UNKNOWN",
                new JsonArray(wantOrder.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                new JsonArray(order.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                $"decision SPEC-ORDER ({ValidationJson.GetOptionalString(dord, "status") ?? "absent"}); template sort kept, position level inserted in the copy"));
        }

        // ---------------- VRS-001
        var vrs = inp["steel_consumption_vrs_kg"] as JsonObject ?? new JsonObject();
        var byCd = new Dictionary<(string Cls, string D), double>();
        var unknownCls = new List<string>();
        foreach (var r in rebar)
        {
            var btName = ValidationJson.RequireString(r["bar_type"], "r.bar_type");
            var cls = btName.Split(' ')[0];
            var dKey = ValidationJson.FormatDiameter(ValidationJson.RequireDouble(r["model_bar_diameter_mm"], "d"));
            var nm = (((rebarClasses[cls] as JsonObject)?["nominal_linear_mass_kg_m"] as JsonObject)?[dKey] as JsonObject) is JsonObject nmObj
                ? ValidationJson.GetOptionalDouble(nmObj, "value")
                : null;
            if (!nm.HasValue)
            {
                unknownCls.Add(btName);
                continue;
            }
            var mass = ValidationJson.RequireDouble(r["quantity"], "qty") * ValidationJson.RequireDouble(r["bar_length_mm"], "len") / 1000.0 * nm.Value;
            byCd[(cls, dKey)] = byCd.GetValueOrDefault((cls, dKey)) + mass;
        }

        var wantCls = reqs.Select(q => ParseClass(ValidationJson.RequireString(q["steel_fok"], "steel_fok")).Cls).ToHashSet(StringComparer.Ordinal);
        var wantD = reqs.Select(q => $"d{ValidationJson.FormatDiameter(ValidationJson.RequireDouble(q["diameter_mm"], "d"))}").ToHashSet(StringComparer.Ordinal);

        var gotCd = new JsonObject();
        foreach (var ((cls, dk), v) in byCd.OrderBy(kv => kv.Key.Cls, StringComparer.Ordinal).ThenBy(kv => kv.Key.D, StringComparer.Ordinal))
            gotCd[$"{cls} d{dk}"] = ValidationJson.RoundEven(v, 3);

        var perD = new Dictionary<string, double>(StringComparer.Ordinal);
        var perDOrder = new List<string>();
        foreach (var (_, dk) in byCd.Keys)
        {
            var key = "d" + dk;
            if (!perD.ContainsKey(key))
            {
                perDOrder.Add(key);
                perD[key] = ValidationJson.RoundEven(byCd.Where(kv => kv.Key.D == dk).Sum(kv => kv.Value), 3);
            }
        }

        var total = byCd.Values.Sum();
        var vrsProblems = new JsonArray();
        if (unknownCls.Count > 0)
            vrsProblems.Add(new JsonObject { ["no verified kg/m"] = new JsonArray(unknownCls.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()) });

        var actualClsSet = byCd.Keys.Select(k => k.Cls).ToHashSet(StringComparer.Ordinal);
        if (!actualClsSet.SetEquals(wantCls))
        {
            vrsProblems.Add(new JsonObject
            {
                ["classes"] = new JsonArray(actualClsSet.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                ["expected"] = new JsonArray(wantCls.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
            });
        }

        var actualDSet = perD.Keys.ToHashSet(StringComparer.Ordinal);
        if (!actualDSet.SetEquals(wantD))
        {
            vrsProblems.Add(new JsonObject
            {
                ["diameters"] = new JsonArray(actualDSet.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                ["expected"] = new JsonArray(wantD.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
            });
        }

        foreach (var k in perDOrder)
        {
            var v = perD[k];
            if (vrs.TryGetPropertyValue(k, out var expNode) && ValidationJson.TryGetDouble(expNode, out var expV))
            {
                if (ValidationJson.RoundEven(v + 1e-9, 1) != expV)
                    vrsProblems.Add(new JsonObject { [k] = ValidationJson.RoundEven(v, 3), ["expected_0.1"] = ValidationJson.DeepClone(expNode) });
            }
        }

        var expTotal = ValidationJson.GetOptionalDouble(vrs, "total");
        if (!expTotal.HasValue || ValidationJson.RoundEven(total + 1e-9, 1) != expTotal.Value)
            vrsProblems.Add(new JsonObject { ["total"] = ValidationJson.RoundEven(total, 3), ["expected_0.1"] = ValidationJson.DeepClone(vrs["total"]) });

        rules.Add(MakeRule(
            "VRS-001", "steel consumption by class and diameter from the model (unrounded nominal mass) = input ВРС",
            Ok(vrsProblems.Count == 0),
            ValidationJson.DeepClone(vrs),
            new JsonObject
            {
                ["by_class_diameter_kg"] = gotCd,
                ["total_unrounded_kg"] = ValidationJson.RoundEven(total, 4),
                ["problems"] = vrsProblems,
            },
            "collector quantities x lengths x profile kg/m; rounding only at comparison (0.1 kg)"));

        return BuildReport(inp, profile, snap, inv, rules);
    }

    private static List<JsonObject> GeometryRules(
        JsonObject inp,
        JsonObject f,
        List<JsonObject> rebar,
        Dictionary<string, List<JsonObject>> byPos,
        JsonObject? decisions)
    {
        var outRules = new List<JsonObject>();
        var c = ValidationJson.RequireObject(inp["concrete"], "concrete");
        var bl = ValidationJson.RequireDouble(ValidationJson.RequireArray(c["base_mm"], "base_mm")[0], "bl");
        var pl = ValidationJson.RequireDouble(ValidationJson.RequireArray(c["pedestal_mm"], "pedestal_mm")[0], "pl");
        var el = ValidationJson.RequireObject(c["elevations_m"], "elevations_m");
        var zb = ValidationJson.RoundInt(ValidationJson.RequireDouble(el["bottom_base"], "bottom_base") * 1000.0);
        var ztp = ValidationJson.RoundInt(ValidationJson.RequireDouble(el["top_pedestal"], "top_pedestal") * 1000.0);
        var cov = ValidationJson.RequireObject(inp["covers_mm"], "covers_mm");
        var covBaseBottom = ValidationJson.RequireDouble(cov["base_bottom"], "cov.base_bottom");
        var covBaseEdge = ValidationJson.RequireDouble(cov["base_edge_bar_offset"], "cov.base_edge_bar_offset");

        HostMesh? mesh = f["solid_mesh"] is JsonObject meshObj ? new HostMesh(meshObj) : null;
        var perBar = new List<JsonObject>();
        var unsupported = new List<JsonObject>();
        var flat = new List<BarSegment>();

        foreach (var r in rebar)
        {
            var rad = ValidationJson.RequireDouble(r["model_bar_diameter_mm"], "d") / 2.0;
            var positions = ValidationJson.RequireArray(r["positions"], "r.positions");
            for (var i = 0; i < positions.Count; i++)
            {
                var segsNode = positions[i];
                if (segsNode is not JsonArray segs || segs.Count != 1)
                {
                    unsupported.Add(new JsonObject
                    {
                        ["rebar"] = ValidationJson.DeepClone(r["id"]),
                        ["bar"] = i,
                        ["segments"] = segsNode is JsonArray sa ? JsonValue.Create(sa.Count) : ValidationJson.DeepClone(segsNode),
                    });
                    continue;
                }
                var seg = ValidationJson.RequireArray(segs[0], "seg");
                var p0 = Vec3.FromJsonArray(ValidationJson.RequireArray(seg[0], "p0"), "p0");
                var p1 = Vec3.FromJsonArray(ValidationJson.RequireArray(seg[1], "p1"), "p1");
                flat.Add(new BarSegment(r["id"], i, p0, p1, rad));
                if (mesh is not null)
                {
                    var chk = BarGeometry.BarCheck(mesh, p0, p1, rad);
                    chk["rebar"] = ValidationJson.DeepClone(r["id"]);
                    chk["bar"] = i;
                    perBar.Add(chk);
                }
            }
        }

        if (mesh is null)
        {
            outRules.Add(MakeRule("GEO-BAR-001", "every bar inside the actual host solid (axis + radius, flat ends)", "UNKNOWN",
                "host mesh", null, "snapshot has no host mesh (collector before B2.1); inclusion and clear distances not verified"));
        }
        else
        {
            var bad = perBar.Where(b => ValidationJson.GetOptionalBool(b, "ok") != true).ToList();
            var violArr = new JsonArray();
            for (var i = 0; i < Math.Min(5, bad.Count); i++)
                violArr.Add(bad[i].DeepClone());
            var unsupArr = new JsonArray();
            for (var i = 0; i < Math.Min(5, unsupported.Count); i++)
                unsupArr.Add(unsupported[i].DeepClone());

            outRules.Add(MakeRule(
                "GEO-BAR-001", "every bar inside the actual host solid (axis samples, lateral clear >= 0, end gaps >= 0)",
                bad.Count > 0 ? "FAIL" : (unsupported.Count > 0 ? "UNKNOWN" : "PASS"),
                new JsonObject { ["bars"] = perBar.Count + unsupported.Count },
                new JsonObject { ["checked"] = perBar.Count, ["violations"] = violArr, ["unsupported_shapes"] = unsupArr },
                "collector host mesh (Face.Triangulate), ray casting + point-triangle distances"));
        }

        var pwRes = BarGeometry.Pairwise(flat);
        outRules.Add(MakeRule("GEO-CLASH-001", "no two bars intersect (all pairs, incl. same set); touches reported separately",
            Ok(ValidationJson.RequireArray(pwRes["clashes"], "clashes").Count == 0),
            "d >= r1 + r2 - 0.5", pwRes, "segment-segment distance of bar axes"));

        var reqs = ValidationJson.RequireArray(inp["reinforcement_approved_c230968"], "reinforcement_approved_c230968").OfType<JsonObject>().ToList();
        var roles = reqs.ToDictionary(q => ValidationJson.RequireString(q["pos"], "pos"), q => ValidationJson.RequireString(q["role"], "role"), StringComparer.Ordinal);

        var rep = new JsonObject();
        var repMin = new Dictionary<string, (double Lat, double End)>(StringComparer.Ordinal);
        var repOrder = new List<string>();
        foreach (var b in perBar)
        {
            var bRebarId = ValidationJson.RequireInt64(b["rebar"], "b.rebar");
            string? pos = null;
            foreach (var (pKey, lst) in byPos)
            {
                if (lst.Any(r => ValidationJson.GetOptionalInt64(r, "id") == bRebarId))
                {
                    pos = pKey;
                    break;
                }
            }
            var k = pos is not null && roles.TryGetValue(pos, out var rl) ? rl : "?";
            if (!repMin.TryGetValue(k, out var cur))
            {
                cur = (1e9, 1e9);
                repOrder.Add(k);
            }
            var latVal = ValidationJson.GetOptionalDouble(b, "lateral_clear_mm") ?? 1e9;
            var ends = ValidationJson.RequireArray(b["end_gaps_mm"], "end_gaps_mm");
            var e0 = ValidationJson.TryGetDouble(ends[0], out var ev0) ? ev0 : 1e9;
            var e1 = ValidationJson.TryGetDouble(ends[1], out var ev1) ? ev1 : 1e9;
            repMin[k] = (
                ValidationJson.RoundEven(Math.Min(cur.Lat, latVal), 3),
                ValidationJson.RoundEven(Math.Min(cur.End, Math.Min(e0, e1)), 3));
        }
        foreach (var k in repOrder)
        {
            var (lat, end) = repMin[k];
            rep[k] = new JsonObject { ["lateral_min_mm"] = lat, ["end_gap_min_mm"] = end };
        }

        outRules.Add(MakeRule("CV-MEAS-001", "measured clear distances (bar surface to concrete face) per role",
            rep.Count > 0 && mesh is not null ? "PASS" : "UNKNOWN",
            "reported", rep, "actual host solid; axis offset and clear cover are distinct quantities"));
        outRules.Add(MakeRule("CV-HOST-001", "host RebarCoverType parameters vs measured distances (parameters are not proof of cover)",
            "UNKNOWN",
            new JsonObject { ["bottom_design_clear_mm"] = ValidationJson.DeepClone(cov["base_bottom"]) },
            new JsonObject { ["host_cover"] = ValidationJson.DeepClone(f["cover"]), ["measured"] = rep.DeepClone() },
            "only the bottom cover comes from design input; top/other are template defaults"));

        List<JsonObject> SetsOf(string roleName)
        {
            var list = new List<JsonObject>();
            foreach (var (pKey, lst) in byPos)
                if (roles.TryGetValue(pKey, out var rl) && string.Equals(rl, roleName, StringComparison.Ordinal))
                    list.AddRange(lst);
            return list;
        }

        static List<(double[] P0, double[] P1)> Axes(JsonObject r)
        {
            var res = new List<(double[], double[])>();
            foreach (var segNode in ValidationJson.RequireArray(r["positions"], "positions"))
            {
                if (segNode is JsonArray segs && segs.Count == 1 && segs[0] is JsonArray seg && seg.Count >= 2 &&
                    seg[0] is JsonArray p0 && seg[1] is JsonArray p1)
                {
                    res.Add((
                        new[] { ValidationJson.RequireDouble(p0[0], "p0x"), ValidationJson.RequireDouble(p0[1], "p0y"), ValidationJson.RequireDouble(p0[2], "p0z") },
                        new[] { ValidationJson.RequireDouble(p1[0], "p1x"), ValidationJson.RequireDouble(p1[1], "p1y"), ValidationJson.RequireDouble(p1[2], "p1z") }));
                }
            }
            return res;
        }

        static string StatusFor(JsonObject? dec, bool ok)
        {
            if (!ok) return "FAIL";
            var st = ValidationJson.GetOptionalString(dec, "status");
            return st is "from_source" or "confirmed" ? "PASS" : "UNKNOWN";
        }

        // mesh
        var meshSets = SetsOf("base_mesh_xy");
        if (meshSets.Count > 0)
        {
            var info = new JsonArray();
            var infoData = new List<(string Along, List<double> Steps, int Intervals, double[] EdgeOffset, List<double> Midpoints, double ZAxis, double BottomClear)>();
            foreach (var r in meshSets)
            {
                var bb = Axes(r);
                var alongX = Math.Abs(bb[0].P1[0] - bb[0].P0[0]) > Math.Abs(bb[0].P1[1] - bb[0].P0[1]);
                var ax = alongX ? 1 : 0;
                var vals = bb.Select(p => p.P0[ax]).Order().ToList();
                var gaps = Enumerable.Range(0, vals.Count - 1).Select(i => ValidationJson.RoundEven(vals[i + 1] - vals[i], 3)).Distinct().Order().ToList();
                var mids = bb.Select(p => ValidationJson.RoundEven((p.P0[1 - ax] + p.P1[1 - ax]) / 2.0, 3)).Distinct().Order().ToList();
                var zc = ValidationJson.RoundEven(bb[0].P0[2], 3);
                var edgeOff = new[] { ValidationJson.RoundEven(bl / 2.0 - Math.Abs(vals[0]), 3), ValidationJson.RoundEven(bl / 2.0 - Math.Abs(vals[^1]), 3) };
                var botClear = ValidationJson.RoundEven(zc - ValidationJson.RequireDouble(r["model_bar_diameter_mm"], "d") / 2.0 - zb, 3);
                var along = alongX ? "x" : "y";
                infoData.Add((along, gaps, bb.Count - 1, edgeOff, mids, zc, botClear));
                info.Add(new JsonObject
                {
                    ["set"] = ValidationJson.DeepClone(r["id"]),
                    ["along"] = along,
                    ["count"] = bb.Count,
                    ["steps"] = new JsonArray(gaps.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                    ["intervals"] = bb.Count - 1,
                    ["edge_axis_offset"] = new JsonArray(edgeOff[0], edgeOff[1]),
                    ["midpoints"] = new JsonArray(mids.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                    ["z_axis"] = zc,
                    ["bottom_clear"] = botClear,
                });
            }

            var qMesh = reqs.First(x => ValidationJson.GetOptionalString(x, "role") == "base_mesh_xy");
            var decE = FindDecision(decisions, "MESH-EDGE");
            var expE = decE?["value"] as JsonObject ?? new JsonObject
            {
                ["outer_bar_axis_offset_mm"] = ValidationJson.NumberNode(covBaseEdge),
                ["step_mm"] = ValidationJson.DeepClone(qMesh["step_mm"]),
                ["intervals"] = ValidationJson.RequireInt64(qMesh["qty"], "qty") / 2 - 1,
            };
            var expStep = ValidationJson.RequireDouble(expE["step_mm"], "expE.step_mm");
            var expIntervals = ValidationJson.RequireInt64(expE["intervals"], "expE.intervals");
            var expOuterOff = ValidationJson.RequireDouble(expE["outer_bar_axis_offset_mm"], "expE.outer_bar_axis_offset_mm");
            var okE = infoData.All(i =>
                i.Steps.Count == 1 && i.Steps[0] == expStep &&
                i.Intervals == expIntervals &&
                i.EdgeOffset.All(o => Math.Abs(o - expOuterOff) <= 0.5) &&
                i.Midpoints.Count == 1 && i.Midpoints[0] == 0.0);

            outRules.Add(MakeRule(
                "GEO-MESH-001", "mesh, both directions: count, step, intervals, outer axis offset, centred bars",
                StatusFor(decE ?? new JsonObject { ["status"] = "from_source" }, okE),
                expE.DeepClone(), info, "bar axes from the collector"));

            var lower = infoData.OrderBy(i => i.ZAxis).First();
            outRules.Add(MakeRule(
                "CV-BOT-001", "lower mesh layer: clear cover to the base bottom = input",
                Ok(Math.Abs(lower.BottomClear - covBaseBottom) <= 0.5),
                ValidationJson.DeepClone(cov["base_bottom"]), lower.BottomClear,
                "lowest bar surface vs base bottom elevation"));

            var decL = FindDecision(decisions, "MESH-LAYER");
            var wantLower = ValidationJson.GetOptionalString(decL?["value"] as JsonObject, "lower_layer_along");
            outRules.Add(MakeRule(
                "GEO-MESH-002", "lower mesh layer direction per source",
                decL is not null ? StatusFor(decL, string.Equals(wantLower, lower.Along, StringComparison.Ordinal)) : "UNKNOWN",
                wantLower, lower.Along, $"decision MESH-LAYER ({ValidationJson.GetOptionalString(decL, "status") ?? "absent"})"));
        }

        // pedestal verticals
        var vs = SetsOf("pedestal_vertical");
        if (vs.Count > 0)
        {
            var rowsArr = new JsonArray();
            var rowsData = new List<(JsonNode? SetId, string Normal, double RowAxis, int Count, List<double> Steps, bool Vertical, double BottomGap, double TopGap)>();
            foreach (var r in vs)
            {
                var bb = Axes(r);
                var xs = bb.Select(p => ValidationJson.RoundEven(p.P0[0], 3)).Distinct().Order().ToList();
                var ys = bb.Select(p => ValidationJson.RoundEven(p.P0[1], 3)).Distinct().Order().ToList();
                var normal = xs.Count == 1 ? "x" : (ys.Count == 1 ? "y" : "?");
                var spread = normal == "x" ? ys : xs;
                var rowAxis = (normal == "x" ? xs : ys)[0];
                var steps = Enumerable.Range(0, spread.Count - 1).Select(i => ValidationJson.RoundEven(spread[i + 1] - spread[i], 3)).Distinct().Order().ToList();
                var vertical = bb.All(p => Math.Abs(p.P0[0] - p.P1[0]) < 0.5 && Math.Abs(p.P0[1] - p.P1[1]) < 0.5);
                var botGap = ValidationJson.RoundEven(bb.Min(p => Math.Min(p.P0[2], p.P1[2])) - zb, 3);
                var topGap = ValidationJson.RoundEven(ztp - bb.Max(p => Math.Max(p.P0[2], p.P1[2])), 3);
                rowsData.Add((r["id"], normal, rowAxis, bb.Count, steps, vertical, botGap, topGap));
                rowsArr.Add(new JsonObject
                {
                    ["set"] = ValidationJson.DeepClone(r["id"]),
                    ["row_on_faces_normal_to"] = normal,
                    ["row_axis"] = rowAxis,
                    ["count"] = bb.Count,
                    ["steps"] = new JsonArray(steps.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                    ["vertical"] = vertical,
                    ["bottom_gap"] = botGap,
                    ["top_gap"] = topGap,
                });
            }

            var decR = FindDecision(decisions, "VERT-ROWS");
            var wantR = decR?["value"] as JsonObject;
            var okR = decR is not null && wantR is not null &&
                      rowsData.All(x =>
                          string.Equals(x.Normal, ValidationJson.GetOptionalString(wantR, "rows_on_faces_normal_to"), StringComparison.Ordinal) &&
                          x.Vertical &&
                          x.Count == ValidationJson.RequireInt64(wantR["per_row"], "per_row") &&
                          x.Steps.Count == 1 && x.Steps[0] == ValidationJson.RequireDouble(wantR["step_mm"], "step_mm") &&
                          Math.Abs(Math.Abs(x.RowAxis) - (pl / 2.0 - ValidationJson.RequireDouble(wantR["row_axis_offset_mm"], "row_axis_offset_mm"))) <= 0.5) &&
                      rowsData.Select(x => ValidationJson.RoundInt(x.RowAxis)).Distinct().Count() == rowsData.Count;

            outRules.Add(MakeRule(
                "GEO-VERT-001", "pedestal verticals: rows on the source faces, axis offset, count, step, vertical",
                decR is not null ? StatusFor(decR, okR) : "UNKNOWN",
                wantR is not null && wantR.Count > 0 ? wantR.DeepClone() : JsonValue.Create("decision VERT-ROWS absent"),
                rowsArr, $"decision VERT-ROWS ({ValidationJson.GetOptionalString(decR, "status") ?? "absent"})"));

            var decV = FindDecision(decisions, "VERT-ENDS");
            var wantV = decV?["value"] as JsonObject ?? new JsonObject();
            var wantTopGap = ValidationJson.GetOptionalDouble(wantV, "top_gap_mm");
            var okV = rowsData.All(x => Math.Abs(x.BottomGap - covBaseBottom) <= 0.5 && (!wantTopGap.HasValue || Math.Abs(x.TopGap - wantTopGap.Value) <= 0.5));
            var vertEndsAct = new JsonArray();
            foreach (var x in rowsData)
            {
                vertEndsAct.Add(new JsonObject
                {
                    ["set"] = ValidationJson.DeepClone(x.SetId),
                    ["bottom_gap"] = x.BottomGap,
                    ["top_gap"] = x.TopGap,
                });
            }
            outRules.Add(MakeRule(
                "GEO-VERT-002", "pedestal verticals: end positions (not dimensioned on the source)",
                !okV ? "FAIL" : "UNKNOWN",
                wantV.DeepClone(), vertEndsAct,
                $"decision VERT-ENDS ({ValidationJson.GetOptionalString(decV, "status") ?? "absent"}); engineer to confirm"));
        }

        // pedestal transverse straight
        var ts = SetsOf("pedestal_transverse_straight");
        if (ts.Count > 0)
        {
            var infoArr = new JsonArray();
            var infoData = new List<(string Along, List<double> Levels, List<double> OffsetAxis)>();
            foreach (var r in ts)
            {
                var bb = Axes(r);
                var along = Math.Abs(bb[0].P1[1] - bb[0].P0[1]) > Math.Abs(bb[0].P1[0] - bb[0].P0[0]) ? "y" : "x";
                var levels = bb.Select(p => ValidationJson.RoundEven(p.P0[2], 3)).Distinct().OrderByDescending(z => z).ToList();
                var offsets = bb.Select(p => ValidationJson.RoundEven(along == "y" ? p.P0[0] : p.P0[1], 3)).Distinct().Order().ToList();
                infoData.Add((along, levels, offsets));
                infoArr.Add(new JsonObject
                {
                    ["set"] = ValidationJson.DeepClone(r["id"]),
                    ["along"] = along,
                    ["count"] = bb.Count,
                    ["levels"] = new JsonArray(levels.Select(z => (JsonNode)JsonValue.Create(z)!).ToArray()),
                    ["offset_axis"] = new JsonArray(offsets.Select(o => (JsonNode)JsonValue.Create(o)!).ToArray()),
                });
            }

            var decT = FindDecision(decisions, "TIE-LAYOUT");
            var wantT = (decT?["value"] as JsonObject)?.DeepClone().AsObject() ?? new JsonObject();
            double? expOff = null;
            if (ValidationJson.GetOptionalBool(wantT, "in_vertical_rows") == true)
            {
                var rowsV = FindDecision(decisions, "VERT-ROWS")?["value"] as JsonObject;
                if (rowsV is not null && rowsV.Count > 0)
                {
                    var axis = pl / 2.0 - ValidationJson.RequireDouble(rowsV["row_axis_offset_mm"], "row_axis_offset_mm");
                    var axisDelta = ValidationJson.RequireDouble(wantT["axis_offset_from_row_axis_mm"], "axis_offset_from_row_axis_mm");
                    expOff = ValidationJson.GetOptionalString(wantT, "side") == "inside" ? axis - axisDelta : axis + axisDelta;
                }
            }

            var wantLevels = (wantT["levels_z_mm"] as JsonArray ?? new JsonArray())
                .Select(x => ValidationJson.RequireDouble(x, "levels_z_mm[]")).ToList();
            var okT = decT is not null && infoData.All(i =>
                string.Equals(i.Along, ValidationJson.GetOptionalString(wantT, "along"), StringComparison.Ordinal) &&
                i.Levels.SequenceEqual(wantLevels) &&
                (!expOff.HasValue || i.OffsetAxis.All(o => Math.Abs(Math.Abs(o) - expOff.Value) <= 0.5)));

            if (expOff.HasValue)
                wantT["expected_abs_axis_mm"] = expOff.Value;

            outRules.Add(MakeRule(
                "GEO-TIE-001", "straight pedestal bars: direction, row position, levels (levels not on the source)",
                decT is null ? "UNKNOWN" : (!okT ? "FAIL" : "UNKNOWN"),
                wantT, infoArr, $"decision TIE-LAYOUT ({ValidationJson.GetOptionalString(decT, "status") ?? "absent"})"));
        }

        var openDec = new JsonArray();
        if (decisions?["decisions"] is JsonArray decArr)
        {
            foreach (var d in decArr.OfType<JsonObject>())
            {
                var st = ValidationJson.GetOptionalString(d, "status");
                if (st is not ("from_source" or "confirmed"))
                    openDec.Add(ValidationJson.DeepClone(d["id"]));
            }
        }
        outRules.Add(MakeRule(
            "LAYOUT-001", "layout decisions not yet confirmed by the engineer",
            openDec.Count > 0 || decisions is null ? "UNKNOWN" : "PASS",
            "all decisions from_source/confirmed",
            decisions is not null ? openDec : JsonValue.Create("no decisions file"),
            "examples/fm1_layout_decisions.json"));

        return outRules;
    }

    private static Dictionary<string, JsonObject> IndexByName(JsonArray arr)
    {
        var map = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var item in arr.OfType<JsonObject>())
            map[ValidationJson.RequireString(item["name"], "item.name")] = item;
        return map;
    }

    private static bool StrippedEquals(JsonObject a, JsonObject b) =>
        ValidationJson.JsonDeepEquals(StripElement(a), StripElement(b));

    private static JsonObject StripElement(JsonObject e)
    {
        var keep = new JsonObject();
        foreach (var p in (e["params"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var builtin = p["builtin"] is JsonNode bn ? ValidationJson.NodeAsString(bn) ?? "None" : "None";
            var key = ValidationJson.RequireString(p["name"], "p.name") + "|" + builtin;
            keep[key] = new JsonArray(ValidationJson.DeepClone(p["value"]), ValidationJson.DeepClone(p["value_internal"]));
        }
        return new JsonObject
        {
            ["name"] = ValidationJson.DeepClone(e["name"]),
            ["params"] = keep,
            ["material"] = ValidationJson.DeepClone(e["material"]),
            ["asset"] = ValidationJson.DeepClone(e["structural_asset_id"]),
        };
    }

    private static string FormatPyRepr(JsonNode? node)
    {
        if (node is null) return "None";
        if (node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String)
            return $"'{jv.GetValue<string>()}'";
        return ValidationJson.NodeAsString(node) ?? "None";
    }
}
