using System.Globalization;
using System.Text.Json.Nodes;

namespace CadMcp.Engineering.Plans;

public sealed class PlanException : ArgumentException
{
    public PlanException(string message) : base(message) { }
}

public sealed record PlannedCall(
    string Key,
    string Tool,
    JsonObject Args,
    IReadOnlyList<string> DependsOn,
    string Note = "")
{
    public JsonObject ToJson()
    {
        var deps = new JsonArray();
        foreach (var d in DependsOn)
            deps.Add(JsonValue.Create(d));
        return new JsonObject
        {
            ["key"] = Key,
            ["tool"] = Tool,
            ["args"] = Args.DeepClone(),
            ["depends_on"] = deps,
            ["note"] = Note,
        };
    }
}

public sealed record OperationPlan(
    string RunId,
    string InputSha256,
    string ProfileId,
    IReadOnlyList<PlannedCall> Calls,
    IReadOnlyList<JsonObject> Substitutions,
    IReadOnlyList<JsonObject> Unknowns)
{
    public JsonObject ToJson()
    {
        var callsArr = new JsonArray();
        foreach (var c in Calls)
            callsArr.Add(c.ToJson());

        var subsArr = new JsonArray();
        foreach (var s in Substitutions)
            subsArr.Add(s.DeepClone());

        var unksArr = new JsonArray();
        foreach (var u in Unknowns)
            unksArr.Add(u.DeepClone());

        return new JsonObject
        {
            ["run_id"] = RunId,
            ["input_sha256"] = InputSha256,
            ["profile_id"] = ProfileId,
            ["calls"] = callsArr,
            ["substitutions"] = subsArr,
            ["unknowns"] = unksArr,
        };
    }
}

/// <summary>
/// EngineeringInput -> OperationPlan for an isolated footing with pedestal and one straight rebar set.
/// Exact port of <c>core/cadmcp/plans/kzh_isolated_footing.py</c>.
/// </summary>
public static class KzhIsolatedFooting
{
    public static JsonObject LoadJson(string path) => JsonUtil.ParseObjectFile(path);

