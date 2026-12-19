using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CadMcp.Validation.Common;

namespace CadMcp.Validation.Vrs;

/// <summary>
/// Blocking template-neutral completeness check of a native ВРС against model rebar (VRS-C-000..VRS-C-009)
/// plus template assortment readiness (<see cref="CheckAssortment"/>).
/// Exact port of <c>core/cadmcp/validation/vrs_completeness.py</c>.
/// </summary>
public static class VrsCompletenessValidator
{
    public const string AcceptedRounding = "exact: no intermediate rounding, displayed values rounded only (engineering decision 27.11.2026)";

    private static readonly Regex ClassMaterialRe = new(
        @"(А\d{3}С?|Ап\d{3}|В500С|Вр-?I|Вр1)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(250));

    private static string ToCyrillic(string? s) =>
        (s ?? "").Replace('A', 'А').Replace('C', 'С').Replace('B', 'В');

    private static double RoundUp(double x, double? step) =>
        !step.HasValue || step.Value == 0.0 ? x : Math.Ceiling(x / step.Value - 1e-9) * step.Value;

    private static double RoundStep(double x, double? step) =>
        !step.HasValue || step.Value == 0.0
            ? x
            : ValidationJson.RoundEven(Math.Round(x / step.Value, 0, MidpointRounding.ToEven) * step.Value, 6);

    private static JsonObject MakeRule(string rid, string title, string status, JsonNode? expected, JsonNode? actual, string note = "") =>
        new()
        {
            ["rule"] = rid,
            ["title"] = title,
            ["status"] = status,
            ["expected"] = expected,
            ["actual"] = actual,
            ["note"] = note,
        };

    public static string? ClassFromCode(double? code, JsonObject scheme)
    {
        if (!code.HasValue)
            return null;
        var classCodes = ValidationJson.RequireObject(scheme["class_codes"], "vrs_scheme.class_codes");
        foreach (var (k, v) in classCodes)
        {
            if (double.TryParse(k, NumberStyles.Float, CultureInfo.InvariantCulture, out var kv) &&
                Math.Abs(kv - code.Value) < 1e-6)
            {
                return ValidationJson.NodeAsString(v);
            }
        }
        return null;
    }

    public static string? ClassFromMaterial(string? name)
    {
        var m = ClassMaterialRe.Match(ToCyrillic(name));
        return m.Success ? m.Groups[1].Value : null;
    }

    public static JsonArray BarsFromCollector(JsonObject snapshot, JsonObject scheme)
    {
        var data = snapshot["data"] as JsonObject ?? snapshot;
        var src = ValidationJson.RequireString(scheme["mark_source"], "vrs_scheme.mark_source");
        var posSrc = ValidationJson.GetOptionalString(scheme, "position_source") ?? "mark";
        var outArr = new JsonArray();

        foreach (var r in (data["rebar"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var named = r["named_params"] as JsonObject;
            var mark = src.StartsWith("param:", StringComparison.Ordinal)
                ? (named is not null && named.TryGetPropertyValue(src[6..], out var mv) ? mv : null)
                : (r.TryGetPropertyValue(src, out var mv2) ? mv2 : null);
            var pos = posSrc.StartsWith("param:", StringComparison.Ordinal)
                ? (named is not null && named.TryGetPropertyValue(posSrc[6..], out var pv) ? pv : null)
                : (r.TryGetPropertyValue(posSrc, out var pv2) ? pv2 : null);

            var classCode = ValidationJson.GetOptionalDouble(r, "type_class_code");
            var matName = ValidationJson.GetOptionalString(r["bar_material"] as JsonObject, "name");

            outArr.Add(new JsonObject
            {
                ["id"] = ValidationJson.DeepClone(r["id"]),
                ["bar_type"] = ValidationJson.DeepClone(r["bar_type"]),
                ["mark"] = ValidationJson.DeepClone(mark),
                ["position"] = ValidationJson.DeepClone(pos),
                ["class_by_code"] = ClassFromCode(classCode, scheme),
                ["class_code"] = ValidationJson.DeepClone(r["type_class_code"]),
                ["class_by_material"] = ClassFromMaterial(matName),
                ["material"] = matName,
                ["d"] = ValidationJson.DeepClone(r["nominal_diameter_mm"]),
                ["count"] = ValidationJson.DeepClone(r["quantity"]),
                ["length_mm"] = ValidationJson.DeepClone(r["bar_length_mm"]),
            });
        }

        return outArr;
    }

    private readonly record struct FieldSemantics(string Kind, string? Cls, double? D);

    private static (List<string> Visible, List<string> Hidden, Func<string, FieldSemantics?> Sem) ParseColumns(JsonObject vrs, JsonObject scheme)
    {
        var fields = ValidationJson.RequireArray(vrs["fields"], "vrs.fields").OfType<JsonObject>().ToList();
        var vis = fields.Where(f => ValidationJson.GetOptionalBool(f, "hidden") != true).Select(f => ValidationJson.RequireString(f["name"], "field.name")).ToList();
        var hidden = fields.Where(f => ValidationJson.GetOptionalBool(f, "hidden") == true).Select(f => ValidationJson.RequireString(f["name"], "field.name")).ToList();
        var lab = scheme["class_label_map"] as JsonObject;
        var cellRe = ValidationJson.CompileFullMatchRegex(ValidationJson.RequireString(scheme["cell_field_re"], "cell_field_re"));
        var totalRe = ValidationJson.CompileFullMatchRegex(ValidationJson.RequireString(scheme["class_total_field_re"], "class_total_field_re"));
        var grandName = ValidationJson.RequireString(scheme["grand_total_field"], "grand_total_field");

        FieldSemantics? Sem(string name)
        {
            var mc = cellRe.Match(name);
            if (mc.Success)
            {
                var rawCls = mc.Groups["cls"].Value;
                var cls = (lab is not null ? ValidationJson.GetOptionalString(lab, rawCls) : null) ?? rawCls;
                var d = double.Parse(mc.Groups["d"].Value, NumberStyles.Float, CultureInfo.InvariantCulture);
                return new FieldSemantics("cell", cls, d);
            }
            var mt = totalRe.Match(name);
            if (mt.Success)
            {
                var rawCls = mt.Groups["cls"].Value;
                var cls = (lab is not null ? ValidationJson.GetOptionalString(lab, rawCls) : null) ?? rawCls;
                return new FieldSemantics("class_total", cls, null);
            }
            if (string.Equals(name, grandName, StringComparison.Ordinal))
                return new FieldSemantics("grand", null, null);
            return null;
        }

        return (vis, hidden, Sem);
    }

    public static JsonObject Check(JsonArray bars, JsonObject? vrs, string mark, JsonObject scheme, string profileId = "")
    {
        var rules = new List<JsonObject>();
        var rounding = ValidationJson.RequireObject(scheme["rounding"], "vrs_scheme.rounding");
        var unitUp = ValidationJson.GetOptionalDouble(rounding, "unit_up");
        var posRound = ValidationJson.GetOptionalDouble(rounding, "position_round");
        var cellFrom = ValidationJson.GetOptionalString(rounding, "cell_from");
        var cellRound = ValidationJson.GetOptionalDouble(rounding, "cell_round");

        var barObjs = bars.OfType<JsonObject>().ToList();
        var mine = barObjs.Where(b => string.Equals(ValidationJson.GetOptionalString(b, "mark"), mark, StringComparison.Ordinal)).ToList();
        var unscoped = barObjs
            .Where(b => string.IsNullOrEmpty(ValidationJson.GetOptionalString(b, "mark")))
            .Select(b => new JsonObject { ["id"] = ValidationJson.DeepClone(b["id"]), ["bar_type"] = ValidationJson.DeepClone(b["bar_type"]) })
            .ToList();

        var unscopedSlice = new JsonArray();
        for (var i = 0; i < Math.Min(20, unscoped.Count); i++)
            unscopedSlice.Add(unscoped[i]);

        rules.Add(MakeRule(
            "VRS-C-000", "every rebar set of the model carries the construction mark used by the ВРС (inventory complete)",
            barObjs.Count > 0 && unscoped.Count == 0 ? "PASS" : "UNKNOWN",
            ValidationJson.DeepClone(scheme["mark_source"]),
            new JsonObject { ["rebar_sets"] = barObjs.Count, ["without_mark"] = unscopedSlice, ["without_mark_count"] = unscoped.Count },
            "a set without a mark may belong to this mark; an empty inventory cannot confirm anything"));

        var amb = new JsonArray();
        var noMass = new JsonArray();
        var expEx = new Dictionary<(string Cls, double D), double>();
        var expRule = new Dictionary<(string Cls, double D), double>();
        var sets = new JsonArray();

        foreach (var b in mine)
        {
            var cls = ValidationJson.GetOptionalString(b, "class_by_code");
            var byMat = ValidationJson.GetOptionalString(b, "class_by_material");
            if (cls is null || (!string.IsNullOrEmpty(byMat) && !string.Equals(byMat, cls, StringComparison.Ordinal)))
            {
                amb.Add(new JsonObject
                {
                    ["id"] = ValidationJson.DeepClone(b["id"]),
                    ["bar_type"] = ValidationJson.DeepClone(b["bar_type"]),
                    ["code"] = ValidationJson.DeepClone(b["class_code"]),
                    ["by_code"] = cls,
                    ["material"] = ValidationJson.DeepClone(b["material"]),
                    ["by_material"] = byMat,
                });
                continue;
            }

            var d = ValidationJson.GetOptionalDouble(b, "d");
            var kgm = d.HasValue ? Gost34028Reference.LinearMassKgPerM(d.Value) : null;
            if (!kgm.HasValue || !d.HasValue)
            {
                noMass.Add(new JsonObject { ["id"] = ValidationJson.DeepClone(b["id"]), ["d"] = ValidationJson.DeepClone(b["d"]) });
                continue;
            }

            var lengthMm = ValidationJson.RequireDouble(b["length_mm"], "bar.length_mm");
            var count = ValidationJson.RequireDouble(b["count"], "bar.count");
            var unitExact = lengthMm / 1000.0 * kgm.Value;
            var unitRule = RoundUp(unitExact, unitUp);
            var posRule = RoundStep(count * unitRule, posRound);
            var key = (cls, d.Value);
            expEx[key] = expEx.GetValueOrDefault(key) + count * unitExact;
            expRule[key] = expRule.GetValueOrDefault(key) + (cellFrom == "positions" ? posRule : count * unitRule);

            sets.Add(new JsonObject
            {
                ["id"] = ValidationJson.DeepClone(b["id"]),
                ["class"] = cls,
                ["d"] = ValidationJson.DeepClone(b["d"]),
                ["count"] = ValidationJson.DeepClone(b["count"]),
                ["length_mm"] = ValidationJson.DeepClone(b["length_mm"]),
                ["kg_exact"] = ValidationJson.RoundEven(count * unitExact, 4),
                ["unit_rule"] = ValidationJson.RoundEven(unitRule, 4),
            });
        }

        rules.Add(MakeRule(
            "VRS-C-009", "bar class unambiguous (type class code = material class) and diameter in ГОСТ 34028 Table 1",
            amb.Count == 0 && noMass.Count == 0 ? "PASS" : "UNKNOWN",
            "code and material agree",
            new JsonObject { ["ambiguous"] = amb, ["no_gost_mass"] = noMass },
            "a set that cannot be classified is not counted; the ВРС cannot be confirmed"));

        if (vrs is null)
        {
            rules.Add(MakeRule("VRS-C-001", "ВРС for the mark exists", mine.Count > 0 ? "FAIL" : "PASS", mark, "schedule not found"));
            return Finish(mark, profileId, scheme, rules, sets);
        }

        var (vis, hidden, sem) = ParseColumns(vrs, scheme);
        var rows = vrs["body_rows"] is JsonArray br ? br.OfType<JsonArray>().ToList() : new List<JsonArray>();
        if (rows.Count == 0 || rows.Any(r => r.Count != vis.Count))
        {
            var rowLengths = rows.Select(r => r.Count).Distinct().Order().Select(x => (JsonNode)JsonValue.Create(x)!).ToArray();
            rules.Add(MakeRule(
                "VRS-C-001", "ВРС columns map to visible fields", "UNKNOWN",
                vis.Count, new JsonObject { ["row_lengths"] = new JsonArray(rowLengths) }, "cannot map columns safely"));
            return Finish(mark, profileId, scheme, rules, sets);
        }

        var keyField = ValidationJson.RequireString(scheme["key_field"], "vrs_scheme.key_field");
        var keyIdx = vis.IndexOf(keyField);
        var dataRows = keyIdx >= 0
            ? rows.Where(r => string.Equals(ValidationJson.NodeAsString(r[keyIdx]), mark, StringComparison.Ordinal)).ToList()
            : new List<JsonArray>();

        var summaryKeys = new HashSet<string>(
            (scheme["summary_row_keys"] as JsonArray ?? new JsonArray()).Select(x => ValidationJson.NodeAsString(x) ?? ""),
            StringComparer.Ordinal);
        var headerKeys = new HashSet<string>(
            (scheme["header_key_texts"] as JsonArray ?? new JsonArray()).Select(x => ValidationJson.NodeAsString(x) ?? ""),
            StringComparer.Ordinal);

        var others = keyIdx >= 0
            ? rows.Select(r => ValidationJson.NodeAsString(r[keyIdx]) ?? "")
                .Where(v => v.Length > 0 && !string.Equals(v, mark, StringComparison.Ordinal) && !summaryKeys.Contains(v) && !headerKeys.Contains(v))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList()
            : new List<string>();

        if (dataRows.Count != 1)
        {
            rules.Add(MakeRule(
                "VRS-C-001", "exactly one ВРС data row for the mark", "FAIL",
                1, new JsonObject { ["rows"] = dataRows.Count, ["key_field_visible"] = keyIdx >= 0 }));
            return Finish(mark, profileId, scheme, rules, sets);
        }

        var row = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < vis.Count; i++)
            row[vis[i]] = ValidationJson.NodeAsString(dataRows[0][i]) ?? "";

        var cells = new Dictionary<FieldSemantics, List<string>>();
        var cellOrder = new List<FieldSemantics>();
        foreach (var name in vis)
        {
            var s = sem(name);
            if (s.HasValue)
            {
                if (!cells.TryGetValue(s.Value, out var list))
                {
                    list = new List<string>();
                    cells[s.Value] = list;
                    cellOrder.Add(s.Value);
                }
                list.Add(name);
            }
        }

        var grand = cellOrder.Where(s => s.Kind == "grand").SelectMany(s => cells[s]).ToList();
        var grandV = grand.Count == 1 ? ValidationJson.ParseNumber(row[grand[0]]) : null;
        var zeroRow = mine.Count > 0 && (!grandV.HasValue || grandV.Value == 0.0);
        rules.Add(MakeRule(
            "VRS-C-001", "exactly one ВРС data row for the mark, not zero while the mark has rebar",
            zeroRow ? "FAIL" : "PASS",
            new JsonObject { ["rows"] = 1, ["rebar_sets"] = mine.Count },
            new JsonObject { ["grand_total"] = grand.Count > 0 && row.TryGetValue(grand[0], out var gt) ? gt : null }));

        // VRS-C-002 / VRS-C-003
        var miss = new JsonArray();
        var hid = new JsonArray();
        var dbl = new JsonArray();
        var bad = new JsonArray();
        var ok = new JsonArray();

        var sortedExp = expEx.OrderBy(kv => kv.Key.Cls, StringComparer.Ordinal).ThenBy(kv => kv.Key.D).ToList();
        foreach (var ((cls, d), kg) in sortedExp)
        {
            var semKey = new FieldSemantics("cell", cls, d);
            var names = cells.TryGetValue(semKey, out var nl) ? nl : new List<string>();
            if (names.Count != 1)
            {
                var hn = hidden.Where(h => sem(h) == semKey).ToList();
                var entry = new JsonObject
                {
                    ["class"] = cls,
                    ["d"] = d,
                    ["kg_exact"] = ValidationJson.RoundEven(kg, 3),
                    ["visible"] = new JsonArray(names.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                    ["hidden"] = new JsonArray(hn.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                };
                if (names.Count > 1) dbl.Add(entry);
                else if (hn.Count > 0) hid.Add(entry);
                else miss.Add(entry);
                continue;
            }

            var got = ValidationJson.ParseNumber(row[names[0]]);
            var st = MatchCell(got, kg, expRule[(cls, d)], rounding);
            var cellEntry = new JsonObject
            {
                ["field"] = names[0],
                ["printed"] = row[names[0]],
                ["kg_exact"] = ValidationJson.RoundEven(kg, 3),
                ["kg_rule"] = ValidationJson.RoundEven(RoundStep(expRule[(cls, d)], cellRound), 3),
                ["match"] = st,
            };
            if (IsBad(st)) bad.Add(cellEntry);
            else ok.Add(cellEntry);
        }

        var expCols = expEx.Keys
            .Select(k => $"{k.Cls} Ø{ValidationJson.FormatGeneral(k.D)}")
            .OrderBy(x => x, StringComparer.Ordinal)
            .Select(x => (JsonNode)JsonValue.Create(x)!)
            .ToArray();
        rules.Add(MakeRule(
            "VRS-C-002", "every class x diameter of the model has exactly one visible ВРС column",
            miss.Count == 0 && hid.Count == 0 && dbl.Count == 0 ? "PASS" : "FAIL",
            new JsonArray(expCols),
            new JsonObject { ["absent_from_vrs"] = miss, ["hidden_non_empty"] = hid, ["doubled"] = dbl }));

        var allCells = new JsonArray();
        foreach (var c in ok) allCells.Add(c!.DeepClone());
        foreach (var c in bad) allCells.Add(c!.DeepClone());
        rules.Add(MakeRule(
            "VRS-C-003", "class x diameter cells = model x ГОСТ 34028 mass (exact or by the stated template rounding)",
            bad.Count == 0 && (ok.Count > 0 || expEx.Count == 0) ? "PASS" : "FAIL",
            ValidationJson.DeepClone(rounding["text"]),
            new JsonObject { ["cells"] = allCells, ["wrong"] = bad },
            "cells without a column are judged by VRS-C-002"));

        // VRS-C-004 class totals
        var clsEx = new Dictionary<string, double>(StringComparer.Ordinal);
        var clsRule = new Dictionary<string, double>(StringComparer.Ordinal);
        var clsInsertOrder = new List<string>();
        foreach (var ((c, d), v) in expEx)
        {
            if (!clsEx.ContainsKey(c)) clsInsertOrder.Add(c);
            clsEx[c] = clsEx.GetValueOrDefault(c) + v;
            clsRule[c] = clsRule.GetValueOrDefault(c) + expRule[(c, d)];
        }

        var totBad = new JsonArray();
        var totOk = new JsonArray();
        foreach (var c in clsEx.Keys.OrderBy(x => x, StringComparer.Ordinal))
        {
            var kg = clsEx[c];
            var names = cells.TryGetValue(new FieldSemantics("class_total", c, null), out var nl) ? nl : new List<string>();
            var got = names.Count == 1 ? ValidationJson.ParseNumber(row[names[0]]) : null;
            var st = !got.HasValue ? "MISSING" : MatchCell(got, kg, clsRule[c], rounding);
            var totEntry = new JsonObject
            {
                ["class"] = c,
                ["fields"] = new JsonArray(names.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                ["printed"] = names.Count > 0 ? row[names[0]] : null,
                ["kg_exact"] = ValidationJson.RoundEven(kg, 3),
                ["match"] = st,
            };
            if (IsBad(st)) totBad.Add(totEntry);
            else totOk.Add(totEntry);
        }

        var expClsObj = new JsonObject();
        foreach (var c in clsInsertOrder)
            expClsObj[c] = ValidationJson.RoundEven(clsEx[c], 3);
        var allTotals = new JsonArray();
        foreach (var t in totOk) allTotals.Add(t!.DeepClone());
        foreach (var t in totBad) allTotals.Add(t!.DeepClone());
        rules.Add(MakeRule(
            "VRS-C-004", "class totals = independent class mass",
            totBad.Count == 0 ? "PASS" : "FAIL",
            expClsObj, new JsonObject { ["totals"] = allTotals }));

        // VRS-C-005 grand total
        var allEx = expEx.Values.Sum();
        var allRule = expRule.Values.Sum();
        var gst = !grandV.HasValue ? "MISSING" : MatchCell(grandV, allEx, allRule, rounding);
        var shownCls = cellOrder.Where(s => s.Kind is "cell" or "class_total" && !string.IsNullOrEmpty(s.Cls)).Select(s => s.Cls!).ToHashSet(StringComparer.Ordinal);
        var leftOut = clsEx.Keys.Where(c => !shownCls.Contains(c)).OrderBy(x => x, StringComparer.Ordinal).ToList();

        rules.Add(MakeRule(
            "VRS-C-005", "grand total = independent mass of all rebar of the mark (no class silently left out)",
            !IsBad(gst) && leftOut.Count == 0 ? "PASS" : "FAIL",
            new JsonObject
            {
                ["kg_exact"] = ValidationJson.RoundEven(allEx, 3),
                ["kg_rule"] = ValidationJson.RoundEven(RoundStep(allRule, cellRound), 3),
            },
            new JsonObject
            {
                ["printed"] = grand.Count > 0 && row.TryGetValue(grand[0], out var gp) ? gp : null,
                ["match"] = gst,
                ["classes_without_columns"] = new JsonArray(leftOut.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                ["kg_left_out_exact"] = ValidationJson.RoundEven(leftOut.Sum(c => clsEx[c]), 3),
            }));

        // VRS-C-006 foreign non-zero cells
        var foreign = new JsonObject();
        foreach (var s in cellOrder)
        {
            if (s.Kind == "cell" && !expEx.ContainsKey((s.Cls!, s.D!.Value)))
            {
                foreach (var n in cells[s])
                    if ((ValidationJson.ParseNumber(row[n]) ?? 0.0) != 0.0)
                        foreign[n] = row[n];
            }
        }
        foreach (var s in cellOrder)
        {
            if (s.Kind == "class_total" && !clsEx.ContainsKey(s.Cls!))
            {
                foreach (var n in cells[s])
                    if ((ValidationJson.ParseNumber(row[n]) ?? 0.0) != 0.0)
                        foreign[n] = row[n];
            }
        }
        rules.Add(MakeRule("VRS-C-006", "no non-zero cell without model rebar of that class/diameter", foreign.Count == 0 ? "PASS" : "FAIL", new JsonObject(), foreign));

        rules.Add(MakeRule(
            "VRS-C-007", "no other construction marks in a ВРС scoped to one mark",
            others.Count == 0 ? "PASS" : "FAIL",
            new JsonArray(mark),
            new JsonArray(others.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray())));

        var layoutFields = new HashSet<string>(
            (scheme["layout_fields"] as JsonArray ?? new JsonArray()).Select(x => ValidationJson.NodeAsString(x) ?? ""),
            StringComparer.Ordinal);
        var junk = new JsonObject();
        foreach (var n in vis)
        {
            if (!sem(n).HasValue && !layoutFields.Contains(n) && !string.Equals(n, keyField, StringComparison.Ordinal))
                junk[n] = row[n];
        }
        rules.Add(MakeRule(
            "VRS-C-008", "no visible field outside the scheme (service columns must not print)",
            junk.Count == 0 ? "PASS" : "FAIL",
            new JsonArray(layoutFields.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
            junk));

        return Finish(mark, profileId, scheme, rules, sets);
    }

    private static string MatchCell(double? got, double exact, double ruleV, JsonObject rounding)
    {
        if (!got.HasValue)
            return "FAIL";
        var p = ValidationJson.GetOptionalDouble(rounding, "print") ?? 0.01;
        if (Math.Abs(got.Value - exact) <= p / 2.0 + 1e-9)
            return "EXACT";
        var rv = RoundStep(ruleV, ValidationJson.GetOptionalDouble(rounding, "cell_round"));
        if (Math.Abs(got.Value - rv) <= 1e-6 || Math.Abs(got.Value - RoundStep(rv, p)) <= 1e-6)
            return ValidationJson.GetOptionalBool(rounding, "accepted") == true ? "RULE" : "RULE_NOT_ACCEPTED";
        return "FAIL";
    }

    private static bool IsBad(string st) => st is "FAIL" or "MISSING" or "RULE_NOT_ACCEPTED";

    public static JsonObject CheckAssortment(JsonObject vrs, JsonObject scheme, JsonObject? required = null)
    {
        var req = required ?? scheme["required_assortment"] as JsonObject ?? new JsonObject();
        var (_, _, sem) = ParseColumns(vrs, scheme);
        var have = new HashSet<FieldSemantics>();
        foreach (var f in ValidationJson.RequireArray(vrs["fields"], "vrs.fields").OfType<JsonObject>())
        {
            var s = sem(ValidationJson.RequireString(f["name"], "field.name"));
            if (s.HasValue)
                have.Add(s.Value);
        }

        var missing = new JsonObject();
        var reqCounts = new JsonObject();
        var noTotal = new List<string>();

        foreach (var (c, dsNode) in req)
        {
            var ds = ValidationJson.RequireArray(dsNode, $"required_assortment.{c}")
                .Select(x => ValidationJson.RequireDouble(x, "d"))
                .ToList();
            reqCounts[c] = ds.Count;
            var missForCls = ds.Where(d => !have.Contains(new FieldSemantics("cell", c, d))).ToList();
            if (missForCls.Count > 0)
                missing[c] = new JsonArray(missForCls.Select(d => (JsonNode)JsonValue.Create(d)!).ToArray());
            if (!have.Contains(new FieldSemantics("class_total", c, null)))
                noTotal.Add(c);
        }

        noTotal.Sort(StringComparer.Ordinal);
        var hasGrand = have.Any(s => s.Kind == "grand");
        var ok = missing.Count == 0 && noTotal.Count == 0 && hasGrand;

        return new JsonObject
        {
            ["schema"] = "cadmcp-vrs-assortment-v1",
            ["status"] = ok ? "PASS" : "FAIL",
            ["required"] = reqCounts,
            ["missing_columns"] = missing,
            ["missing_class_totals"] = new JsonArray(noTotal.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
            ["has_grand_total"] = hasGrand,
        };
    }

    private static JsonObject Finish(string mark, string profileId, JsonObject scheme, List<JsonObject> rules, JsonArray sets)
    {
        var pass = rules.Count(r => ValidationJson.GetOptionalString(r, "status") == "PASS");
        var fail = rules.Count(r => ValidationJson.GetOptionalString(r, "status") == "FAIL");
        var unknown = rules.Count(r => ValidationJson.GetOptionalString(r, "status") == "UNKNOWN");
        var ready = fail == 0 && unknown == 0 && rules.Any(r => ValidationJson.GetOptionalString(r, "rule") == "VRS-C-005");

        var rulesArr = new JsonArray();
        foreach (var r in rules)
            rulesArr.Add(r);

        var rounding = ValidationJson.RequireObject(scheme["rounding"], "vrs_scheme.rounding");
        return new JsonObject
        {
            ["schema"] = "cadmcp-vrs-completeness-v1",
            ["mark"] = mark,
            ["profile_id"] = profileId,
            ["standard"] = Gost34028Reference.Edition,
            ["rounding"] = ValidationJson.DeepClone(rounding["text"]),
            ["rounding_accepted"] = ValidationJson.GetOptionalBool(rounding, "accepted") == true,
            ["rounding_rule_required"] = AcceptedRounding,
            ["counts"] = new JsonObject { ["PASS"] = pass, ["FAIL"] = fail, ["UNKNOWN"] = unknown },
            ["vrs_ready"] = ready,
            ["status"] = ready ? "PASS" : (fail > 0 ? "FAIL" : "UNKNOWN"),
            ["release_status"] = "DRAFT_NOT_FOR_ISSUE",
            ["bar_sets"] = sets,
            ["rules"] = rulesArr,
        };
    }
}
