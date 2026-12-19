using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CadMcp.Host.Core;
using CadMcp.Validation.Common;

namespace CadMcp.Validation.TagParams;

/// <summary>
/// Independent KR-06 / tag parameters validation with separate verdicts (<c>MODEL_DATA</c>, <c>ANNOTATION</c>,
/// <c>DRAWING_TEXT</c>, <c>DRAWING_LAYOUT</c>, <c>SCHEDULE_DATA</c>, legacy <c>DRAWING</c>) and release gate.
/// Exact port of the non-PDF portions of <c>core/cadmcp/validation/tag_params.py</c>, reusing
/// <see cref="OwnershipStamp"/> from <c>CadMcp.Host.Core</c> directly for S2 v4 stamp classification.
/// PDF extraction and <c>print_checks</c> are deferred to DM-04 (<c>CadMcp.Validation.Pdf</c>) and
/// report truthful <c>NOT_TESTED</c> / <c>RELEASE_BLOCKED</c> when a PDF path is given without pre-extracted inputs.
/// </summary>
public static class TagParamsValidator
{
    public const double TolMm = 1e-6;
    public const double TolGap = 1e-3;
    public const double TolShown = 0.5;
    public const string RebarCategory = "Structural Rebar";
    public const long OstRebar = -2009000;
    public const string HostOwner = "cad-mcp-core/revit-host";
    public const string StampPrefix = OwnershipStamp.Prefix;
    public const string OwnershipEvidenceV4 = "stamp-v4";

    public const string DeferredPdfTextMessage =
        "PDF text extraction is deferred to DM-04 (CadMcp.Validation.Pdf); supply pre-extracted words_lines or run DM-04 PDF validator";
    public const string DeferredPdfLayoutMessage =
        "PDF layout checks (PDF-008..011) are deferred to DM-04 (CadMcp.Validation.Pdf); not verified in DM-03";

    private static readonly (string Char, string Detail)[] BrokenGlyphs =
    [
        ("Ý", "Ý printed in place of Ø (font encoding)"),
        ("\uFFFD", "replacement character"),
    ];

    private static readonly HashSet<string> StepKeys = new(StringComparer.Ordinal) { "step", "step5", "step_native" };
    private static readonly string[] Ranks = ["FAIL", "UNSUPPORTED", "NOT_TESTED"];
    private static readonly string[] StampKinds = ["verified", "copied", "legacy", "none"];
    private static readonly HashSet<string> StampKindSet = new(StampKinds, StringComparer.Ordinal);
    private static readonly string[] RowFailStatuses = ["STALE", "MISSING", "NOT_EXPECTED", "OVERRIDE_MISMATCH"];
    private static readonly string[] VerdictKeys = ["MODEL_DATA", "ANNOTATION", "DRAWING_TEXT", "DRAWING_LAYOUT", "SCHEDULE_DATA"];

    public static readonly IReadOnlyList<string> LayoutNotCovered =
    [
        "overlap of tags with other tags, texts, rebar and hatching",
        "texts leaving their title-block cell",
        "glyphs substituted by the font (e.g. Ý drawn for Ø)",
        "SPDS conventions (open section lines, leader shelves, concrete hatching)",
    ];

    private static readonly Regex PlaceholderRe = new(@"\{(\w+)\}", RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromMilliseconds(250));
    private static readonly Regex BareNumberRe = new(@"\A[\d.,]+\z", RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromMilliseconds(250));

    public sealed record OwnershipEvidenceResult(
        string Model,
        Dictionary<long, string> Kinds,
        List<(long? Rebar, string Detail)> Problems,
        bool Certified);

    public sealed record WordsLinesInput(IReadOnlyList<string> Words, IReadOnlyList<string> Lines);

    public static string Verdict(IEnumerable<JsonObject> findings)
    {
        var statuses = findings.Select(f => ValidationJson.GetOptionalString(f, "status") ?? "").ToList();
        foreach (var rank in Ranks)
        {
            if (statuses.Contains(rank, StringComparer.Ordinal))
                return rank;
        }
        return statuses.Contains("PASS", StringComparer.Ordinal) ? "PASS" : "NOT_TESTED";
    }

    public static long RebarCategoryId(JsonObject data)
    {
        var ids = data["builtin_category_ids"] as JsonObject;
        return ValidationJson.GetOptionalInt64(ids, "OST_Rebar") ?? OstRebar;
    }

    public static bool BindsRebar(JsonObject binding, JsonObject data)
    {
        var target = RebarCategoryId(data);
        foreach (var item in binding["category_ids"] as JsonArray ?? new JsonArray())
        {
            if (ValidationJson.TryGetInt64(item, out var id) && id == target)
                return true;
        }
        return false;
    }

    /// <summary>Delegates directly to <see cref="OwnershipStamp.TryParse"/>.</summary>
    public static (string UniqueId, string ContentHash)? StampTryParse(string? stored) =>
        OwnershipStamp.TryParse(stored, out var uid, out var hash) ? (uid, hash) : null;

    /// <summary>Delegates directly to <see cref="OwnershipStamp.Classify"/> and <see cref="OwnershipStamp.Name"/>.</summary>
    public static string ClassifyStamp(string? owner, string? stored, string? actualUniqueId, string expectedOwner = HostOwner) =>
        OwnershipStamp.Name(OwnershipStamp.Classify(owner, stored, expectedOwner, actualUniqueId ?? ""));

