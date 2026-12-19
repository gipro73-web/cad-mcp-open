using System.Text.Json.Nodes;
using CadMcp.Validation.Common;

namespace CadMcp.Validation.Footing;

/// <summary>
/// Independent validation of an isolated footing + rebar set against engineering input and collector snapshot.
/// Exact port of <c>core/cadmcp/validation/kzh_footing.py</c>.
/// </summary>
public static class KzhFootingValidator
{
    public const double TolMm = 0.5;
    public const double TolM3 = 0.001;

    internal static JsonObject MakeRule(string rid, string title, string status, JsonNode? expected, JsonNode? actual, JsonNode? evidence, string scope = "QA fixture") =>
        new()
        {
            ["rule"] = rid,
            ["title"] = title,
            ["status"] = status,
            ["expected"] = expected,
            ["actual"] = actual,
            ["evidence"] = evidence,
            ["scope"] = scope,
        };

    internal static JsonObject BuildReport(JsonObject fixtureInput, JsonObject profile, JsonObject snapshot, List<JsonObject> rules, bool revised)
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
            ["input_sha256"] = ValidationJson.PythonCompatSha256(fixtureInput),
            ["profile_id"] = ValidationJson.RequireString(profile["profile_id"], "profile_id"),
            ["snapshot"] = new JsonObject
            {
                ["collector"] = ValidationJson.DeepClone(snapshot["collector"]),
                ["revit_build"] = ValidationJson.DeepClone(snapshot["revit_build"]),
                ["model"] = ValidationJson.DeepClone(snapshot["model"]),
            },
            ["state"] = revised ? "after width revision" : "as built",
            ["counts"] = new JsonObject
            {
                ["PASS"] = pass,
                ["FAIL"] = fail,
                ["UNKNOWN"] = unknown,
            },
            ["model_valid"] = fail == 0 && unknown == 0,
            ["release_status"] = "DRAFT_NOT_FOR_ISSUE",
            ["release_note"] = "Issue requires all mandatory rules PASS plus engineer approval bound to this snapshot and PDF.",
            ["rules"] = rulesArr,
        };
    }

    public static JsonObject Validate(JsonObject fixtureInput, JsonObject profile, JsonObject snapshot, bool revised)
    {
        var fx = ValidationJson.RequireObject(fixtureInput["fixture"], "fixture");
        var data = ValidationJson.RequireObject(snapshot["data"], "snapshot.data");
        var mark = ValidationJson.RequireString(fx["mark"], "fixture.mark");
        var rules = new List<JsonObject>();

        var footing = ValidationJson.RequireArray(fx["footing"], "fixture.footing");
        var L = ValidationJson.RequireDouble(footing[0], "fixture.footing[0]");
        var W = revised
            ? ValidationJson.RequireDouble(fx["dimension_width_revision"], "fixture.dimension_width_revision")
            : ValidationJson.RequireDouble(footing[1], "fixture.footing[1]");
        var H = ValidationJson.RequireDouble(footing[2], "fixture.footing[2]");

        var pedestal = ValidationJson.RequireArray(fx["pedestal"], "fixture.pedestal");
        var pl = ValidationJson.RequireDouble(pedestal[0], "fixture.pedestal[0]");
        var pw = ValidationJson.RequireDouble(pedestal[1], "fixture.pedestal[1]");
        var ph = ValidationJson.RequireDouble(pedestal[2], "fixture.pedestal[2]");

        var zb = ValidationJson.RequireDouble(fx["bottom_footing"], "fixture.bottom_footing");
        var zt = ValidationJson.RequireDouble(fx["top_pedestal"], "fixture.top_pedestal");

        var foundations = ValidationJson.RequireArray(data["foundations"], "data.foundations");
        var found = foundations
            .OfType<JsonObject>()
            .Where(x => string.Equals(ValidationJson.GetOptionalString(x, "mark"), mark, StringComparison.Ordinal))
            .ToList();

        if (found.Count != 1)
        {
            rules.Add(MakeRule("SCOPE-001", "exactly one foundation with the fixture mark", "FAIL", 1, found.Count, "collector.foundations[mark]"));
            return BuildReport(fixtureInput, profile, snapshot, rules, revised);
        }

        var f = found[0];
        var fid = ValidationJson.RequireInt64(f["id"], "foundation.id");
        rules.Add(MakeRule("SCOPE-001", "exactly one foundation with the fixture mark", "PASS", 1, 1, $"element {fid}"));

        var role = ValidationJson.RequireObject(ValidationJson.RequireObject(profile["roles"], "roles")["isolated_footing_with_pedestal"], "role");
        var roleFamily = ValidationJson.RequireString(role["family"], "role.family");
        var actualFamily = ValidationJson.RequireString(f["family"], "foundation.family");
        var okFamily = string.Equals(actualFamily, roleFamily, StringComparison.Ordinal);
        rules.Add(MakeRule("TYPE-001", "native foundation family from profile", okFamily ? "PASS" : "FAIL",
            roleFamily, actualFamily, $"type '{ValidationJson.GetOptionalString(f, "type")}' id {ValidationJson.NodeAsString(f["type_id"])}"));

        var ext = f["solid_extent"] as JsonObject ?? new JsonObject();
        var mnArr = ext["min"] as JsonArray;
        var mxArr = ext["max"] as JsonArray;
        var expBox = new JsonObject
        {
            ["x"] = new JsonArray(ValidationJson.NumberNode(-L / 2.0), ValidationJson.NumberNode(L / 2.0)),
            ["y"] = new JsonArray(ValidationJson.NumberNode(-W / 2.0), ValidationJson.NumberNode(W / 2.0)),
            ["z"] = new JsonArray(ValidationJson.NumberNode(zb), ValidationJson.NumberNode(zt)),
        };

        var expMin = new[] { -L / 2.0, -W / 2.0, zb };
        var expMax = new[] { L / 2.0, W / 2.0, zt };
        var geoOk = mnArr is { Count: >= 3 } && mxArr is { Count: >= 3 } &&
                    Enumerable.Range(0, 3).All(i =>
                        ValidationJson.Close(ValidationJson.TryGetDouble(mnArr[i], out var mnv) ? mnv : null, expMin[i], TolMm) &&
                        ValidationJson.Close(ValidationJson.TryGetDouble(mxArr[i], out var mxv) ? mxv : null, expMax[i], TolMm));
        rules.Add(MakeRule("GEO-001", "concrete solid extents (nested anchors excluded)", geoOk ? "PASS" : "FAIL",
            expBox, new JsonObject { ["min"] = ValidationJson.DeepClone(mnArr), ["max"] = ValidationJson.DeepClone(mxArr) },
            "solid edge tessellation, separate Revit process"));

        var vExp = ValidationJson.RoundEven((L * W * H + pl * pw * ph) / 1e9, 4);
        var actualVol = ValidationJson.GetOptionalDouble(f, "solid_volume_m3");
        rules.Add(MakeRule("VOL-001", "concrete volume from geometry", ValidationJson.Close(actualVol, vExp, TolM3) ? "PASS" : "FAIL",
            vExp, ValidationJson.DeepClone(f["solid_volume_m3"]), "sum of solid volumes"));

        var matClass = ValidationJson.RequireString(fx["material_class"], "fixture.material_class");
        var conc = ValidationJson.RequireObject(ValidationJson.RequireObject(profile["concrete_classes"], "concrete_classes")[matClass], $"concrete_classes.{matClass}");
        var tsm = f["type_structural_material"] as JsonObject ?? new JsonObject();
        var nom = (tsm["adsk"] as JsonObject)?["ADSK_Материал наименование"] is JsonObject adskNom
            ? ValidationJson.GetOptionalString(adskNom, "str")
            : null;
        var expNom = ValidationJson.RequireString(ValidationJson.RequireObject(conc["nominal_identity_parameters"], "nominal_identity_parameters")["ADSK_Материал наименование"], "exp_nom");
        var solidMats = f["solid_materials"] as JsonArray;
        var tsmId = tsm["id"];
        var facesOk = solidMats is { Count: 1 } && ValidationJson.JsonDeepEquals(solidMats[0], tsmId);
        var concMatName = ValidationJson.RequireString(conc["material"], "conc.material");
        var nominalOk = string.Equals(ValidationJson.GetOptionalString(tsm, "name"), concMatName, StringComparison.Ordinal) &&
                        string.Equals(nom, expNom, StringComparison.Ordinal) && facesOk;
        rules.Add(MakeRule("MAT-NOM-001", $"nominal concrete class {matClass} (material identity, not physics)",
            nominalOk ? "PASS" : "FAIL",
            new JsonObject { ["material"] = concMatName, ["ADSK_Материал наименование"] = expNom, ["all_faces"] = "that material" },
            new JsonObject { ["material"] = ValidationJson.DeepClone(tsm["name"]), ["ADSK_Материал наименование"] = nom, ["face_material_ids"] = ValidationJson.DeepClone(solidMats) },
            "type STRUCTURAL_MATERIAL_PARAM + solid face materials"));

        var asset = (tsm["structural_asset"] as JsonObject)?["name"];
        rules.Add(MakeRule("MAT-PHYS-001", "physical structural properties of the concrete class", "UNKNOWN",
            "authorized class->asset mapping", ValidationJson.DeepClone(asset), ValidationJson.DeepClone(conc["physical_note"])));

        var rebars = ValidationJson.RequireArray(data["rebar"], "data.rebar")
            .OfType<JsonObject>()
            .Where(r => ValidationJson.GetOptionalInt64(r, "host_id") == fid)
            .ToList();
        if (rebars.Count != 1)
        {
            rules.Add(MakeRule("RB-SCOPE-001", "one rebar set in the host", "FAIL", 1, rebars.Count, "collector.rebar[host]"));
            return BuildReport(fixtureInput, profile, snapshot, rules, revised);
        }

        var r = rebars[0];
        var rb = ValidationJson.RequireObject(fx["rebar"], "fixture.rebar");
        var d = ValidationJson.RequireDouble(rb["diameter"], "fixture.rebar.diameter");
        var rbClass = ValidationJson.RequireString(rb["class"], "fixture.rebar.class");
        var rc = ValidationJson.RequireObject(ValidationJson.RequireObject(profile["rebar_classes"], "rebar_classes")[rbClass], $"rebar_classes.{rbClass}");
        var wanted = ValidationJson.RequireString(rc["bar_type_pattern"], "bar_type_pattern")
            .Replace("{d}", ValidationJson.FormatDiameter(d), StringComparison.Ordinal);
        var actualBarType = ValidationJson.RequireString(r["bar_type"], "rebar.bar_type");
        var barTypeExact = string.Equals(actualBarType, wanted, StringComparison.Ordinal);
        rules.Add(MakeRule("RB-TYPE-001", "bar type of the required class", barTypeExact ? "PASS" : "UNKNOWN",
            wanted, actualBarType, barTypeExact ? "exact" : "explicit synthetic substitution recorded in the plan"));

        var modelDia = ValidationJson.GetOptionalDouble(r, "model_bar_diameter_mm");
        rules.Add(MakeRule("RB-DIA-001", "bar diameter", ValidationJson.Close(modelDia, d, 1e-6) ? "PASS" : "FAIL",
            ValidationJson.NumberNode(d), ValidationJson.DeepClone(r["model_bar_diameter_mm"]), "RebarBarType.BarModelDiameter"));

        var rbCount = ValidationJson.RequireInt64(rb["count"], "fixture.rebar.count");
        var actualQty = ValidationJson.GetOptionalInt64(r, "quantity");
        rules.Add(MakeRule("RB-QTY-001", "bar quantity", actualQty == rbCount ? "PASS" : "FAIL",
            rbCount, ValidationJson.DeepClone(r["quantity"]), "Rebar.Quantity"));

        var bars = new List<(double[] P0, double[] P1)>();
        foreach (var segNode in ValidationJson.RequireArray(r["positions"], "rebar.positions"))
        {
            if (segNode is JsonArray segs && segs.Count > 0 && segs[0] is JsonArray seg && seg.Count >= 2 &&
                seg[0] is JsonArray p0 && seg[1] is JsonArray p1)
            {
                bars.Add((
                    new[] { ValidationJson.RequireDouble(p0[0], "p0x"), ValidationJson.RequireDouble(p0[1], "p0y"), ValidationJson.RequireDouble(p0[2], "p0z") },
                    new[] { ValidationJson.RequireDouble(p1[0], "p1x"), ValidationJson.RequireDouble(p1[1], "p1y"), ValidationJson.RequireDouble(p1[2], "p1z") }));
            }
        }

        var ys = bars.Select(b => b.P0[1]).Order().ToList();
        var zs = new HashSet<double>();
        foreach (var b in bars)
        {
            zs.Add(ValidationJson.RoundEven(b.P0[2], 3));
            zs.Add(ValidationJson.RoundEven(b.P1[2], 3));
        }
        var xs = new List<double>();
        foreach (var b in bars)
            xs.Add(Math.Min(b.P0[0], b.P1[0]));
        foreach (var b in bars)
            xs.Add(Math.Max(b.P0[0], b.P1[0]));

        var rad = d / 2.0;
        var mn0 = ValidationJson.RequireDouble(mnArr![0], "mn[0]");
        var mn1 = ValidationJson.RequireDouble(mnArr[1], "mn[1]");
        var mn2 = ValidationJson.RequireDouble(mnArr[2], "mn[2]");
        var mx0 = ValidationJson.RequireDouble(mxArr![0], "mx[0]");
        var mx1 = ValidationJson.RequireDouble(mxArr[1], "mx[1]");

        double? actBottom = zs.Count > 0 ? ValidationJson.RoundEven(zs.Min() - rad - mn2, 3) : null;
        double? actXStart = xs.Count > 0 ? ValidationJson.RoundEven(xs.Min() - mn0, 3) : null;
        double? actXEnd = xs.Count > 0 ? ValidationJson.RoundEven(mx0 - xs.Max(), 3) : null;
        double? actYSides = ys.Count > 0 ? ValidationJson.RoundEven(Math.Min(ys[0] - rad - mn1, mx1 - ys[^1] - rad), 3) : null;

        var cov = ValidationJson.RequireObject(rb["nominal_clear_cover"], "nominal_clear_cover");
        var expBottom = ValidationJson.RequireDouble(cov["bottom"], "cov.bottom");
        var expXStart = ValidationJson.RequireDouble(cov["local_x_start"], "cov.local_x_start");
        var expXEnd = ValidationJson.RequireDouble(cov["local_x_end"], "cov.local_x_end");
        var expYSides = ValidationJson.RequireDouble(cov["local_y_sides"], "cov.local_y_sides");

        var covOk = ValidationJson.Close(actBottom, expBottom, TolMm) &&
                    ValidationJson.Close(actXStart, expXStart, TolMm) &&
                    ValidationJson.Close(actXEnd, expXEnd, TolMm) &&
                    ValidationJson.Close(actYSides, expYSides, TolMm);

        rules.Add(MakeRule("CV-ACT-001", "actual clear distance bar surface -> host face, per face", covOk ? "PASS" : "FAIL",
            new JsonObject
            {
                ["bottom"] = ValidationJson.NumberNode(expBottom),
                ["x_start"] = ValidationJson.NumberNode(expXStart),
                ["x_end"] = ValidationJson.NumberNode(expXEnd),
                ["y_sides"] = ValidationJson.NumberNode(expYSides),
            },
            new JsonObject
            {
                ["bottom"] = actBottom.HasValue ? actBottom.Value : null,
                ["x_start"] = actXStart.HasValue ? actXStart.Value : null,
                ["x_end"] = actXEnd.HasValue ? actXEnd.Value : null,
                ["y_sides"] = actYSides.HasValue ? actYSides.Value : null,
            },
            "bar centerlines - radius vs concrete solid faces (straight bars, no hooks)"));

        var gaps = new List<double>();
        for (var i = 0; i + 1 < ys.Count; i++)
            gaps.Add(ValidationJson.RoundEven(ys[i + 1] - ys[i], 3));
        var refSpacing = ValidationJson.RequireDouble(rb["reference_spacing"], "reference_spacing");
        var spOk = gaps.All(g => ValidationJson.Close(g, refSpacing, TolMm));
        var gapsArr = new JsonArray();
        foreach (var g in gaps)
            gapsArr.Add(g);
        rules.Add(MakeRule("RB-SPC-001", "bar spacing equals the input reference spacing", spOk ? "PASS" : "FAIL",
            ValidationJson.NumberNode(refSpacing), gapsArr,
            "native FixedNumber update after a width change keeps count and re-spaces; compliance needs engineer input"));

        var cp = f["cover"] as JsonObject ?? new JsonObject();
        rules.Add(MakeRule("CV-PAR-001", "host cover parameters recorded (not proof of actual cover)",
            ValidationJson.IsTruthy(cp["bottom"]) ? "PASS" : "UNKNOWN",
            $"bottom >= {ValidationJson.FormatDiameter(expBottom)} mm type",
            ValidationJson.DeepClone(cp),
            "CLEAR_COVER_* host parameters"));

        return BuildReport(fixtureInput, profile, snapshot, rules, revised);
    }
}
