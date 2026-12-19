using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using CadMcp.Host.Core;
using static CadMcp.RevitHost.RebarHelpers;

namespace CadMcp.RevitHost;

/// <summary>
/// Universal rebar assortment extension (27.11.2026, engineer's decision: own batch operation, not BIM2B): derive the
/// RebarBarTypes of a target class (e.g. А500С) for a list of diameters from source types of the same profile, in ONE
/// transaction, all-or-nothing. Template-neutral: names, class-code parameter, material, classification parameters and
/// the nominal linear mass per diameter come from the request (built from the profile and ГОСТ by the client).
///
/// Checks per item, before: source exists, its nominal = model diameter = the requested diameter, its class code equals
/// the declared source code, its material differs from the target material; no other bar type with the target class
/// code and this diameter (duplicate under another name); no duplicate diameters / names in the batch. After creation:
/// material, class code, diameters, linear mass (verify inherited or set, then compare to the requested ГОСТ value),
/// classification parameters exactly as requested, source type and source material digests unchanged.
/// Existing types with the requested name are verified the same way (on_existing = verify) and never modified.
/// dry_run = true runs everything in a transaction that is always rolled back and reports per item.
/// The source types and the template's original resources are never modified (digest postconditions).
/// </summary>
internal static class AssortmentOps
{
    public static readonly Dictionary<string, Func<OpContext, JsonNode>> Table = new(StringComparer.Ordinal)
    {
        ["model.extend_rebar_assortment"] = Extend,
    };

    private sealed record Item(double D, string Source, double? SourceCode, string NewName, double KgPerM, JsonObject? TypeParams);

