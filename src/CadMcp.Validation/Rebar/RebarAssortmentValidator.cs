using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CadMcp.Validation.Common;

namespace CadMcp.Validation.Rebar;

/// <summary>
/// Independent check of a rebar assortment extension (RA-001..RA-008) from baseline and post-operation collector snapshots.
/// Exact port of <c>core/cadmcp/validation/rebar_assortment.py</c>; strictly independent of <c>CadMcp.Engineering</c>.
/// </summary>
public static class RebarAssortmentValidator
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static JsonObject MakeRule(string rid, string title, string status, JsonNode? expected, JsonNode? actual) =>
        new()
        {
            ["rule"] = rid,
            ["title"] = title,
            ["status"] = status,
            ["expected"] = expected,
            ["actual"] = actual,
        };

    private static string? Reclass(string? text, string srcCls, string dstCls)
    {
        if (text is null)
            return null;
        var pattern = $@"(?<![0-9A-Za-zА-Яа-я]){Regex.Escape(srcCls)}(?![0-9A-Za-zА-Яа-я])";
        return Regex.Replace(text, pattern, _ => dstCls, RegexOptions.CultureInvariant, RegexTimeout);
    }

    private static IReadOnlyList<double> DiametersFor(JsonObject spec)
    {
        var ds = spec["diameters"];
        if (ds is JsonValue jv && jv.GetValueKind() == System.Text.Json.JsonValueKind.String &&
            string.Equals(jv.GetValue<string>(), "gost34028.A500C_ASSORTMENT_MM", StringComparison.Ordinal))
        {
            return Gost34028Reference.A500CAssortmentMm;
        }
        if (ds is JsonArray arr)
            return arr.Select(x => ValidationJson.RequireDouble(x, "diameters[]")).ToList();
        throw new ArgumentException($"unsupported diameters spec {ds?.ToJsonString() ?? "null"}");
    }

    private static string FormatName(string pattern, string cls, double d) =>
        pattern
            .Replace("{cls}", cls, StringComparison.Ordinal)
            .Replace("{d}", ValidationJson.FormatGeneral(d), StringComparison.Ordinal);

    public static JsonObject Check(JsonArray before, JsonArray after, JsonObject profile, string targetClass)
    {
        var ra = ValidationJson.RequireObject(profile["rebar_assortment"], "rebar_assortment");
        var spec = ValidationJson.RequireObject(ValidationJson.RequireObject(ra["classes"], "rebar_assortment.classes")[targetClass], $"classes.{targetClass}");
        var pat = ValidationJson.GetOptionalString(ra, "name_pattern") ?? "{cls} Ø{d}";
        var codeV = ValidationJson.RequireDouble(spec["code"], "spec.code");
        var specMaterial = ValidationJson.RequireString(spec["material"], "spec.material");
        var sourceClasses = ValidationJson.RequireArray(spec["source_classes"], "spec.source_classes")
            .Select(x => ValidationJson.RequireString(x, "source_classes[]"))
            .ToList();

        var bBy = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var t in before.OfType<JsonObject>())
            bBy[ValidationJson.RequireString(t["name"], "before[].name")] = t;

        var aBy = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var t in after.OfType<JsonObject>())
            aBy[ValidationJson.RequireString(t["name"], "after[].name")] = t;

        var rules = new List<JsonObject>();
        var req = DiametersFor(spec);

        var haveSrc = new Dictionary<double, string?>();
        foreach (var d in req)
        {
            string? found = null;
            foreach (var c in sourceClasses)
            {
                var cand = FormatName(pat, c, d);
                if (bBy.ContainsKey(cand))
                {
                    found = cand;
                    break;
                }
            }
            haveSrc[d] = found;
        }

        var missing = req.Where(d => haveSrc[d] is not null && !aBy.ContainsKey(FormatName(pat, targetClass, d))).ToList();
        var noSrc = req.Where(d => haveSrc[d] is null).ToList();

        rules.Add(MakeRule(
            "RA-001", "every required diameter with a same-profile source exists as a target type",
            missing.Count > 0 ? "FAIL" : (noSrc.Count > 0 ? "UNKNOWN" : "PASS"),
            new JsonObject { ["required"] = req.Count, ["with_source"] = req.Count - noSrc.Count },
            new JsonObject
            {
                ["missing"] = new JsonArray(missing.Select(d => (JsonNode)JsonValue.Create(d)!).ToArray()),
                ["no_same_profile_source"] = new JsonArray(noSrc.Select(d => (JsonNode)JsonValue.Create(d)!).ToArray()),
            }));

        var targets = new List<(double D, JsonObject BarType)>();
        foreach (var d in req)
        {
            var tName = FormatName(pat, targetClass, d);
            if (aBy.TryGetValue(tName, out var bt))
                targets.Add((d, bt));
        }

        var bad = new Dictionary<string, JsonArray>(StringComparer.Ordinal)
        {
            ["RA-002"] = new(),
            ["RA-003"] = new(),
            ["RA-004"] = new(),
            ["RA-005"] = new(),
            ["RA-006"] = new(),
        };

        var typeParamsSpec = spec["type_params"] as JsonObject;
        foreach (var (d, t) in targets)
        {
            var tName = ValidationJson.RequireString(t["name"], "target.name");
            var mat = ValidationJson.GetOptionalString(t, "material") ?? "";
            if (!string.Equals(mat, specMaterial, StringComparison.Ordinal))
                bad["RA-002"].Add(new JsonObject { ["name"] = tName, ["material"] = ValidationJson.DeepClone(t["material"]) });

            var cc = ValidationJson.GetOptionalDouble(t, "class_code");
            if (!cc.HasValue || Math.Abs(cc.Value - codeV) > 1e-6)
                bad["RA-003"].Add(new JsonObject { ["name"] = tName, ["class_code"] = ValidationJson.DeepClone(t["class_code"]) });

            var nomD = ValidationJson.RequireDouble(t["nominal_diameter_mm"], "nominal_diameter_mm");
            var modD = ValidationJson.RequireDouble(t["model_diameter_mm"], "model_diameter_mm");
            if (Math.Abs(nomD - d) > 1e-6 || Math.Abs(modD - d) > 1e-6)
                bad["RA-004"].Add(new JsonObject { ["name"] = tName, ["nominal"] = ValidationJson.DeepClone(t["nominal_diameter_mm"]), ["model"] = ValidationJson.DeepClone(t["model_diameter_mm"]) });

            var kg = Gost34028Reference.LinearMassKgPerM(d);
            var gotKg = ValidationJson.GetOptionalDouble(t, "linear_mass_kg_m");
            if (!gotKg.HasValue || !kg.HasValue || Math.Abs(gotKg.Value - kg.Value) > 0.0005)
                bad["RA-005"].Add(new JsonObject { ["name"] = tName, ["kg_m"] = ValidationJson.DeepClone(t["linear_mass_kg_m"]), ["gost"] = kg.HasValue ? kg.Value : null });

            var src = haveSrc[d];
            var srcCls = sourceClasses.FirstOrDefault(c => string.Equals(FormatName(pat, c, d), src, StringComparison.Ordinal));
            var srcParams = src is not null && bBy.TryGetValue(src, out var srcBt) ? srcBt["params"] as JsonObject : null;
            var tgtParams = t["params"] as JsonObject;

            if (typeParamsSpec is not null)
            {
                foreach (var (pname, tmplNode) in typeParamsSpec)
                {
                    var template = ValidationJson.RequireString(tmplNode, $"spec.type_params.{pname}");
                    string? sv = null;
                    if (srcParams is not null && srcParams.TryGetPropertyValue(pname, out var svNode) && svNode is not null)
                    {
                        var s = ValidationJson.NodeAsString(svNode);
                        if (!string.IsNullOrEmpty(s))
                            sv = s;
                    }
                    var want = sv is not null && srcCls is not null
                        ? Reclass(sv, srcCls, targetClass)
                        : template.Replace("{d}", ValidationJson.FormatGeneral(d), StringComparison.Ordinal);

                    var actualNode = tgtParams is not null && tgtParams.TryGetPropertyValue(pname, out var av) ? av : null;
                    var actualStr = actualNode is JsonValue jv && jv.GetValueKind() == System.Text.Json.JsonValueKind.String ? jv.GetValue<string>() : null;
                    var matches = actualStr is not null
                        ? string.Equals(actualStr, want, StringComparison.Ordinal)
                        : (actualNode is null && want is null);
                    if (!matches)
                    {
                        bad["RA-006"].Add(new JsonObject
                        {
                            ["name"] = tName,
                            ["param"] = pname,
                            ["value"] = ValidationJson.DeepClone(actualNode),
                            ["expected"] = want,
                        });
                    }
                }
            }
        }

        var titles = new (string Id, string Title)[]
        {
            ("RA-002", "material = class material"),
            ("RA-003", "class code = class code"),
            ("RA-004", "diameters = named diameter"),
            ("RA-005", "linear mass = ГОСТ 34028 Table 1"),
            ("RA-006", "classification parameters"),
        };

        foreach (var (rid, title) in titles)
        {
            var status = bad[rid].Count > 0 ? "FAIL" : (targets.Count > 0 ? "PASS" : "UNKNOWN");
            rules.Add(MakeRule(rid, title, status, targets.Count, bad[rid]));
        }

        var groups = new Dictionary<(double Code, double Dia), List<string>>();
        var groupOrder = new List<(double Code, double Dia)>();
        foreach (var t in after.OfType<JsonObject>())
        {
            var cc = ValidationJson.GetOptionalDouble(t, "class_code");
            if (cc.HasValue)
            {
                var key = (ValidationJson.RoundEven(cc.Value, 4), ValidationJson.RoundEven(ValidationJson.RequireDouble(t["nominal_diameter_mm"], "nominal_diameter_mm"), 3));
                if (!groups.TryGetValue(key, out var list))
                {
                    list = new List<string>();
                    groups[key] = list;
                    groupOrder.Add(key);
                }
                list.Add(ValidationJson.RequireString(t["name"], "after[].name"));
            }
        }

        var dupes = new JsonObject();
        foreach (var k in groupOrder)
        {
            var list = groups[k];
            if (list.Count > 1)
                dupes[$"{ValidationJson.FormatPyFloat(k.Code)} Ø{ValidationJson.FormatGeneral(k.Dia)}"] = new JsonArray(list.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
        }
        rules.Add(MakeRule("RA-007", "no duplicates: one bar type per (class code, diameter)", dupes.Count > 0 ? "FAIL" : "PASS", new JsonObject(), dupes));

        var changed = new JsonArray();
        var removed = new JsonArray();
        foreach (var (n, t) in bBy)
        {
            if (aBy.TryGetValue(n, out var at))
            {
                var beforeAll = t["all_params"] as JsonObject ?? new JsonObject();
                var afterAll = at["all_params"] as JsonObject ?? new JsonObject();
                if (!ValidationJson.JsonDeepEquals(afterAll, beforeAll))
                    changed.Add(n);
            }
            else
            {
                removed.Add(n);
            }
        }
        rules.Add(MakeRule(
            "RA-008", "every type of the baseline unchanged (all parameters), none removed",
            changed.Count > 0 || removed.Count > 0 ? "FAIL" : "PASS",
            bBy.Count,
            new JsonObject { ["changed"] = changed, ["removed"] = removed }));

        var pass = rules.Count(r => ValidationJson.GetOptionalString(r, "status") == "PASS");
        var fail = rules.Count(r => ValidationJson.GetOptionalString(r, "status") == "FAIL");
        var unknown = rules.Count(r => ValidationJson.GetOptionalString(r, "status") == "UNKNOWN");
        var rulesArr = new JsonArray();
        foreach (var r in rules)
            rulesArr.Add(r);

        return new JsonObject
        {
            ["schema"] = "cadmcp-rebar-assortment-check-v1",
            ["target_class"] = targetClass,
            ["standard"] = Gost34028Reference.Edition,
            ["targets"] = targets.Count,
            ["counts"] = new JsonObject { ["PASS"] = pass, ["FAIL"] = fail, ["UNKNOWN"] = unknown },
            ["status"] = fail > 0 ? "FAIL" : (unknown > 0 ? "UNKNOWN" : "PASS"),
            ["rules"] = rulesArr,
        };
    }
}