    private static string PyRepr(JsonNode? node)
    {
        if (node is null) return "None";
        if (node is JsonValue jv)
        {
            return jv.GetValueKind() switch
            {
                JsonValueKind.Null => "None",
                JsonValueKind.True => "True",
                JsonValueKind.False => "False",
                JsonValueKind.String => "'" + jv.GetValue<string>().Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal) + "'",
                _ => ValidationJson.NodeAsString(jv) ?? "None",
            };
        }
        return node.ToJsonString(ValidationJson.WriteCompact);
    }

    public static OwnershipEvidenceResult OwnershipEvidence(JsonObject data)
    {
        var rebars = (data["rebar"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        var markerNode = data["ownership_evidence"];
        var marker = ValidationJson.GetOptionalString(data, "ownership_evidence");
        if (!string.Equals(marker, OwnershipEvidenceV4, StringComparison.Ordinal) && !rebars.Any(r => r.ContainsKey("stamp")))
            return new OwnershipEvidenceResult("pre_v4", new Dictionary<long, string>(), new List<(long?, string)>(), false);

        var kinds = new Dictionary<long, string>();
        var problems = new List<(long? Rebar, string Detail)>();
        if (!string.Equals(marker, OwnershipEvidenceV4, StringComparison.Ordinal))
            problems.Add((null, $"stamp records without the snapshot marker '{OwnershipEvidenceV4}' (found {PyRepr(markerNode)})"));

        foreach (var r in rebars)
        {
            var rid = ValidationJson.RequireInt64(r["id"], "rebar.id");
            var st = r["stamp"] as JsonObject;
            string? why = null;
            if (st is null)
            {
                why = "no stamp record";
            }
            else
            {
                var kNode = st["kind"];
                var k = ValidationJson.GetOptionalString(st, "kind");
                var uid = ValidationJson.GetOptionalString(r, "unique_id");
                var again = ClassifyStamp(ValidationJson.GetOptionalString(st, "owner"), ValidationJson.GetOptionalString(st, "digest"), uid);
                var ownedBool = ValidationJson.GetOptionalBool(r, "owned");
                if (k is null || !StampKindSet.Contains(k))
                    why = $"unknown stamp kind {PyRepr(kNode)}";
                else if (k is "verified" or "copied" && string.IsNullOrEmpty(uid))
                    why = "no UniqueId recorded";
                else if (!string.Equals(k, again, StringComparison.Ordinal))
                    why = $"recorded {k} but the stamp fields classify as {again}";
                else if (!ownedBool.HasValue || ownedBool.Value != string.Equals(k, "verified", StringComparison.Ordinal))
                    why = $"owned={PyRepr(r["owned"])} disagrees with the {k} stamp";
            }

            if (why is not null)
            {
                problems.Add((rid, why));
                kinds[rid] = "inconsistent";
            }
            else
            {
                kinds[rid] = ValidationJson.RequireString(st!["kind"], "stamp.kind");
            }
        }

        var model = problems.Count > 0 ? "inconsistent" : "v4";
        return new OwnershipEvidenceResult(model, kinds, problems, model == "v4");
    }

    public static (List<JsonObject> InScope, OwnershipEvidenceResult Evidence) RebarScope(JsonObject data, string scope)
    {
        var rebars = (data["rebar"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        if (string.Equals(scope, "all", StringComparison.Ordinal))
            return (rebars, new OwnershipEvidenceResult("not_needed", new Dictionary<long, string>(), new List<(long?, string)>(), true));

        var ev = OwnershipEvidence(data);
        if (ev.Model == "pre_v4")
        {
            var pre = rebars.Where(r => ValidationJson.IsTruthy(r["owned"])).ToList();
            return (pre, ev with { Certified = false });
        }
        var verified = rebars.Where(r => ev.Kinds.TryGetValue(ValidationJson.RequireInt64(r["id"], "rebar.id"), out var k) && k == "verified").ToList();
        return (verified, ev with { Certified = ev.Model == "v4" });
    }

    private static JsonObject StampCounts(OwnershipEvidenceResult ev)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var k in StampKinds) counts[k] = 0;
        counts["inconsistent"] = 0;
        foreach (var k in ev.Kinds.Values)
            counts[k] = counts.TryGetValue(k, out var c) ? c + 1 : 1;
        var obj = new JsonObject();
        foreach (var kv in counts) obj[kv.Key] = kv.Value;
        return obj;
    }

    private static JsonObject UncertifiedScopeFinding(string rule, OwnershipEvidenceResult ev)
    {
        var why = ev.Model == "pre_v4"
            ? "INCOMPATIBLE_INPUT: snapshot without S2 v4 ownership evidence (Owner field only); verified, copied and legacy stamps cannot be told apart"
            : "OWNERSHIP_EVIDENCE_INCONSISTENT: the owned scope of this snapshot is not certified";
        return new JsonObject
        {
            ["rule"] = rule,
            ["status"] = "NOT_TESTED",
            ["ownership_evidence"] = ev.Model,
            ["detail"] = why,
        };
    }

    // ---------------------------------------------------------------------------------------------- native expectations
    public static string LayoutKind(JsonObject native)
    {
        if (string.Equals(ValidationJson.GetOptionalString(native, "layout_rule"), "Single", StringComparison.Ordinal) ||
            ValidationJson.GetOptionalInt64(native, "quantity") == 1 ||
            ValidationJson.GetOptionalInt64(native, "positions") == 1)
        {
            return "single";
        }
        if (ValidationJson.GetOptionalBool(native, "is_shape_driven") == false)
            return "free_form";
        if (native["gaps_mm"] is not JsonArray gapsArr)
            return "unrecognized";
        if (gapsArr.Count == 0)
            return "single";
        var gaps = gapsArr.Select(g => ValidationJson.RequireDouble(g, "gaps_mm")).ToList();
        if (gaps.Max() - gaps.Min() > TolGap)
            return "non_uniform";
        if (native["gaps_centerline_mm"] is JsonArray altArr)
        {
            if (altArr.Count != gaps.Count)
                return "unrecognized";
            for (var i = 0; i < gaps.Count; i++)
            {
                if (Math.Abs(ValidationJson.RequireDouble(altArr[i], "gaps_centerline_mm") - gaps[i]) > TolGap)
                    return "unrecognized";
            }
        }
        return "uniform";
    }

    public static (double? SpacingMm, string? Flag) ActualSpacing(JsonObject native)
    {
        var k = LayoutKind(native);
        if (k == "uniform")
        {
            var gaps = ValidationJson.RequireArray(native["gaps_mm"], "gaps_mm");
            return (ValidationJson.RequireDouble(gaps[0], "gaps_mm[0]"), null);
        }
        return (null, k == "single" ? "one_bar_or_single" : k);
    }

    public static bool VaryingLength(JsonObject native)
    {
        var mn = ValidationJson.GetOptionalDouble(native, "min_length_mm");
        var mx = ValidationJson.GetOptionalDouble(native, "max_length_mm");
        return (mn.HasValue && mx.HasValue && Math.Abs(mn.Value - mx.Value) > TolMm) ||
               string.Equals(ValidationJson.GetOptionalString(native, "distribution_type"), "VaryingLength", StringComparison.Ordinal);
    }

    public static (JsonNode? Value, string State) Expectation(JsonObject entry, JsonObject native)
    {
        var src = ValidationJson.RequireString(entry["source"], "entry.source");
        switch (src)
        {
            case "bar_diameter":
                return native["bar_diameter_mm"] is not null
                    ? (ValidationJson.DeepClone(native["bar_diameter_mm"]), "value")
                    : (null, "unknown");
            case "bar_length":
                if (VaryingLength(native))
                    return (null, "none");
                return native["bar_length_mm"] is not null
                    ? (ValidationJson.DeepClone(native["bar_length_mm"]), "value")
                    : (null, "unknown");
            case "bar_quantity":
                return native["quantity"] is not null
                    ? (ValidationJson.DeepClone(native["quantity"]), "value")
                    : (null, "unknown");
            case "bar_spacing":
            case "bar_spacing_where_native_empty":
            {
                var k = LayoutKind(native);
                if (k == "free_form")
                    return (null, "unsupported");
                if (src == "bar_spacing_where_native_empty" && ValidationJson.IsTruthy(native["spacing_mm"]))
                    return (null, "none");
                if (k == "uniform")
                {
                    var gaps = ValidationJson.RequireArray(native["gaps_mm"], "gaps_mm");
                    return (ValidationJson.DeepClone(gaps[0]), "value");
                }
                if (k is "single" or "non_uniform")
                    return (null, "none");
                return (null, "unknown");
            }
            case "shape_param":
            {
                if (ValidationJson.GetOptionalBool(native, "is_shape_driven") == false || VaryingLength(native))
                    return (null, "unsupported");
                var sp = native["shape_params"] as JsonObject ?? new JsonObject();
                var g = ValidationJson.GetOptionalString(entry, "source_guid");
                if (g is null || !sp.TryGetPropertyValue(g, out var val))
                    return (null, "unknown");
                return (ValidationJson.DeepClone(val), val is not null ? "value" : "none");
            }
            default:
                throw new ArgumentException($"unknown source '{src}'", nameof(entry));
        }
    }

    public static JsonNode? Expected(JsonObject entry, JsonObject native) => Expectation(entry, native).Value;

    public static bool HasValue(JsonObject? stored)
    {
        if (stored is null) return false;
        if (!ValidationJson.IsTruthy(stored["exists"]) || !ValidationJson.IsTruthy(stored["has_value"]))
            return false;
        var v = stored["value"];
        if (v is null) return false;
        if (v is JsonValue jv && jv.GetValueKind() == JsonValueKind.String && jv.GetValue<string>().Length == 0)
            return false;
        return true;
    }

    private static bool TryParsePythonFloat(JsonNode? node, out double result)
    {
        if (ValidationJson.TryGetDouble(node, out result))
            return true;
        if (node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String &&
            double.TryParse(jv.GetValue<string>().Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out result) &&
            double.IsFinite(result))
        {
            return true;
        }
        result = 0;
        return false;
    }

    private static bool StoredEquals(JsonObject? stored, JsonNode? exp)
    {
        if (exp is null)
            return !HasValue(stored);
        if (!HasValue(stored))
            return false;
        var v = stored!["value"];
        if (TryParsePythonFloat(v, out var dv) && TryParsePythonFloat(exp, out var de))
            return Math.Abs(dv - de) <= TolMm;
        return string.Equals(ValidationJson.NodeAsString(v), ValidationJson.NodeAsString(exp), StringComparison.Ordinal);
    }

    private static (List<JsonObject> Entries, JsonObject MapObj) ExtractEntries(JsonObject data)
    {
        var m = data["map"] as JsonObject;
        var inner = m?["map"] as JsonObject ?? new JsonObject();
        var entries = (inner["entries"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        return (entries, inner);
    }

    private static HashSet<(long ElementId, string Guid)> OverrideKeys(JsonObject mp)
    {
        var set = new HashSet<(long, string)>();
        foreach (var o in (mp["overrides"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var eid = ValidationJson.RequireInt64(o["element_id"], "override.element_id");
            var guid = ValidationJson.RequireString(o["guid"], "override.guid");
            set.Add((eid, guid));
        }
        return set;
    }

    private static bool IsOverride(JsonObject rebar, string guid, string binding, HashSet<(long, string)> overrides)
    {
        if (string.Equals(binding, "type", StringComparison.Ordinal))
        {
            var tid = ValidationJson.GetOptionalInt64(rebar, "type_id");
            return tid.HasValue && overrides.Contains((tid.Value, guid));
        }
        var rid = ValidationJson.RequireInt64(rebar["id"], "rebar.id");
        return overrides.Contains((rid, guid));
    }

    public static string RowStatus(JsonObject? stored, JsonNode? exp, string state, bool isOverride)
    {
        if (state == "unsupported") return "UNSUPPORTED";
        if (state == "unknown") return "UNKNOWN";
        if (isOverride) return StoredEquals(stored, exp) ? "OVERRIDE_MATCH" : "OVERRIDE_MISMATCH";
        if (StoredEquals(stored, exp)) return "OK";
        if (exp is null) return "NOT_EXPECTED";
        if (!HasValue(stored)) return "MISSING";
        return "STALE";
    }

    // ---------------------------------------------------------------------------------------------- model data
    public static JsonObject ModelData(
        JsonObject data,
        JsonObject? profile,
        JsonObject? baseline = null,
        JsonArray? expectOther = null)
    {
        var findings = new List<JsonObject>();
        var (entries, mp) = ExtractEntries(data);
        if (!ValidationJson.IsTruthy(data["map"]) || entries.Count == 0)
        {
            findings.Add(new JsonObject
            {
                ["rule"] = "MD-001",
                ["status"] = "FAIL",
                ["detail"] = "no tag parameter map or the map has no entries",
            });
            return new JsonObject { ["verdict"] = "FAIL", ["findings"] = ToJsonArray(findings), ["rows"] = new JsonArray() };
        }

        var scope = ValidationJson.GetOptionalString(mp, "scope") ?? "owned";
        var overrides = OverrideKeys(mp);
        var mpProf = ValidationJson.NodeAsString(mp["profile"]) ?? "None";
        findings.Add(new JsonObject
        {
            ["rule"] = "MD-001",
            ["status"] = "PASS",
            ["detail"] = $"{entries.Count} entries, scope {scope}, profile {mpProf}",
        });

        var binds = (data["bindings"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        foreach (var e in entries)
        {
            var eGuid = ValidationJson.RequireString(e["guid"], "entry.guid");
            var eName = ValidationJson.RequireString(e["name"], "entry.name");
            var eBinding = ValidationJson.RequireString(e["binding"], "entry.binding");
            var mine = binds.Where(b => string.Equals(ValidationJson.GetOptionalString(b, "guid"), eGuid, StringComparison.Ordinal)).ToList();
            if (mine.Count != 1)
            {
                findings.Add(new JsonObject
                {
                    ["rule"] = "MD-002",
                    ["status"] = "FAIL",
                    ["name"] = eName,
                    ["detail"] = $"{mine.Count} bindings for the GUID",
                });
                continue;
            }
            var b = mine[0];
            var orig = ToInt64Set(e["original_categories"] as JsonArray);
            var catIds = ToInt64Set(b["category_ids"] as JsonArray);
            var kept = orig.IsSubsetOf(catIds);
            var rebarBound = BindsRebar(b, data);
            var bKind = ValidationJson.RequireString(b["kind"], "binding.kind");
            var ok = rebarBound && string.Equals(bKind, eBinding, StringComparison.Ordinal) && kept;
            findings.Add(new JsonObject
            {
                ["rule"] = "MD-002",
                ["status"] = ok ? "PASS" : "FAIL",
                ["name"] = eName,
                ["kind"] = bKind,
                ["rebar_bound"] = rebarBound,
                ["original_categories_kept"] = kept,
                ["categories"] = (b["category_ids"] as JsonArray)?.Count ?? 0,
            });
        }

        foreach (var n in entries.Select(e => ValidationJson.RequireString(e["name"], "entry.name")).Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal))
        {
            var count = binds.Count(b => string.Equals(ValidationJson.GetOptionalString(b, "name"), n, StringComparison.Ordinal));
            findings.Add(new JsonObject
            {
                ["rule"] = "MD-003",
                ["status"] = count == 1 ? "PASS" : "FAIL",
                ["name"] = n,
                ["bindings_with_name"] = count,
            });
        }

        var rows = new List<JsonObject>();
        var (inScope, ev) = RebarScope(data, scope);
        var inScopeIds = new HashSet<long>(inScope.Select(r => ValidationJson.RequireInt64(r["id"], "rebar.id")));
        var profDef = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var p in (profile?["params"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            profDef[ValidationJson.RequireString(p["guid"], "profile.param.guid")] = p;
        var kindDoc = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var b in binds)
        {
            var bg = ValidationJson.GetOptionalString(b, "guid");
            if (!string.IsNullOrEmpty(bg))
                kindDoc[bg] = ValidationJson.RequireString(b["kind"], "binding.kind");
        }

        foreach (var r in inScope)
        {
            var rid = ValidationJson.RequireInt64(r["id"], "rebar.id");
            var native = ValidationJson.RequireObject(r["native"], "rebar.native");
            var storedMap = r["stored"] as JsonObject ?? new JsonObject();
            foreach (var e in entries)
            {
                var eGuid = ValidationJson.RequireString(e["guid"], "entry.guid");
                var eName = ValidationJson.RequireString(e["name"], "entry.name");
                var eBind = ValidationJson.RequireString(e["binding"], "entry.binding");
                var defn = profDef.TryGetValue(eGuid, out var pd) ? pd : e;
                var kind = kindDoc.TryGetValue(eGuid, out var kd) ? kd : eBind;
                var stEntry = storedMap[eGuid] as JsonObject;
                var stored = stEntry?[kind == "type" ? "type" : "instance"] as JsonObject ?? new JsonObject { ["exists"] = false };
                var (exp, state) = Expectation(defn, native);
                var status = RowStatus(stored, exp, state, IsOverride(r, eGuid, kind, overrides));
                rows.Add(new JsonObject
                {
                    ["rebar"] = rid,
                    ["type"] = ValidationJson.DeepClone(r["type"]),
                    ["type_id"] = ValidationJson.DeepClone(r["type_id"]),
                    ["name"] = eName,
                    ["guid"] = eGuid,
                    ["source"] = ValidationJson.DeepClone(defn["source"]),
                    ["binding"] = kind,
                    ["expected"] = exp,
                    ["stored"] = ValidationJson.DeepClone(stored["value"]),
                    ["status"] = status,
                });
            }
        }

        var md4 = new JsonObject
        {
            ["rule"] = "MD-004",
            ["status"] = inScope.Count > 0 && rows.Count > 0 ? "PASS" : "FAIL",
            ["rebar_in_scope"] = inScope.Count,
            ["rows"] = rows.Count,
        };
        if (scope != "all")
        {
            md4["ownership_evidence"] = ev.Model;
            if (ev.Model == "pre_v4")
            {
                var u = UncertifiedScopeFinding("MD-004", ev);
                foreach (var (k, v) in u) md4[k] = ValidationJson.DeepClone(v);
                md4["detail"] = ValidationJson.GetOptionalString(md4, "detail") +
                                "; rows below use the Owner-only flag of the snapshot and are reference only";
            }
            else
            {
                md4["stamps"] = StampCounts(ev);
                if (ev.Model == "inconsistent")
                {
                    md4["status"] = "FAIL";
                    md4["detail"] = "OWNERSHIP_EVIDENCE_INCONSISTENT: a rebar with contradictory stamp evidence is never in scope; the snapshot must be taken again";
                    var pArr = new JsonArray();
                    foreach (var (pr, pd) in ev.Problems.Take(50))
                        pArr.Add(new JsonObject { ["rebar"] = pr.HasValue ? JsonValue.Create(pr.Value) : null, ["detail"] = pd });
                    md4["problems"] = pArr;
                }
            }
        }
        findings.Add(md4);

        string[] statuses = ["STALE", "MISSING", "NOT_EXPECTED", "OVERRIDE_MISMATCH", "OVERRIDE_MATCH", "UNSUPPORTED", "UNKNOWN"];
        var cnt = statuses.ToDictionary(s => s, s => rows.Count(x => ValidationJson.GetOptionalString(x, "status") == s), StringComparer.Ordinal);
        var md5 = RowFailStatuses.Any(s => cnt[s] > 0) ? "FAIL"
            : cnt["UNSUPPORTED"] > 0 ? "UNSUPPORTED"
            : cnt["UNKNOWN"] > 0 ? "NOT_TESTED"
            : "PASS";
        var md5f = new JsonObject { ["rule"] = "MD-005", ["status"] = md5 };
        foreach (var s in statuses) md5f[s.ToLowerInvariant()] = cnt[s];
        if (scope != "all" && !ev.Certified && md5 == "PASS")
        {
            md5f["status"] = "NOT_TESTED";
            md5f["detail"] = "rows agree, but the owned scope is not certified (ownership evidence " + ev.Model + "): no PASS";
        }
        findings.Add(md5f);

        if (cnt["OVERRIDE_MISMATCH"] > 0)
        {
            var ovArr = new JsonArray();
            foreach (var x in rows.Where(x => ValidationJson.GetOptionalString(x, "status") == "OVERRIDE_MISMATCH").Take(50))
            {
                ovArr.Add(new JsonObject
                {
                    ["rebar"] = ValidationJson.DeepClone(x["rebar"]),
                    ["type_id"] = ValidationJson.DeepClone(x["type_id"]),
                    ["name"] = ValidationJson.DeepClone(x["name"]),
                    ["expected"] = ValidationJson.DeepClone(x["expected"]),
                    ["stored"] = ValidationJson.DeepClone(x["stored"]),
                });
            }
            findings.Add(new JsonObject
            {
                ["rule"] = "MD-005",
                ["status"] = "FAIL",
                ["detail"] = "manual overrides that differ from the native value: kept in the model, documentation release blocked until the engineer resolves them",
                ["overrides"] = ovArr,
            });
        }
        if (cnt["OVERRIDE_MATCH"] > 0)
        {
            findings.Add(new JsonObject
            {
                ["rule"] = "MD-005",
                ["status"] = "INFO",
                ["detail"] = "manual overrides equal to the native value",
                ["overrides"] = cnt["OVERRIDE_MATCH"],
            });
        }

        // MD-006
        var hostCreated = new HashSet<string>(
            entries.Where(e => ValidationJson.GetOptionalString(e, "action") is "bound_new" or "category_added")
                   .Select(e => ValidationJson.RequireString(e["guid"], "entry.guid")),
            StringComparer.Ordinal);
        var outside = new JsonArray();
        var outsideCount = 0;
        var outsideByStamp = new Dictionary<string, int>(StringComparer.Ordinal);
        if (scope != "all")
        {
            foreach (var r in (data["rebar"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                var rid = ValidationJson.RequireInt64(r["id"], "rebar.id");
                if (inScopeIds.Contains(rid)) continue;
                outsideCount++;
                var kind = ev.Kinds.TryGetValue(rid, out var ek) ? ek : (ev.Model == "pre_v4" ? "unknown_pre_v4" : "inconsistent");
                var storedMap = r["stored"] as JsonObject ?? new JsonObject();
                foreach (var e in entries)
                {
                    var eGuid = ValidationJson.RequireString(e["guid"], "entry.guid");
                    var eBind = ValidationJson.RequireString(e["binding"], "entry.binding");
                    if (eBind != "instance" || !hostCreated.Contains(eGuid)) continue;
                    var inst = (storedMap[eGuid] as JsonObject)?["instance"] as JsonObject;
                    if (HasValue(inst))
                    {
                        outside.Add(new JsonObject
                        {
                            ["rebar"] = rid,
                            ["name"] = ValidationJson.DeepClone(e["name"]),
                            ["stamp"] = kind,
                            ["value"] = ValidationJson.DeepClone(inst!["value"]),
                        });
                        outsideByStamp[kind] = outsideByStamp.TryGetValue(kind, out var c) ? c + 1 : 1;
                    }
                }
            }
        }
        var md6 = new JsonObject
        {
            ["rule"] = "MD-006",
            ["status"] = outside.Count > 0 ? "FAIL" : "PASS",
            ["values_outside_scope"] = outside,
            ["rebar_outside_scope"] = outsideCount,
        };
        if (scope != "all")
        {
            var byObj = new JsonObject();
            foreach (var kv in outsideByStamp) byObj[kv.Key] = kv.Value;
            md6["values_outside_by_stamp"] = byObj;
            if (outside.Count > 0)
            {
                md6["detail"] = "values of host-bound parameters on rebar outside the owned scope (copied or legacy stamps inherit them and are never synchronised by the host): kept in the model, the engineer resolves them";
            }
            else if (!ev.Certified)
            {
                md6["status"] = "NOT_TESTED";
                md6["detail"] = "no value outside the Owner-only scope, but copied / legacy stamps cannot be told apart in this snapshot (ownership evidence " + ev.Model + ")";
            }
        }
        findings.Add(md6);

        // MD-007 & MD-008
        if (profile is null)
        {
            findings.Add(new JsonObject { ["rule"] = "MD-007", ["status"] = "NOT_TESTED", ["detail"] = "no profile given: map completeness not verified" });
            findings.Add(new JsonObject { ["rule"] = "MD-008", ["status"] = "NOT_TESTED", ["detail"] = "no profile given: retired parameters not verified" });
        }
        else
        {
            var shared = new HashSet<string>((data["shared_guids"] as JsonArray ?? new JsonArray()).Select(ValidationJson.NodeAsString).Where(s => s is not null)!, StringComparer.Ordinal);
            var fams = new HashSet<string>((data["families"] as JsonArray ?? new JsonArray()).Select(ValidationJson.NodeAsString).Where(s => s is not null)!, StringComparer.Ordinal);
            var mapped = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var e in entries) mapped[ValidationJson.RequireString(e["guid"], "entry.guid")] = e;
            var prof = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var p in (profile["params"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                prof[ValidationJson.RequireString(p["guid"], "profile.param.guid")] = p;

            foreach (var (g, p) in prof)
            {
                var pName = ValidationJson.RequireString(p["name"], "p.name");
                var inDoc = shared.Contains(g);
                var usedBy = p["used_by"] as JsonArray;
                var needed = inDoc && (usedBy is null || usedBy.Count == 0 || usedBy.Any(u => ValidationJson.NodeAsString(u) is string fn && fams.Contains(fn)));
                if (needed && !mapped.ContainsKey(g))
                {
                    findings.Add(new JsonObject { ["rule"] = "MD-007", ["status"] = "FAIL", ["name"] = pName, ["detail"] = "needed (tag family loaded) but not mapped" });
                }
                else if (!needed && mapped.ContainsKey(g))
                {
                    findings.Add(new JsonObject { ["rule"] = "MD-007", ["status"] = "FAIL", ["name"] = pName, ["detail"] = "mapped although no loaded tag family reads it" });
                }
                else if (mapped.TryGetValue(g, out var e))
                {
                    var pSrcGuid = ValidationJson.GetOptionalString(p, "source_guid");
                    var eSrcGuid = ValidationJson.GetOptionalString(e, "source_guid");
                    if (string.IsNullOrEmpty(pSrcGuid)) pSrcGuid = null;
                    if (string.IsNullOrEmpty(eSrcGuid)) eSrcGuid = null;
                    var pSource = ValidationJson.RequireString(p["source"], "p.source");
                    var eSource = ValidationJson.RequireString(e["source"], "e.source");
                    var pBind = ValidationJson.RequireString(p["binding"], "p.binding");
                    var eBind = ValidationJson.RequireString(e["binding"], "e.binding");
                    var eAction = ValidationJson.GetOptionalString(e, "action");
                    var same = string.Equals(pName, ValidationJson.GetOptionalString(e, "name"), StringComparison.Ordinal) &&
                               string.Equals(pSource, eSource, StringComparison.Ordinal) &&
                               string.Equals(pSrcGuid, eSrcGuid, StringComparison.Ordinal) &&
                               (string.Equals(pBind, eBind, StringComparison.Ordinal) || eAction is "already_bound" or "category_added");
                    findings.Add(new JsonObject
                    {
                        ["rule"] = "MD-007",
                        ["status"] = same ? "PASS" : "FAIL",
                        ["name"] = pName,
                        ["detail"] = same ? "agrees with the profile" : $"map {eSource}/{eBind} vs profile {pSource}/{pBind}",
                    });
                }
                else
                {
                    findings.Add(new JsonObject { ["rule"] = "MD-007", ["status"] = "INFO", ["name"] = pName, ["detail"] = "not needed in this document (absent or no tag family)" });
                }
            }
            foreach (var (g, e) in mapped)
            {
                if (!prof.ContainsKey(g))
                {
                    findings.Add(new JsonObject
                    {
                        ["rule"] = "MD-007",
                        ["status"] = "FAIL",
                        ["name"] = ValidationJson.RequireString(e["name"], "e.name"),
                        ["detail"] = "mapped but not in the profile (not retired)",
                    });
                }
            }

            var retired = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var r in (profile["retired"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                retired[ValidationJson.RequireString(r["guid"], "retired.guid")] = r;
            var details = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var h in (mp["history"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                foreach (var d in (h["retired_details"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                    details[ValidationJson.RequireString(d["guid"], "retired_detail.guid")] = d;
            }
            foreach (var (g, r) in retired)
            {
                var left = new JsonArray();
                foreach (var x in inScope)
                {
                    var st = (x["stored"] as JsonObject)?[g] as JsonObject;
                    if (HasValue(st?["instance"] as JsonObject) || HasValue(st?["type"] as JsonObject))
                        left.Add(ValidationJson.RequireInt64(x["id"], "rebar.id"));
                }
                var stStatus = left.Count > 0 ? "FAIL" : "PASS";
                var info = new JsonObject
                {
                    ["rule"] = "MD-008",
                    ["name"] = ValidationJson.RequireString(r["name"], "retired.name"),
                    ["values_left_on_rebar"] = left,
                };
                var b = binds.Where(x => string.Equals(ValidationJson.GetOptionalString(x, "guid"), g, StringComparison.Ordinal)).ToList();
                if (details.TryGetValue(g, out var d))
                {
                    var recStatus = ValidationJson.GetOptionalString(d, "status");
                    info["recorded"] = recStatus is null ? null : JsonValue.Create(recStatus);
                    if (recStatus == "binding_restored")
                    {
                        var want = ToInt64Set(d["original_categories"] as JsonArray);
                        want.ExceptWith(ToInt64Set(d["original_categories_no_longer_bound"] as JsonArray));
                        want.UnionWith(ToInt64Set(d["categories_added_since_bind_kept"] as JsonArray));
                        var restored = b.Count > 0 && ToInt64Set(b[0]["category_ids"] as JsonArray).SetEquals(want) && !BindsRebar(b[0], data);
                        info["binding_restored_exactly"] = restored;
                        if (!restored) stStatus = "FAIL";
                    }
                    else if (recStatus is "binding_removed" or "rebar_removed_from_binding")
                    {
                        var removed = b.Count == 0 || !BindsRebar(b[0], data);
                        info["binding_removed"] = removed;
                        if (!removed) stStatus = "FAIL";
                    }
                    else if (recStatus == "refused")
                    {
                        stStatus = "FAIL";
                        info["detail"] = "retirement refused by the host: manual or unknown-provenance values kept; the engineer must resolve them";
                    }
                }
                else if (mapped.ContainsKey(g))
                {
                    stStatus = "FAIL";
                    info["detail"] = "retired in the profile but still maintained in the map";
                }
                info["status"] = stStatus;
                findings.Add(info);
            }
        }

        // MD-009
        if (baseline is null)
        {
            findings.Add(new JsonObject
            {
                ["rule"] = "MD-009",
                ["status"] = "NOT_TESTED",
                ["detail"] = "no baseline snapshot: preservation of pre-existing bindings not verified",
            });
        }
        else
        {
            var now = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var b in binds)
            {
                var bg = ValidationJson.GetOptionalString(b, "guid");
                if (!string.IsNullOrEmpty(bg)) now[bg] = b;
            }
            var lost = new JsonArray();
            var baseCount = 0;
            foreach (var b0 in (baseline["bindings"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                var g = ValidationJson.GetOptionalString(b0, "guid");
                if (string.IsNullOrEmpty(g)) continue;
                baseCount++;
                if (!now.TryGetValue(g, out var b1) || !ToInt64Set(b0["category_ids"] as JsonArray).IsSubsetOf(ToInt64Set(b1["category_ids"] as JsonArray)))
                    lost.Add(ValidationJson.DeepClone(b0["name"]));
            }
            findings.Add(new JsonObject
            {
                ["rule"] = "MD-009",
                ["status"] = lost.Count > 0 ? "FAIL" : "PASS",
                ["lost_categories"] = lost,
                ["detail"] = $"{baseCount} pre-existing shared bindings compared with the baseline",
            });
        }

        if (expectOther is not null)
        {
            var otherVals = (data["other_category_values"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
            foreach (var ex in expectOther.OfType<JsonObject>())
            {
                var exEid = ValidationJson.RequireInt64(ex["element_id"], "expect_other.element_id");
                var exGuid = ValidationJson.RequireString(ex["guid"], "expect_other.guid");
                var exVal = ValidationJson.RequireDouble(ex["value"], "expect_other.value");
                var hit = otherVals.FirstOrDefault(o =>
                    ValidationJson.GetOptionalInt64(o, "element_id") == exEid &&
                    string.Equals(ValidationJson.GetOptionalString(o, "guid"), exGuid, StringComparison.Ordinal));
                var ok = hit is not null && TryParsePythonFloat(hit["value"], out var hv) && Math.Abs(hv - exVal) <= TolMm;
                findings.Add(new JsonObject
                {
                    ["rule"] = "MD-009",
                    ["status"] = ok ? "PASS" : "FAIL",
                    ["element"] = ValidationJson.DeepClone(ex["element_id"]),
                    ["expected"] = ValidationJson.DeepClone(ex["value"]),
                    ["found"] = hit is not null ? ValidationJson.DeepClone(hit["value"]) : null,
                    ["detail"] = ValidationJson.GetOptionalString(ex, "note") ?? "value on another category preserved",
                });
            }
        }

        return new JsonObject
        {
            ["verdict"] = Verdict(findings),
            ["findings"] = ToJsonArray(findings),
            ["rows"] = ToJsonArray(rows),
        };
    }

    // ---------------------------------------------------------------------------------------------- annotation
    private static (double? Shown, string? How) ShownStep(JsonObject fam, JsonObject native, JsonObject stored, string? twinGuid)
    {
        if (ValidationJson.IsTruthy(fam["native_spacing_label"]) && ValidationJson.IsTruthy(native["spacing_mm"]))
            return (ValidationJson.RequireDouble(native["spacing_mm"], "native.spacing_mm"), "native");
        if (!string.IsNullOrEmpty(twinGuid))
        {
            var inst = (stored[twinGuid] as JsonObject)?["instance"] as JsonObject;
            if (HasValue(inst) && TryParsePythonFloat(inst!["value"], out var tv))
                return (tv, "twin");
        }
        return (null, null);
    }

    public static JsonObject Annotation(JsonObject data, JsonObject? profile, JsonObject? md = null)
    {
        var findings = new List<JsonObject>();
        var tagFamilies = profile?["tag_families"] as JsonObject;
        if (profile is null || tagFamilies is null || tagFamilies.Count == 0)
        {
            findings.Add(new JsonObject { ["rule"] = "AN-000", ["status"] = "NOT_TESTED", ["detail"] = "no tag family description in the profile" });
            return new JsonObject { ["verdict"] = "NOT_TESTED", ["findings"] = ToJsonArray(findings) };
        }

        var (_, mp) = ExtractEntries(data);
        var scope = ValidationJson.GetOptionalString(mp, "scope") ?? "owned";
        var overrides = OverrideKeys(mp);

        var profByName = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var retiredNames = new HashSet<string>(StringComparer.Ordinal);
        var guidByName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in (profile["params"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var pn = ValidationJson.RequireString(p["name"], "p.name");
            profByName[pn] = p;
            guidByName[pn] = ValidationJson.RequireString(p["guid"], "p.guid");
        }
        foreach (var p in (profile["retired"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Concat((profile["not_filled_parallel_label"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()))
        {
            var pn = ValidationJson.RequireString(p["name"], "p.name");
            retiredNames.Add(pn);
            guidByName[pn] = ValidationJson.RequireString(p["guid"], "p.guid");
        }

        var kindByGuid = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var b in (data["bindings"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var bg = ValidationJson.GetOptionalString(b, "guid");
            if (!string.IsNullOrEmpty(bg))
                kindByGuid[bg] = ValidationJson.RequireString(b["kind"], "binding.kind");
        }

        var (inScope, ev) = RebarScope(data, scope);
        var rebars = inScope.ToDictionary(r => ValidationJson.RequireInt64(r["id"], "rebar.id"));
        var tags = (data["tags"] as JsonArray ?? new JsonArray())
            .OfType<JsonObject>()
            .Where(t =>
            {
                var famName = ValidationJson.GetOptionalString(t, "family");
                return famName is not null && tagFamilies.ContainsKey(famName) &&
                       (t["tagged"] as JsonArray ?? new JsonArray()).Any(x => ValidationJson.TryGetInt64(x, out var id) && rebars.ContainsKey(id));
            })
            .ToList();

        if (tags.Count == 0)
        {
            findings.Add(new JsonObject { ["rule"] = "AN-000", ["status"] = "NOT_TESTED", ["detail"] = "no tag of a described family on rebar in scope" });
            return new JsonObject { ["verdict"] = "NOT_TESTED", ["findings"] = ToJsonArray(findings) };
        }

        findings.Add(new JsonObject { ["rule"] = "AN-000", ["status"] = "PASS", ["tags"] = tags.Count });
        if (!ev.Certified)
            findings.Add(UncertifiedScopeFinding("AN-000", ev));

        foreach (var t in tags)
        {
            var famName = ValidationJson.RequireString(t["family"], "tag.family");
            var fam = ValidationJson.RequireObject(tagFamilies[famName], $"tag_families.{famName}");
            var tType = ValidationJson.GetOptionalString(t, "type") ?? "";
            var taggedIds = (t["tagged"] as JsonArray ?? new JsonArray())
                .Select(x => ValidationJson.TryGetInt64(x, out var id) ? (long?)id : null)
                .Where(id => id.HasValue && rebars.ContainsKey(id.Value))
                .Select(id => id!.Value)
                .ToList();

            foreach (var rid in taggedIds)
            {
                var r = rebars[rid];
                var nat = ValidationJson.RequireObject(r["native"], "rebar.native");
                var sto = r["stored"] as JsonObject ?? new JsonObject();

                foreach (var pnameNode in fam["reads"] as JsonArray ?? new JsonArray())
                {
                    var pname = ValidationJson.RequireString(pnameNode, "fam.reads");
                    if (!profByName.TryGetValue(pname, out var p))
                    {
                        if (!retiredNames.Contains(pname))
                        {
                            findings.Add(new JsonObject
                            {
                                ["rule"] = "AN-001",
                                ["status"] = "NOT_TESTED",
                                ["tag"] = ValidationJson.DeepClone(t["id"]),
                                ["rebar"] = rid,
                                ["parameter"] = pname,
                                ["detail"] = "read by the tag family but not described in the profile",
                            });
                        }
                        continue;
                    }
                    var pGuid = ValidationJson.RequireString(p["guid"], "p.guid");
                    if (!kindByGuid.TryGetValue(pGuid, out var kind))
                    {
                        findings.Add(new JsonObject
                        {
                            ["rule"] = "AN-001",
                            ["status"] = "FAIL",
                            ["tag"] = ValidationJson.DeepClone(t["id"]),
                            ["rebar"] = rid,
                            ["parameter"] = pname,
                            ["detail"] = "read by the tag family but not bound in the document",
                        });
                        continue;
                    }
                    var stored = (sto[pGuid] as JsonObject)?[kind == "type" ? "type" : "instance"] as JsonObject ?? new JsonObject { ["exists"] = false };
                    var (exp, state) = Expectation(p, nat);
                    var rs = RowStatus(stored, exp, state, IsOverride(r, pGuid, kind, overrides));
                    var st = rs switch
                    {
                        "OK" or "OVERRIDE_MATCH" => "PASS",
                        "UNSUPPORTED" => "UNSUPPORTED",
                        "UNKNOWN" => "NOT_TESTED",
                        _ => "FAIL",
                    };
                    if (st != "PASS")
                    {
                        findings.Add(new JsonObject
                        {
                            ["rule"] = "AN-001",
                            ["status"] = st,
                            ["tag"] = ValidationJson.DeepClone(t["id"]),
                            ["type"] = ValidationJson.DeepClone(t["type"]),
                            ["rebar"] = rid,
                            ["parameter"] = pname,
                            ["row"] = rs,
                            ["expected"] = exp,
                            ["stored"] = ValidationJson.DeepClone(stored["value"]),
                        });
                    }
                }

                var pairs = fam["pairs"] as JsonObject ?? new JsonObject();
                var stepType = ValidationJson.CompileSearchRegex(ValidationJson.GetOptionalString(fam, "step_types_regex") ?? "$^").IsMatch(tType);
                var countType = ValidationJson.CompileSearchRegex(ValidationJson.GetOptionalString(fam, "count_types_regex") ?? "$^").IsMatch(tType);
                var pairSpacing = ValidationJson.GetOptionalString(pairs, "spacing");
                var pairQty = ValidationJson.GetOptionalString(pairs, "quantity");
                var twS = !string.IsNullOrEmpty(pairSpacing) && guidByName.TryGetValue(pairSpacing, out var gs) ? gs : null;
                var twQ = !string.IsNullOrEmpty(pairQty) && guidByName.TryGetValue(pairQty, out var gq) ? gq : null;

                if (stepType && twS is not null && ValidationJson.IsTruthy(nat["spacing_mm"]) && HasValue((sto[twS] as JsonObject)?["instance"] as JsonObject))
                {
                    findings.Add(new JsonObject
                    {
                        ["rule"] = "AN-002",
                        ["status"] = "FAIL",
                        ["tag"] = ValidationJson.DeepClone(t["id"]),
                        ["rebar"] = rid,
                        ["detail"] = "built-in Spacing and its ADSK_ twin both filled: step printed twice",
                    });
                }
                if (countType && twQ is not null && ValidationJson.IsTruthy(nat["quantity"]) && HasValue((sto[twQ] as JsonObject)?["instance"] as JsonObject))
                {
                    findings.Add(new JsonObject
                    {
                        ["rule"] = "AN-002",
                        ["status"] = "FAIL",
                        ["tag"] = ValidationJson.DeepClone(t["id"]),
                        ["rebar"] = rid,
                        ["detail"] = "built-in Quantity and its ADSK_ twin both filled: count printed twice",
                    });
                }

                if (stepType)
                {
                    var kindL = LayoutKind(nat);
                    double? act = kindL == "uniform" ? ValidationJson.RequireDouble((nat["gaps_mm"] as JsonArray)![0], "gaps_mm[0]") : null;
                    var (shown, how) = ShownStep(fam, nat, sto, twS);
                    if (kindL == "single")
                    {
                        findings.Add(new JsonObject
                        {
                            ["rule"] = "AN-003",
                            ["status"] = "INFO",
                            ["tag"] = ValidationJson.DeepClone(t["id"]),
                            ["rebar"] = rid,
                            ["detail"] = "single bar: no step to show",
                        });
                    }
                    else if (kindL == "free_form")
                    {
                        findings.Add(new JsonObject
                        {
                            ["rule"] = "AN-003",
                            ["status"] = "UNSUPPORTED",
                            ["tag"] = ValidationJson.DeepClone(t["id"]),
                            ["rebar"] = rid,
                            ["detail"] = "FreeForm (not shape-driven) rebar: bar positions not measurable, the step cannot be verified",
                        });
                    }
                    else if (kindL == "unrecognized")
                    {
                        findings.Add(new JsonObject
                        {
                            ["rule"] = "AN-003",
                            ["status"] = "NOT_TESTED",
                            ["tag"] = ValidationJson.DeepClone(t["id"]),
                            ["rebar"] = rid,
                            ["detail"] = "layout not recognized (no gap measurement, or the two measurements disagree)",
                        });
                    }
                    else if (kindL == "non_uniform")
                    {
                        findings.Add(new JsonObject
                        {
                            ["rule"] = "AN-003",
                            ["status"] = shown.HasValue ? "FAIL" : "NOT_TESTED",
                            ["tag"] = ValidationJson.DeepClone(t["id"]),
                            ["rebar"] = rid,
                            ["detail"] = "unequal gaps between bars" + (shown.HasValue
                                ? $": a single step {ValidationJson.FormatPyFloat(shown.Value)} is shown, no single step is correct"
                                : ": no step shown; the distribution must be dimensioned on the drawing (not checked automatically)"),
                            ["gaps_mm"] = ValidationJson.DeepClone(nat["gaps_mm"]),
                        });
                    }
                    else if (!shown.HasValue)
                    {
                        var lr = ValidationJson.NodeAsString(nat["layout_rule"]) ?? "None";
                        findings.Add(new JsonObject
                        {
                            ["rule"] = "AN-003",
                            ["status"] = "FAIL",
                            ["tag"] = ValidationJson.DeepClone(t["id"]),
                            ["type"] = ValidationJson.DeepClone(t["type"]),
                            ["rebar"] = rid,
                            ["actual_mm"] = act.HasValue ? JsonValue.Create(act.Value) : null,
                            ["detail"] = "STEP_NOT_SHOWN: the label reads Revit's Spacing, empty for this layout (" + lr + ")",
                        });
                    }
                    else if (Math.Abs(shown.Value - act!.Value) > TolShown)
                    {
                        var over = twS is not null && IsOverride(r, twS, "instance", overrides);
                        var why = how == "twin" && over
                            ? "a manual override of the ADSK_ twin differs from the actual spacing"
                            : how == "native"
                                ? "Revit's own Spacing shows the ASSIGNED (layout) value, not the actual spacing between bars"
                                : "the ADSK_ twin differs from the actual spacing";
                        findings.Add(new JsonObject
                        {
                            ["rule"] = "AN-003",
                            ["status"] = "FAIL",
                            ["tag"] = ValidationJson.DeepClone(t["id"]),
                            ["rebar"] = rid,
                            ["shown_mm"] = shown.Value,
                            ["via"] = how,
                            ["actual_mm"] = act.Value,
                            ["layout_rule"] = ValidationJson.DeepClone(nat["layout_rule"]),
                            ["detail"] = why,
                        });
                    }
                }
            }
        }

        if (!findings.Any(f => ValidationJson.GetOptionalString(f, "rule") is "AN-001" or "AN-002" or "AN-003" &&
                               Ranks.Contains(ValidationJson.GetOptionalString(f, "status"), StringComparer.Ordinal)))
        {
            findings.Add(new JsonObject { ["rule"] = "AN-001..003", ["status"] = "PASS", ["detail"] = "no failing tag" });
        }

        return new JsonObject { ["verdict"] = Verdict(findings), ["findings"] = ToJsonArray(findings) };
    }

    // ---------------------------------------------------------------------------------------------- drawing text
    private static string FmtVal(double x)
    {
        var r = Math.Round(x, 0, MidpointRounding.ToEven);
        return Math.Abs(x - r) < 1e-6
            ? ((long)r).ToString(CultureInfo.InvariantCulture)
            : x.ToString("0.0", CultureInfo.InvariantCulture);
    }

    public static double HalfUp(double x, double step = 1.0) =>
        (long)(x / step + 0.5 + 1e-9) * step;

    private static int CountPhrase(IReadOnlyList<string> words, IReadOnlyList<string> phrase)
    {
        var n = 0;
        var k = phrase.Count;
        for (var i = 0; i <= words.Count - k; i++)
        {
            var match = true;
            for (var j = 0; j < k; j++)
            {
                if (!string.Equals(words[i + j], phrase[j], StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
            }
            if (match) n++;
        }
        return n;
    }

    private static (Dictionary<string, double?> Vals, Dictionary<string, (string Status, string Reason)> Why) DrawingValues(JsonObject nat, string? aGuid)
    {
        var kind = LayoutKind(nat);
        double? act = kind == "uniform" ? ValidationJson.RequireDouble((nat["gaps_mm"] as JsonArray)![0], "gaps_mm[0]") : null;
        var shapeParams = nat["shape_params"] as JsonObject;
        double? aMm = !string.IsNullOrEmpty(aGuid) ? ValidationJson.GetOptionalDouble(shapeParams, aGuid) : null;
        var vary = VaryingLength(nat);
        var barLen = ValidationJson.GetOptionalDouble(nat, "bar_length_mm");

        var vals = new Dictionary<string, double?>(StringComparer.Ordinal)
        {
            ["q"] = ValidationJson.GetOptionalDouble(nat, "quantity"),
            ["d"] = ValidationJson.GetOptionalDouble(nat, "bar_diameter_mm"),
            ["L_cm"] = barLen.HasValue && barLen.Value != 0.0 && !vary ? HalfUp(barLen.Value / 10.0) : null,
            ["A_mm"] = !vary ? aMm : null,
            ["A_cm"] = aMm.HasValue && aMm.Value != 0.0 && !vary ? HalfUp(aMm.Value / 10.0) : null,
            ["step"] = act,
            ["step_native"] = act,
            ["step5"] = act.HasValue ? HalfUp(act.Value, 5.0) : null,
        };

        var why = new Dictionary<string, (string Status, string Reason)>(StringComparer.Ordinal);
        foreach (var (k, v) in vals)
        {
            if (v.HasValue) continue;
            if (StepKeys.Contains(k))
            {
                why[k] = kind switch
                {
                    "single" => ("INFO", "single bar: no step"),
                    "free_form" => ("UNSUPPORTED", "FreeForm rebar: step not measurable"),
                    "unrecognized" => ("NOT_TESTED", "layout not recognized"),
                    "non_uniform" => ("NOT_TESTED", "unequal gaps: no single step is correct, the distribution must be dimensioned (not checked automatically; a printed single step is AN-003 FAIL)"),
                    _ => ("NOT_TESTED", "layout not recognized"),
                };
            }
            else if (k is "L_cm" or "A_mm" or "A_cm" && vary)
            {
                why[k] = ("UNSUPPORTED", "varying-length set: no single length / segment");
            }
            else if (kind == "free_form" && k is "A_mm" or "A_cm")
            {
                why[k] = ("UNSUPPORTED", "FreeForm rebar: no shape parameter");
            }
            else
            {
                why[k] = ("FAIL", "MISSING_VALUE: the native value the label prints is missing");
            }
        }
        return (vals, why);
    }

    public static JsonObject DrawingText(
        JsonObject data,
        JsonObject? profile,
        string? pdf,
        string? sheet,
        WordsLinesInput? wordsLines = null)
    {
        var findings = new List<JsonObject>();
        if ((string.IsNullOrWhiteSpace(pdf) && wordsLines is null) || profile is null)
        {
            findings.Add(new JsonObject { ["rule"] = "DR-000", ["status"] = "NOT_TESTED", ["detail"] = "no PDF or no profile given" });
            return new JsonObject { ["verdict"] = "NOT_TESTED", ["findings"] = ToJsonArray(findings), ["sheet"] = sheet };
        }
        if (wordsLines is null)
        {
            findings.Add(new JsonObject { ["rule"] = "DR-000", ["status"] = "NOT_TESTED", ["detail"] = DeferredPdfTextMessage });
            return new JsonObject { ["verdict"] = "NOT_TESTED", ["findings"] = ToJsonArray(findings), ["sheet"] = sheet };
        }

        var words = wordsLines.Words;
        var lines = wordsLines.Lines;
        foreach (var fb in (profile["drawing_forbidden"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var re = ValidationJson.CompileSearchRegex(ValidationJson.RequireString(fb["regex"], "drawing_forbidden.regex"));
            var hits = lines.Where(ln => re.IsMatch(ln)).ToList();
            var hitArr = new JsonArray();
            foreach (var h in hits.Take(10)) hitArr.Add(h);
            findings.Add(new JsonObject
            {
                ["rule"] = "DR-001",
                ["status"] = hits.Count > 0 ? "FAIL" : "PASS",
                ["pattern"] = ValidationJson.DeepClone(fb["id"]),
                ["lines"] = hitArr,
            });
        }

        var glyphs = new List<JsonObject>();
        foreach (var ln in lines)
        {
            foreach (var (ch, detail) in BrokenGlyphs)
            {
                if (ln.Contains(ch, StringComparison.Ordinal))
                    glyphs.Add(new JsonObject { ["line"] = ln, ["char"] = ch, ["detail"] = detail });
            }
        }
        var glyphArr = new JsonArray();
        foreach (var g in glyphs.Take(10)) glyphArr.Add(g);
        findings.Add(new JsonObject
        {
            ["rule"] = "DR-003",
            ["status"] = glyphs.Count > 0 ? "FAIL" : "PASS",
            ["broken_glyphs"] = glyphArr,
            ["limit"] = "text only: a glyph substituted by the font while the text stays correct is not visible here (DRAWING_LAYOUT)",
        });

        var (entries, mp) = ExtractEntries(data);
        var scope = ValidationJson.GetOptionalString(mp, "scope") ?? "owned";
        var sh = (data["sheets"] as JsonArray ?? new JsonArray())
            .OfType<JsonObject>()
            .FirstOrDefault(s => string.Equals(ValidationJson.GetOptionalString(s, "number"), sheet, StringComparison.Ordinal));
        var views = new HashSet<string>(
            (sh?["views"] as JsonArray ?? new JsonArray()).Select(ValidationJson.NodeAsString).Where(s => s is not null)!,
            StringComparer.Ordinal);
        var rebars = (data["rebar"] as JsonArray ?? new JsonArray())
            .OfType<JsonObject>()
            .ToDictionary(r => ValidationJson.RequireInt64(r["id"], "rebar.id"));
        var (inScope, ev) = RebarScope(data, scope);
        var scopeIds = new HashSet<long>(inScope.Select(r => ValidationJson.RequireInt64(r["id"], "rebar.id")));
        if (!ev.Certified)
            findings.Add(UncertifiedScopeFinding("DR-000", ev));

        var profParams = (profile["params"] as JsonArray ?? new JsonArray())
            .OfType<JsonObject>()
            .ToDictionary(p => ValidationJson.RequireString(p["name"], "p.name"), StringComparer.Ordinal);
        string? aGuid = null;
        if (profParams.TryGetValue("Арм_А", out var ap))
            aGuid = ValidationJson.GetOptionalString(ap, "source_guid");
        if (string.IsNullOrEmpty(aGuid))
            aGuid = entries.Where(e => ValidationJson.GetOptionalString(e, "name") == "Арм_А")
                           .Select(e => ValidationJson.GetOptionalString(e, "source_guid"))
                           .FirstOrDefault(s => !string.IsNullOrEmpty(s));

        int StatusRank(string s) => s switch { "INFO" => 0, "NOT_TESTED" => 1, "UNSUPPORTED" => 2, "FAIL" => 3, _ => 3 };

        var need = new Dictionary<string[], int>(SequenceOrdinalComparer.Instance);
        var drawingFormats = (profile["drawing_formats"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();

        foreach (var t in (data["tags"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var ov = ValidationJson.NodeAsString(t["owner_view"]);
            if (ov is null || !views.Contains(ov))
                continue;

            var tagged = new List<long>();
            var taggedSeen = new HashSet<long>();
            foreach (var iNode in t["tagged"] as JsonArray ?? new JsonArray())
            {
                if (ValidationJson.TryGetInt64(iNode, out var id) && taggedSeen.Add(id))
                    tagged.Add(id);
            }
            if (!tagged.Any(id => scopeIds.Contains(id)))
                continue;

            var missingRefs = tagged.Where(id => !rebars.ContainsKey(id)).ToList();
            var perRebar = tagged
                .Where(id => rebars.ContainsKey(id))
                .Select(rid =>
                {
                    var dv = DrawingValues(ValidationJson.RequireObject(rebars[rid]["native"], "rebar.native"), aGuid);
                    return (Rid: rid, dv.Vals, dv.Why);
                })
                .ToList();

            var tFam = ValidationJson.GetOptionalString(t, "family");
            var tType = ValidationJson.GetOptionalString(t, "type") ?? "";

            foreach (var fmt in drawingFormats)
            {
                if (!string.Equals(ValidationJson.GetOptionalString(fmt, "family"), tFam, StringComparison.Ordinal))
                    continue;
                var typeRe = ValidationJson.CompileSearchRegex(ValidationJson.RequireString(fmt["type_regex"], "fmt.type_regex"));
                if (!typeRe.IsMatch(tType))
                    continue;

                foreach (var phNode in (fmt["phrases"] as JsonArray ?? new JsonArray()).OfType<JsonArray>())
                {
                    var ph = phNode.Select(x => ValidationJson.RequireString(x, "phrase_tok")).ToList();
                    var phJoined = string.Join(" ", ph);
                    var keys = PlaceholderRe.Matches(phJoined).Select(m => m.Groups[1].Value).ToList();

                    if (missingRefs.Count > 0)
                    {
                        var tagArr = new JsonArray(); foreach (var id in tagged) tagArr.Add(id);
                        var missArr = new JsonArray(); foreach (var id in missingRefs) missArr.Add(id);
                        findings.Add(new JsonObject
                        {
                            ["rule"] = "DR-002",
                            ["tag"] = ValidationJson.DeepClone(t["id"]),
                            ["type"] = ValidationJson.DeepClone(t["type"]),
                            ["phrase"] = phJoined,
                            ["status"] = "NOT_TESTED",
                            ["rebar"] = tagArr,
                            ["missing_references"] = missArr,
                            ["detail"] = "the tag references elements that are not rebar of the snapshot: its text has no oracle",
                        });
                        continue;
                    }

                    var gaps = new List<(long Rid, List<string> Miss, Dictionary<string, (string Status, string Reason)> Why)>();
                    foreach (var (rid, vals, why) in perRebar)
                    {
                        var missKeys = keys.Where(k => !vals.TryGetValue(k, out var vv) || !vv.HasValue).ToList();
                        if (missKeys.Count > 0)
                            gaps.Add((rid, missKeys, why));
                    }
                    if (gaps.Count > 0)
                    {
                        var best = ("INFO", "");
                        var bestRank = -1;
                        foreach (var (_, missKeys, why) in gaps)
                        {
                            foreach (var k in missKeys)
                            {
                                var cand = why.TryGetValue(k, out var w) ? w : ("FAIL", "unknown placeholder");
                                var r = StatusRank(cand.Item1);
                                if (r > bestRank)
                                {
                                    bestRank = r;
                                    best = cand;
                                }
                            }
                        }
                        JsonNode rebarField;
                        if (tagged.Count == 1)
                        {
                            rebarField = JsonValue.Create(gaps[0].Rid);
                        }
                        else
                        {
                            var rArr = new JsonArray();
                            foreach (var g in gaps) rArr.Add(g.Rid);
                            rebarField = rArr;
                        }
                        var mKeysArr = new JsonArray();
                        foreach (var mk in gaps.SelectMany(g => g.Miss).Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal))
                            mKeysArr.Add(mk);
                        findings.Add(new JsonObject
                        {
                            ["rule"] = "DR-002",
                            ["tag"] = ValidationJson.DeepClone(t["id"]),
                            ["type"] = ValidationJson.DeepClone(t["type"]),
                            ["phrase"] = phJoined,
                            ["status"] = best.Item1,
                            ["rebar"] = rebarField,
                            ["missing"] = mKeysArr,
                            ["detail"] = best.Item2,
                        });
                        continue;
                    }

                    var variants = new HashSet<string[]>(SequenceOrdinalComparer.Instance);
                    foreach (var (_, vals, _) in perRebar)
                    {
                        var rendered = ph.Select(tok => PlaceholderRe.Replace(tok, m => FmtVal(vals[m.Groups[1].Value]!.Value))).ToArray();
                        variants.Add(rendered);
                    }
                    if (variants.Count > 1)
                    {
                        var tagArr = new JsonArray(); foreach (var id in tagged) tagArr.Add(id);
                        var varArr = new JsonArray();
                        foreach (var vStr in variants.Select(v => string.Join(" ", v)).OrderBy(s => s, StringComparer.Ordinal))
                            varArr.Add(vStr);
                        findings.Add(new JsonObject
                        {
                            ["rule"] = "DR-002",
                            ["tag"] = ValidationJson.DeepClone(t["id"]),
                            ["type"] = ValidationJson.DeepClone(t["type"]),
                            ["phrase"] = phJoined,
                            ["status"] = "NOT_TESTED",
                            ["rebar"] = tagArr,
                            ["variants"] = varArr,
                            ["detail"] = "multi-reference tag over rebar with different values: what the tag prints is not determined by the model, the text is not checked",
                        });
                        continue;
                    }

                    var toks = variants.First();
                    need[toks] = need.TryGetValue(toks, out var prev) ? prev + 1 : 1;
                }
            }
        }

        if (need.Count == 0)
        {
            findings.Add(new JsonObject
            {
                ["rule"] = "DR-002",
                ["status"] = "NOT_TESTED",
                ["detail"] = $"no checkable expectation derived for sheet {sheet ?? "None"}",
            });
        }

        foreach (var (toks, n) in need.OrderBy(kv => kv.Key, SequenceOrdinalComparer.Instance))
        {
            var found = CountPhrase(words, toks);
            if (toks.Length == 1 && BareNumberRe.IsMatch(toks[0]))
            {
                findings.Add(new JsonObject
                {
                    ["rule"] = "DR-002",
                    ["status"] = "NOT_TESTED",
                    ["phrase"] = toks[0],
                    ["needed"] = n,
                    ["found"] = found,
                    ["detail"] = "ambiguous: a bare number cannot be located on the sheet",
                });
                continue;
            }
            findings.Add(new JsonObject
            {
                ["rule"] = "DR-002",
                ["status"] = found >= n ? "PASS" : "FAIL",
                ["phrase"] = string.Join(" ", toks),
                ["needed"] = n,
                ["found"] = found,
            });
        }

        return new JsonObject
        {
            ["verdict"] = Verdict(findings),
            ["findings"] = ToJsonArray(findings),
            ["sheet"] = sheet,
            ["scope_note"] = "text presence only: positions, overlaps and graphics are DRAWING_LAYOUT",
        };
    }

    public static JsonObject Drawing(JsonObject data, JsonObject? profile, string? pdf, string? sheet, WordsLinesInput? wordsLines = null) =>
        DrawingText(data, profile, pdf, sheet, wordsLines);

    // ---------------------------------------------------------------------------------------------- drawing layout
    public static JsonObject DrawingLayout(string? pdf, JsonObject? profile = null, JsonArray? printRules = null)
    {
        var findings = new List<JsonObject>();
        if (printRules is null)
        {
            findings.Add(new JsonObject
            {
                ["rule"] = "DL-000",
                ["status"] = "NOT_TESTED",
                ["detail"] = string.IsNullOrWhiteSpace(pdf) ? "no PDF given: layout not checked" : DeferredPdfLayoutMessage,
            });
        }
        else
        {
            foreach (var r in printRules.OfType<JsonObject>())
            {
                var st = ValidationJson.GetOptionalString(r, "status");
                var mappedSt = st == "UNKNOWN" ? "NOT_TESTED" : st;
                findings.Add(new JsonObject
                {
                    ["rule"] = ValidationJson.DeepClone(r["rule"]),
                    ["status"] = mappedSt is null ? null : JsonValue.Create(mappedSt),
                    ["title"] = ValidationJson.DeepClone(r["title"]),
                    ["page"] = ValidationJson.DeepClone(r["page"]),
                    ["actual"] = ValidationJson.DeepClone(r["actual"]),
                });
            }
        }

        foreach (var what in LayoutNotCovered)
        {
            findings.Add(new JsonObject
            {
                ["rule"] = "DL-900",
                ["status"] = "NOT_TESTED",
                ["detail"] = "no automatic check: " + what,
            });
        }

        return new JsonObject { ["verdict"] = Verdict(findings), ["findings"] = ToJsonArray(findings) };
    }

    // ---------------------------------------------------------------------------------------------- schedule data
    public static JsonObject ScheduleData(JsonObject? report)
    {
        if (report is null)
        {
            var emptyF = new JsonArray
            {
                new JsonObject { ["rule"] = "SD-000", ["status"] = "NOT_TESTED", ["detail"] = "no schedule report given" },
            };
            return new JsonObject { ["verdict"] = "NOT_TESTED", ["findings"] = emptyF };
        }
        var st = ValidationJson.GetOptionalString(report, "status");
        var v = st switch { "PASS" => "PASS", "FAIL" => "FAIL", _ => "NOT_TESTED" };
        var bad = new JsonArray();
        foreach (var r in (report["rules"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Where(r => ValidationJson.GetOptionalString(r, "status") != "PASS").Take(30))
        {
            bad.Add(new JsonObject
            {
                ["rule"] = ValidationJson.DeepClone(r["rule"]),
                ["status"] = ValidationJson.DeepClone(r["status"]),
                ["title"] = ValidationJson.DeepClone(r["title"]),
            });
        }
        return new JsonObject
        {
            ["verdict"] = v,
            ["findings"] = new JsonArray
            {
                new JsonObject
                {
                    ["rule"] = "SD-001",
                    ["status"] = v,
                    ["mark"] = ValidationJson.DeepClone(report["mark"]),
                    ["schema"] = ValidationJson.DeepClone(report["schema"]),
                    ["not_pass"] = bad,
                    ["rounding"] = ValidationJson.DeepClone(report["rounding_rule_required"]),
                },
            },
        };
    }

    // ---------------------------------------------------------------------------------------------- release gate
    public static JsonObject ReleaseGate(JsonObject verdicts)
    {
        var blocking = new JsonObject();
        foreach (var k in VerdictKeys)
        {
            var val = ValidationJson.GetOptionalString(verdicts, k) ?? "NOT_TESTED";
            if (val != "PASS")
                blocking[k] = val;
        }
        return new JsonObject
        {
            ["gate"] = blocking.Count > 0 ? "RELEASE_BLOCKED" : "RELEASE_ALLOWED",
            ["blocking"] = blocking,
            ["note"] = "documentation release needs every verdict PASS; a text check alone never certifies a drawing",
        };
    }

    private static string Combine(params string[] vs)
    {
        foreach (var s in Ranks)
        {
            if (vs.Contains(s, StringComparer.Ordinal))
                return s;
        }
        return "PASS";
    }

    public static JsonObject Check(
        JsonObject data,
        JsonObject? profile = null,
        JsonObject? baseline = null,
        string? pdf = null,
        string? sheet = null,
        JsonArray? expectOther = null,
        WordsLinesInput? wordsLines = null,
        JsonArray? printRules = null,
        JsonObject? scheduleReport = null)
    {
        var md = ModelData(data, profile, baseline, expectOther);
        var an = Annotation(data, profile);
        var dt = DrawingText(data, profile, pdf, sheet, wordsLines);
        var dl = DrawingLayout(pdf, profile, printRules);
        var sd = ScheduleData(scheduleReport);

        var mdV = ValidationJson.RequireString(md["verdict"], "md.verdict");
        var anV = ValidationJson.RequireString(an["verdict"], "an.verdict");
        var dtV = ValidationJson.RequireString(dt["verdict"], "dt.verdict");
        var dlV = ValidationJson.RequireString(dl["verdict"], "dl.verdict");
        var sdV = ValidationJson.RequireString(sd["verdict"], "sd.verdict");

        var verdicts = new JsonObject
        {
            ["MODEL_DATA"] = mdV,
            ["ANNOTATION"] = anV,
            ["DRAWING"] = Combine(dtV, dlV),
            ["DRAWING_TEXT"] = dtV,
            ["DRAWING_LAYOUT"] = dlV,
            ["SCHEDULE_DATA"] = sdV,
        };
        var gate = ReleaseGate(verdicts);
        var gateStr = ValidationJson.RequireString(gate["gate"], "gate.gate");
        var anyFail = new[] { mdV, anV, Combine(dtV, dlV), dtV, dlV, sdV }.Contains("FAIL", StringComparer.Ordinal);
        var status = gateStr == "RELEASE_ALLOWED" ? "PASS" : (anyFail ? "FAIL" : "INCOMPLETE");

        var tagsOut = new JsonArray();
        foreach (var t in (data["tags"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            tagsOut.Add(new JsonObject
            {
                ["id"] = ValidationJson.DeepClone(t["id"]),
                ["family"] = ValidationJson.DeepClone(t["family"]),
                ["type"] = ValidationJson.DeepClone(t["type"]),
                ["text"] = ValidationJson.DeepClone(t["text"]),
            });
        }

        return new JsonObject
        {
            ["verdicts"] = verdicts,
            ["status"] = status,
            ["release"] = gate,
            ["model_data"] = md,
            ["annotation"] = an,
            ["drawing"] = dt,
            ["drawing_layout"] = dl,
            ["schedule_data"] = sd,
            ["tags"] = tagsOut,
        };
    }

    private static HashSet<long> ToInt64Set(JsonArray? arr)
    {
        var set = new HashSet<long>();
        if (arr is null) return set;
        foreach (var item in arr)
        {
            if (ValidationJson.TryGetInt64(item, out var v))
                set.Add(v);
        }
        return set;
    }

    private static JsonArray ToJsonArray(IEnumerable<JsonObject> items)
    {
        var arr = new JsonArray();
        foreach (var item in items) arr.Add(item);
        return arr;
    }

    private sealed class SequenceOrdinalComparer : IEqualityComparer<string[]>, IComparer<string[]>
    {
        public static readonly SequenceOrdinalComparer Instance = new();

        public bool Equals(string[]? x, string[]? y)
        {
            if (ReferenceEquals(x, y)) return true;
            if (x is null || y is null || x.Length != y.Length) return false;
            for (var i = 0; i < x.Length; i++)
            {
                if (!string.Equals(x[i], y[i], StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        public int GetHashCode(string[] obj)
        {
            var hc = new HashCode();
            foreach (var s in obj) hc.Add(s, StringComparer.Ordinal);
            return hc.ToHashCode();
        }

        public int Compare(string[]? x, string[]? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;
            var n = Math.Min(x.Length, y.Length);
            for (var i = 0; i < n; i++)
            {
                var c = string.CompareOrdinal(x[i], y[i]);
                if (c != 0) return c;
            }
            return x.Length.CompareTo(y.Length);
        }
    }
}