    private static JsonNode Extend(OpContext ctx)
    {
        var doc = ctx.Doc;
        var targetClass = Json.Str(ctx.Args, "target_class", true)!;
        var code = Json.Obj(ctx.Args, "class_code", true);
        var codeParam = Json.Str(code, "param", true)!;
        var codeValue = Json.Dbl(code, "value", true)!.Value;
        var mat = Resolve.Material(doc, new JsonObject { ["name"] = Json.Str(ctx.Args, "material", true) });
        var lm = Json.Obj(ctx.Args, "linear_mass", true);
        var lmParam = Json.Str(lm, "param", true)!;
        var lmMode = Json.Str(lm, "mode", false) ?? "verify";
        if (lmMode != "verify" && lmMode != "set") throw new HostError(ErrorCodes.BadRequest, "linear_mass.mode must be verify | set.");
        var lmTol = Json.Dbl(lm, "tolerance_kg_m", false) ?? 0.0005;
        var onExisting = Json.Str(ctx.Args, "on_existing", false) ?? "verify";
        var dryRun = (bool?)ctx.Args["dry_run"] ?? false;
        var items = (ctx.Args["items"] as JsonArray ?? throw new HostError(ErrorCodes.BadRequest, "items required"))
            .Select(n => n!.AsObject())
            .Select(o => new Item(Json.Dbl(o, "diameter_mm", true)!.Value, Json.Str(o, "source", true)!, Json.Dbl(o, "source_class_code", false),
                                  Json.Str(o, "new_name", true)!, Json.Dbl(o, "kg_per_m", true)!.Value, o["type_params"] as JsonObject))
            .ToList();
        if (items.Count == 0) throw new HostError(ErrorCodes.BadRequest, "items is empty.");
        if (items.GroupBy(i => Math.Round(i.D, 3)).Any(g => g.Count() > 1) || items.GroupBy(i => i.NewName).Any(g => g.Count() > 1))
            throw new HostError(ErrorCodes.BadRequest, "Duplicate diameters or names inside the batch.");
        if (items.Any(i => !i.NewName.Contains(targetClass, StringComparison.Ordinal)))
            throw new HostError(ErrorCodes.BadRequest, $"Every new name must contain the target class '{targetClass}'.");

        var all = new FilteredElementCollector(doc).OfClass(typeof(RebarBarType)).Cast<RebarBarType>().ToList();
        double? Code(RebarBarType b) => b.GetParameters(codeParam) is { Count: 1 } ps && ps[0].HasValue
            ? ps[0].StorageType switch { StorageType.Double => ps[0].AsDouble(), StorageType.Integer => ps[0].AsInteger(), _ => null }
            : null;
        double Mm(double ft) => Units.ToMm(ft);

        // ---- preflight (no transaction): sources, duplicates, existing names
        var pre = new List<(Item It, RebarBarType? Src, RebarBarType? Existing, JsonArray Problems)>();
        foreach (var it in items)
        {
            var problems = new JsonArray();
            var src = all.FirstOrDefault(b => b.Name == it.Source);
            if (src == null) problems.Add($"source type '{it.Source}' not found");
            else
            {
                if (Math.Abs(Mm(src.BarNominalDiameter) - it.D) > 1e-6 || Math.Abs(Mm(src.BarModelDiameter) - it.D) > 1e-6)
                    problems.Add($"source '{it.Source}' diameters {Mm(src.BarNominalDiameter)}/{Mm(src.BarModelDiameter)} mm differ from {it.D} mm");
                if (it.SourceCode is { } sc && (Code(src) is not { } c0 || Math.Abs(c0 - sc) > 1e-6))
                    problems.Add($"source '{it.Source}' class code {Code(src)} differs from the declared {sc}");
                if (BarMaterial(doc, src)?.Id == mat.Id) problems.Add($"source '{it.Source}' already has the target material '{mat.Name}'");
            }
            var existing = all.FirstOrDefault(b => b.Name == it.NewName);
            var dupes = all.Where(b => b.Name != it.NewName && Code(b) is { } cc && Math.Abs(cc - codeValue) < 1e-6
                                       && Math.Abs(Mm(b.BarNominalDiameter) - it.D) < 1e-6).Select(b => b.Name).ToList();
            if (dupes.Count > 0) problems.Add($"duplicate: class code {codeValue} and Ø{it.D} already exist as {string.Join(", ", dupes)}");
            if (existing != null && onExisting != "verify") problems.Add($"type '{it.NewName}' already exists (on_existing = {onExisting})");
            pre.Add((it, src, existing, problems));
        }
        var preBad = pre.Where(p => p.Problems.Count > 0).ToList();
        if (preBad.Count > 0)
            throw new HostError(ErrorCodes.PostconditionFailed, $"{preBad.Count} of {items.Count} items failed the preflight; nothing was changed.",
                new JsonObject { ["items"] = new JsonArray(preBad.Select(p => (JsonNode)new JsonObject { ["diameter_mm"] = p.It.D, ["new_name"] = p.It.NewName, ["problems"] = p.Problems.DeepClone() }).ToArray()) });

        JsonObject Verify(RebarBarType t, Item it, RebarBarType? src, string? srcDigest, string? srcMatDigest)
        {
            var bad = new JsonArray();
            if (BarMaterial(doc, t)?.Id != mat.Id) bad.Add($"material '{BarMaterial(doc, t)?.Name}' instead of '{mat.Name}'");
            if (Code(t) is not { } c || Math.Abs(c - codeValue) > 1e-6) bad.Add($"class code {Code(t)} instead of {codeValue}");
            if (Math.Abs(Mm(t.BarNominalDiameter) - it.D) > 1e-6 || Math.Abs(Mm(t.BarModelDiameter) - it.D) > 1e-6)
                bad.Add($"diameters {Mm(t.BarNominalDiameter)}/{Mm(t.BarModelDiameter)} mm instead of {it.D}");
            double? kgm = null;
            var lp = t.GetParameters(lmParam);
            if (lp.Count != 1 || !lp[0].HasValue) bad.Add($"linear mass parameter '{lmParam}' missing or not unique");
            else
            {
                var raw = lp[0].AsDouble();
                kgm = lp[0].Definition.GetDataType() == SpecTypeId.MassPerUnitLength ? UnitUtils.ConvertFromInternalUnits(raw, UnitTypeId.KilogramsPerMeter) : raw;
                if (Math.Abs(kgm.Value - it.KgPerM) > lmTol) bad.Add($"linear mass {Math.Round(kgm.Value, 5)} kg/m instead of {it.KgPerM} (ГОСТ)");
            }
            var mism = Params.Mismatches(t, it.TypeParams);
            if (mism.Count > 0) bad.Add(new JsonObject { ["classification_mismatches"] = mism });
            if (src != null && srcDigest != null && Ownership.Digest(src) != srcDigest) bad.Add($"source '{src.Name}' changed");
            if (src != null && srcMatDigest != null && BarMaterial(doc, src) is { } sm && Ownership.Digest(sm) != srcMatDigest) bad.Add("source material changed");
            return new JsonObject
            {
                ["diameter_mm"] = it.D, ["name"] = t.Name, ["bar_type_id"] = t.Id.Value, ["material"] = BarMaterial(doc, t)?.Name,
                ["class_code"] = Code(t), ["linear_mass_kg_m"] = kgm is { } k ? Math.Round(k, 6) : null, ["ok"] = bad.Count == 0, ["problems"] = bad,
            };
        }

        JsonNode Body()
        {
            var results = new JsonArray();
            foreach (var (it, src, existing, _) in pre)
            {
                if (existing != null)
                {
                    var v = Verify(existing, it, null, null, null);
                    v["action"] = "existing_verified";
                    results.Add(v);
                    continue;
                }
                var srcDigest = Ownership.Digest(src!);
                var srcMat = BarMaterial(doc, src!);
                var srcMatDigest = srcMat == null ? null : Ownership.Digest(srcMat);
                var dup = src!.Duplicate(it.NewName) as RebarBarType ?? throw new HostError(ErrorCodes.RevitApiError, "Duplicate did not return a RebarBarType.");
                var mp = dup.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM) ?? throw new HostError(ErrorCodes.NotFound, "Bar type has no Material parameter.");
                if (mp.IsReadOnly || !mp.Set(mat.Id)) throw new HostError(ErrorCodes.RevitApiError, "Revit refused the bar type material.");
                var spec = it.TypeParams?.DeepClone().AsObject() ?? new JsonObject();
                spec[codeParam] = new JsonObject { ["value"] = codeValue, ["unit"] = "number" };
                if (lmMode == "set") spec[lmParam] = new JsonObject { ["value"] = it.KgPerM, ["unit"] = "kg/m" };
                Params.SetAll(dup, spec);
                doc.Regenerate();
                var r = Verify(dup, it, src, srcDigest, srcMatDigest);
                r["action"] = "created";
                r["source"] = src.Name;
                if ((bool?)r["ok"] == true) Ownership.Stamp(dup, ctx.RequestId, "rebar_bar_type");
                results.Add(r);
            }
            var failed = results.Count(r => (bool?)r!["ok"] != true);
            var summary = new JsonObject
            {
                ["target_class"] = targetClass, ["material"] = mat.Name, ["class_code"] = codeValue, ["dry_run"] = dryRun,
                ["created"] = results.Count(r => (string?)r!["action"] == "created"),
                ["existing_verified"] = results.Count(r => (string?)r!["action"] == "existing_verified"),
                ["failed"] = failed, ["items"] = results,
            };
            if (failed > 0 && !dryRun)
                throw new HostError(ErrorCodes.PostconditionFailed, $"{failed} of {results.Count} items failed the postconditions; the whole batch was rolled back.", summary);
            return summary;
        }

        return dryRun ? ctx.ProbeRolledBack("extend rebar assortment (dry run)", Body) : ctx.Tx("extend rebar assortment", Body);
    }
}
