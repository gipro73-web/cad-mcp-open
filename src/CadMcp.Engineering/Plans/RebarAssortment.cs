using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CadMcp.Engineering.Standards;

namespace CadMcp.Engineering.Plans;

/// <summary>
/// Universal rebar assortment extension request builder.
/// Exact port of <c>core/cadmcp/plans/rebar_assortment.py</c>.
/// </summary>
public static class RebarAssortment
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>Formats nominal diameter as ADSK type names write it: <c>10</c>, <c>4.5</c>.</summary>
    public static string FormatDiameter(double d) =>
        d.ToString("G", CultureInfo.InvariantCulture);

    /// <summary>
    /// Replaces the standalone class token <paramref name="srcCls"/> by <paramref name="dstCls"/>
    /// (e.g. А500 -> А500С, never inside А500С or А5000).
    /// </summary>
    public static string? Reclass(string? text, string srcCls, string dstCls)
    {
        if (text is null)
            return null;
        var pattern = $@"(?<![0-9A-Za-zА-Яа-я]){Regex.Escape(srcCls)}(?![0-9A-Za-zА-Яа-я])";
        return Regex.Replace(text, pattern, _ => dstCls, RegexOptions.CultureInvariant, RegexTimeout);
    }

    public static IReadOnlyList<double> DiametersFor(JsonObject spec)
    {
        var ds = spec["diameters"];
        if (ds is JsonValue jv && jv.GetValueKind() == JsonValueKind.String &&
            string.Equals(jv.GetValue<string>(), "gost34028.A500C_ASSORTMENT_MM", StringComparison.Ordinal))
        {
            return Gost34028.A500CAssortmentMm.ToList();
        }
        if (ds is JsonArray arr)
        {
            var result = new List<double>(arr.Count);
            foreach (var item in arr)
                result.Add(JsonUtil.RequireDouble(item, "diameters[]"));
            return result;
        }
        throw new ArgumentException($"unsupported diameters spec {ds?.ToJsonString() ?? "null"}");
    }

    /// <summary>
    /// Returns <c>{"request": &lt;host args&gt;, "plan": [...], "skipped": [...], "standard": ...}</c> for one target class.
    /// </summary>
    public static JsonObject BuildRequest(
        JsonObject profile,
        string targetClass,
        JsonArray barTypes,
        JsonObject? sourceParams = null,
        IReadOnlyList<double>? diameters = null,
        bool dryRun = true)
    {
        var ra = JsonUtil.RequireObject(profile["rebar_assortment"], "rebar_assortment");
        var classes = JsonUtil.RequireObject(ra["classes"], "rebar_assortment.classes");
        if (!classes.TryGetPropertyValue(targetClass, out var specNode) || specNode is not JsonObject spec)
            throw new KeyNotFoundException($"Target rebar class '{targetClass}' is not defined in rebar_assortment.classes.");

        var pat = JsonUtil.GetOptionalString(ra, "name_pattern") ?? "{cls} Ø{d}";
        var byName = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var bNode in barTypes)
        {
            var b = JsonUtil.RequireObject(bNode, "bar_types[]");
            var name = JsonUtil.RequireString(b["name"], "bar_types[].name");
            byName[name] = b;
        }

        var sourceClassesArr = JsonUtil.RequireArray(spec["source_classes"], "spec.source_classes");
        var sourceClasses = new List<string>(sourceClassesArr.Count);
        foreach (var sc in sourceClassesArr)
            sourceClasses.Add(JsonUtil.RequireString(sc, "spec.source_classes[]"));

        var sourceCodes = JsonUtil.RequireObject(spec["source_codes"], "spec.source_codes");
        var typeParamsSpec = spec["type_params"] as JsonObject;

        var items = new JsonArray();
        var plan = new JsonArray();
        var skipped = new JsonArray();

        var targetDiameters = diameters is { Count: > 0 } ? diameters : DiametersFor(spec);
        foreach (var d in targetDiameters)
        {
            var kg = Gost34028.LinearMassKgPerM(d);
            var dStr = FormatDiameter(d);
            var newName = FormatName(pat, targetClass, dStr);

            if (kg is null)
            {
                skipped.Add(new JsonObject
                {
                    ["diameter_mm"] = d,
                    ["reason"] = "diameter not in ГОСТ 34028-2016 Table 1",
                });
                continue;
            }

            string? src = null;
            string? srcCls = null;
            foreach (var c in sourceClasses)
            {
                var cand = FormatName(pat, c, dStr);
                if (byName.ContainsKey(cand))
                {
                    src = cand;
                    srcCls = c;
                    break;
                }
            }

            if (src is null || srcCls is null)
            {
                skipped.Add(new JsonObject
                {
                    ["diameter_mm"] = d,
                    ["new_name"] = newName,
                    ["reason"] = $"no source type of the same profile ({string.Join(", ", sourceClasses)}) with this diameter",
                });
                continue;
            }

            var tp = new JsonObject();
            var sp = sourceParams?[src] as JsonObject;
            if (typeParamsSpec is not null)
            {
                foreach (var (pname, tmplNode) in typeParamsSpec)
                {
                    var template = JsonUtil.RequireString(tmplNode, $"spec.type_params.{pname}");
                    string? rawSourceVal = null;
                    if (sp is not null && sp.TryGetPropertyValue(pname, out var spVal) && spVal is not null)
                    {
                        if (spVal is JsonValue jv)
                        {
                            var kind = jv.GetValueKind();
                            if (kind == JsonValueKind.String)
                                rawSourceVal = jv.GetValue<string>();
                            else if (kind != JsonValueKind.Null)
                                rawSourceVal = jv.ToJsonString();
                        }
                        else
                        {
                            rawSourceVal = spVal.ToJsonString();
                        }
                    }

                    if (!string.IsNullOrEmpty(rawSourceVal))
                        tp[pname] = new JsonObject { ["value"] = Reclass(rawSourceVal, srcCls, targetClass) };
                    else
                        tp[pname] = new JsonObject { ["value"] = template.Replace("{d}", dStr, StringComparison.Ordinal) };
                }
            }

            if (!sourceCodes.TryGetPropertyValue(srcCls, out var srcCodeNode) || srcCodeNode is null)
                throw new KeyNotFoundException($"Source class '{srcCls}' has no entry in spec.source_codes.");

            items.Add(new JsonObject
            {
                ["diameter_mm"] = d,
                ["source"] = src,
                ["source_class_code"] = JsonUtil.DeepCloneNode(srcCodeNode),
                ["new_name"] = newName,
                ["kg_per_m"] = kg.Value,
                ["type_params"] = tp,
            });

            plan.Add(new JsonObject
            {
                ["diameter_mm"] = d,
                ["new_name"] = newName,
                ["source"] = src,
                ["kg_per_m"] = kg.Value,
                ["existing"] = byName.ContainsKey(newName),
            });
        }

        var request = new JsonObject
        {
            ["target_class"] = targetClass,
            ["class_code"] = new JsonObject
            {
                ["param"] = JsonUtil.RequireString(ra["class_code_param"], "rebar_assortment.class_code_param"),
                ["value"] = JsonUtil.DeepCloneNode(spec["code"]),
            },
            ["material"] = JsonUtil.RequireString(spec["material"], "spec.material"),
            ["linear_mass"] = new JsonObject
            {
                ["param"] = JsonUtil.RequireString(ra["linear_mass_param"], "rebar_assortment.linear_mass_param"),
                ["mode"] = JsonUtil.GetOptionalString(ra, "linear_mass_mode") ?? "verify",
            },
            ["items"] = items,
            ["on_existing"] = "verify",
            ["dry_run"] = dryRun,
        };

        return new JsonObject
        {
            ["request"] = request,
            ["plan"] = plan,
            ["skipped"] = skipped,
            ["standard"] = Gost34028.Edition,
        };
    }

    private static string FormatName(string pattern, string cls, string dStr) =>
        pattern
            .Replace("{cls}", cls, StringComparison.Ordinal)
            .Replace("{d}", dStr, StringComparison.Ordinal);
}