    public static OperationPlan Build(JsonObject fixtureInput, JsonObject profile, string runId, bool synthetic)
    {
        var fx = JsonUtil.RequireObject(fixtureInput["fixture"], "fixture");
        var roles = JsonUtil.RequireObject(profile["roles"], "roles");
        var role = JsonUtil.RequireObject(roles["isolated_footing_with_pedestal"], "roles.isolated_footing_with_pedestal");
        var tp = JsonUtil.RequireObject(role["type_parameters_mm"], "roles.isolated_footing_with_pedestal.type_parameters_mm");
        var mark = JsonUtil.RequireString(fx["mark"], "fixture.mark");

        var footing = JsonUtil.RequireArray(fx["footing"], "fixture.footing");
        var fl = JsonUtil.RequireDouble(footing[0], "fixture.footing[0]");
        var fw = JsonUtil.RequireDouble(footing[1], "fixture.footing[1]");
        var fh = JsonUtil.RequireDouble(footing[2], "fixture.footing[2]");

        var pedestal = JsonUtil.RequireArray(fx["pedestal"], "fixture.pedestal");
        var pl = JsonUtil.RequireDouble(pedestal[0], "fixture.pedestal[0]");
        var pw = JsonUtil.RequireDouble(pedestal[1], "fixture.pedestal[1]");
        var ph = JsonUtil.RequireDouble(pedestal[2], "fixture.pedestal[2]");

        var bottom = JsonUtil.RequireDouble(fx["bottom_footing"], "fixture.bottom_footing");
        var topFooting = JsonUtil.RequireDouble(fx["top_footing"], "fixture.top_footing");
        var topPedestal = JsonUtil.RequireDouble(fx["top_pedestal"], "fixture.top_pedestal");
        if (topFooting - bottom != fh || topPedestal - topFooting != ph)
            throw new PlanException("Input levels are inconsistent with footing/pedestal heights.");

        var substitutions = new List<JsonObject>();
        var unknowns = new List<JsonObject>();

        var cls = JsonUtil.RequireString(fx["material_class"], "fixture.material_class");
        var concreteClasses = JsonUtil.RequireObject(profile["concrete_classes"], "concrete_classes");
        if (!concreteClasses.TryGetPropertyValue(cls, out var concNode) || concNode is not JsonObject conc)
            throw new PlanException($"Concrete class {cls} has no profile mapping (no substitution).");

        if (string.Equals(JsonUtil.GetOptionalString(conc, "physical_properties"), "UNKNOWN", StringComparison.Ordinal))
        {
            unknowns.Add(new JsonObject
            {
                ["rule"] = "MAT-PHYS-001",
                ["what"] = $"physical properties of {cls}",
                ["why"] = JsonUtil.RequireString(conc["physical_note"], $"concrete_classes.{cls}.physical_note"),
            });
        }

        var rb = JsonUtil.RequireObject(fx["rebar"], "fixture.rebar");
        var rbClass = JsonUtil.RequireString(rb["class"], "fixture.rebar.class");
        var rbDiameter = JsonUtil.RequireDouble(rb["diameter"], "fixture.rebar.diameter");
        var rbDiameterStr = AdskRebar.FormatDiameter(rbDiameter);

        var rebarClasses = JsonUtil.RequireObject(profile["rebar_classes"], "rebar_classes");
        if (!rebarClasses.TryGetPropertyValue(rbClass, out var rclsNode) || rclsNode is not JsonObject rcls)
            throw new PlanException($"Rebar class {rbClass} has no profile mapping.");

        var barType = JsonUtil.RequireString(rcls["bar_type_pattern"], $"rebar_classes.{rbClass}.bar_type_pattern")
            .Replace("{d}", rbDiameterStr, StringComparison.Ordinal);

        var derive = new List<PlannedCall>();
        var rclsStatus = JsonUtil.GetOptionalString(rcls, "status");
        if (string.Equals(rclsStatus, "DERIVED_IN_PROJECT", StringComparison.Ordinal))
        {
            foreach (var dc in AdskRebar.DerivationCalls(profile, rbClass, new[] { rbDiameter }, runId))
            {
                var label = JsonUtil.RequireString(dc["label"], "derivation.label");
                var tool = JsonUtil.RequireString(dc["tool"], "derivation.tool");
                var srcArgs = JsonUtil.RequireObject(dc["args"], "derivation.args");
                var cleanArgs = new JsonObject();
                foreach (var (k, v) in srcArgs)
                {
                    if (k is "expected_document_id" or "idempotency_key")
                        continue;
                    cleanArgs[k] = JsonUtil.DeepCloneNode(v);
                }
                derive.Add(new PlannedCall(label, tool, cleanArgs, Array.Empty<string>()));
            }
        }
        else if (string.Equals(rclsStatus, "ABSENT_IN_TEMPLATE", StringComparison.Ordinal))
        {
            var sub = rcls["synthetic_substitution"] as JsonObject;
            if (!(synthetic && sub is not null))
                throw new PlanException($"{barType} is absent in the template; no substitution allowed for this run.");

            var barTypeSub = JsonUtil.RequireString(sub["bar_type_pattern"], "synthetic_substitution.bar_type_pattern")
                .Replace("{d}", rbDiameterStr, StringComparison.Ordinal);
            substitutions.Add(new JsonObject
            {
                ["rule"] = "RB-CLASS-001",
                ["requested"] = barType,
                ["used"] = barTypeSub,
                ["release"] = JsonUtil.DeepCloneNode(sub["release"]),
            });
            unknowns.Add(new JsonObject
            {
                ["rule"] = "RB-CLASS-001",
                ["what"] = $"rebar class {rbClass}",
                ["why"] = "explicit synthetic substitution",
            });
            barType = barTypeSub;
        }

        var levelName = FormatLevelName(mark, bottom);
        var cover = JsonUtil.RequireObject(rb["nominal_clear_cover"], "fixture.rebar.nominal_clear_cover");
        var coverBottom = JsonUtil.RequireDouble(cover["bottom"], "fixture.rebar.nominal_clear_cover.bottom");
        var coverBottomText = AdskRebar.FormatDiameter(coverBottom);
        var zCenter = bottom + coverBottom + rbDiameter / 2.0;

        var ys = JsonUtil.RequireArray(rb["centerline_y_offsets_centered"], "fixture.rebar.centerline_y_offsets_centered");
        var yLast = JsonUtil.RequireDouble(ys[^1], "fixture.rebar.centerline_y_offsets_centered[-1]");

        var instanceMarks = new JsonObject();
        if (role["instance_mark_parameters"] is JsonArray markParams)
        {
            foreach (var mp in markParams)
                instanceMarks[JsonUtil.RequireString(mp, "instance_mark_parameters[]")] = new JsonObject { ["value"] = mark };
        }
        else
        {
            instanceMarks["Mark"] = new JsonObject { ["value"] = mark };
        }

        var position = rb["position"] is JsonNode posNode
            ? posNode is JsonValue pv && pv.GetValueKind() == System.Text.Json.JsonValueKind.String
                ? pv.GetValue<string>()
                : posNode.ToJsonString()
            : "1";

        var rebarArgs = new JsonObject
        {
            ["host_id"] = "$footing.result.element_id",
            ["bar_type"] = barType,
            ["start"] = new JsonObject
            {
                ["x"] = JsonUtil.NumberNode(JsonUtil.RequireDouble(rb["centerline_start_x"], "fixture.rebar.centerline_start_x")),
                ["y"] = JsonUtil.NumberNode(yLast),
                ["z"] = JsonUtil.NumberNode(zCenter),
            },
            ["end"] = new JsonObject
            {
                ["x"] = JsonUtil.NumberNode(JsonUtil.RequireDouble(rb["centerline_end_x"], "fixture.rebar.centerline_end_x")),
                ["y"] = JsonUtil.NumberNode(yLast),
                ["z"] = JsonUtil.NumberNode(zCenter),
            },
            ["array_direction"] = new JsonObject { ["x"] = 0, ["y"] = -1, ["z"] = 0 },
            ["layout"] = new JsonObject
            {
                ["rule"] = "fixed_number",
                ["count"] = JsonUtil.RequireInt64(rb["count"], "fixture.rebar.count"),
                ["spacing_mm"] = JsonUtil.NumberNode(JsonUtil.RequireDouble(rb["reference_spacing"], "fixture.rebar.reference_spacing")),
            },
            ["instance_params"] = AdskRebar.RebarInstanceParams(profile, "single_straight_set", position),
        };

        if (derive.Count > 0)
            rebarArgs["expect_bar_material"] = AdskRebar.ExpectedMaterial(profile, rbClass);

        var rebarDeps = new List<string> { "footing", "cover" };
        foreach (var dc in derive)
            rebarDeps.Add(dc.Key);

        var calls = new List<PlannedCall>
        {
            new("level", "revit_create_level", new JsonObject
            {
                ["name"] = levelName,
                ["elevation_mm"] = JsonUtil.NumberNode(bottom),
            }, Array.Empty<string>()),
            new("grid_x", "revit_create_grid", new JsonObject
            {
                ["name"] = $"{mark}-1",
                ["start"] = new JsonObject { ["x"] = 0, ["y"] = -2000 },
                ["end"] = new JsonObject { ["x"] = 0, ["y"] = 2000 },
            }, Array.Empty<string>()),
            new("grid_y", "revit_create_grid", new JsonObject
            {
                ["name"] = $"{mark}-А",
                ["start"] = new JsonObject { ["x"] = -2000, ["y"] = 0 },
                ["end"] = new JsonObject { ["x"] = 2000, ["y"] = 0 },
            }, Array.Empty<string>()),
            new("type", "revit_duplicate_family_type", new JsonObject
            {
                ["category"] = JsonUtil.RequireString(role["category"], "role.category"),
                ["source"] = new JsonObject
                {
                    ["family"] = JsonUtil.RequireString(role["family"], "role.family"),
                    ["type"] = JsonUtil.RequireString(role["source_type"], "role.source_type"),
                },
                ["new_type_name"] = mark,
                ["type_params"] = new JsonObject
                {
                    [JsonUtil.RequireString(tp["footing_length"], "tp.footing_length")] = new JsonObject { ["value"] = JsonUtil.NumberNode(fl), ["unit"] = "mm" },
                    [JsonUtil.RequireString(tp["footing_width"], "tp.footing_width")] = new JsonObject { ["value"] = JsonUtil.NumberNode(fw), ["unit"] = "mm" },
                    [JsonUtil.RequireString(tp["footing_height"], "tp.footing_height")] = new JsonObject { ["value"] = JsonUtil.NumberNode(fh), ["unit"] = "mm" },
                    [JsonUtil.RequireString(tp["pedestal_length"], "tp.pedestal_length")] = new JsonObject { ["value"] = JsonUtil.NumberNode(pl), ["unit"] = "mm" },
                    [JsonUtil.RequireString(tp["pedestal_width"], "tp.pedestal_width")] = new JsonObject { ["value"] = JsonUtil.NumberNode(pw), ["unit"] = "mm" },
                    [JsonUtil.RequireString(tp["pedestal_height"], "tp.pedestal_height")] = new JsonObject { ["value"] = JsonUtil.NumberNode(ph), ["unit"] = "mm" },
                },
            }, Array.Empty<string>()),
            new("material", "revit_set_type_material", new JsonObject
            {
                ["type_id"] = "$type.result.type_id",
                ["parameter"] = "structural_material",
                ["material"] = new JsonObject { ["name"] = JsonUtil.RequireString(conc["material"], $"concrete_classes.{cls}.material") },
            }, new[] { "type" }),
            new("footing", "revit_place_isolated_foundation", new JsonObject
            {
                ["type"] = new JsonObject
                {
                    ["family"] = JsonUtil.RequireString(role["family"], "role.family"),
                    ["type"] = mark,
                    ["type_id"] = "$type.result.type_id",
                },
                ["level"] = levelName,
                ["point"] = new JsonObject { ["x"] = 0, ["y"] = 0, ["z"] = 0 },
                ["instance_params"] = instanceMarks,
            }, new[] { "type", "level" }),
            new("cover", "revit_set_host_cover", new JsonObject
            {
                ["host_id"] = "$footing.result.element_id",
                ["bottom"] = new JsonObject
                {
                    ["create"] = new JsonObject
                    {
                        ["name"] = $"QA {coverBottomText} мм",
                        ["distance_mm"] = JsonUtil.NumberNode(coverBottom),
                    },
                },
                ["top"] = new JsonObject { ["name"] = $"QA {coverBottomText} мм" },
                ["other"] = new JsonObject { ["name"] = $"QA {coverBottomText} мм" },
            }, new[] { "footing" }),
            new("rebar", "revit_create_rebar_set", rebarArgs, rebarDeps),
            new("save", "revit_save_document", new JsonObject(), new[] { "rebar" }),
        };

        calls.InsertRange(7, derive);

        return new OperationPlan(
            RunId: runId,
            InputSha256: JsonUtil.PythonCompatSha256(fixtureInput),
            ProfileId: JsonUtil.RequireString(profile["profile_id"], "profile_id"),
            Calls: calls,
            Substitutions: substitutions,
            Unknowns: unknowns);
    }

    internal static string FormatLevelName(string mark, double bottomMm) =>
        string.Create(CultureInfo.InvariantCulture, $"QA_{mark}_низ {bottomMm / 1000.0:+0.000;-0.000;+0.000}")
            .Replace('.', ',');
}
