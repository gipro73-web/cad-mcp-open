using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using CadMcp.Host.Core;

namespace CadMcp.RevitHost;

/// <summary>
/// KR-06 / tag parameters — operations (see TagParamMap.cs, TagParamCompute.cs and TagParamUpdater.cs for the associativity and provenance model):
///  - model.bind_tag_parameters : bind shared parameters BY GUID to Structural Rebar (an existing binding gets the rebar
///    category added; kind, group and the other categories kept; never a second binding); a GUID absent from the
///    document or read by no loaded tag family is skipped; name clashes refused; data types checked. Records for each
///    entry what the host did to the binding (bound_new / category_added with the original categories / already_bound),
///    so that a later profile can RETIRE it (retire_missing). Fills values, clears values without a native counterpart,
///    then compares again (control, with remaining_discrepancies).
///  - model.sync_tag_parameters : recompute; a value that cannot be cleared (no HideWhenNoValue on the shared parameter)
///    is removed by re-binding a binding the host created and refilled — only when no value the host must keep would be
///    destroyed; manual overrides, manual edits and values of unknown provenance are kept unless reset_overrides;
///    failed writes, impossible clears, missing and read-only parameters are reported; ends with a control comparison.
///  - params.tag_status         : read-only comparison, layout flags, bindings, overrides, updater state, host gate.
///  - test.tag_param_updater    : test build and test session only (TestHooks/TestHookOps.cs) — suspend/resume the updater.
/// STABILIZATION-01 S1 (AUD-001/002/007/008/010/032): every Insert / ReInsert / Remove result is checked and the binding
/// is re-read afterwards (kind, categories, group) together with the values of the GUID on every other bound category;
/// any difference throws and the whole operation is rolled back. Re-binding and retirement start from the binding as it
/// is NOW (categories the engineer added later are kept), never from a recorded list. Retirement and re-binding refuse
/// — changing nothing — when manual overrides, manual edits or values of unknown provenance exist on the elements the
/// host manages (rebar in scope, bar types for a type binding), and report the blocking elements.
/// </summary>
internal static class TagParamOps
{
    public static readonly Dictionary<string, Func<OpContext, JsonNode>> Table = new(StringComparer.Ordinal)
    {
        ["model.bind_tag_parameters"] = Bind,
        ["model.sync_tag_parameters"] = Sync,
        ["params.tag_status"] = Status,
    };

    /// <summary>Action = what this call does to the binding; Recorded = what the map keeps for a later retirement
    /// (an entry the host bound earlier keeps its recorded action and original categories).</summary>
    private sealed record Plan(Guid Guid, string Name, string Source, Guid? SourceGuid, string Kind, string Action, string Recorded,
                               SharedParameterElement Spe, Definition? ExistingDef, ElementBinding? ExistingBinding, List<long> OriginalCategories);

    private static string BaseSpec(ForgeTypeId t)
    {
        var id = t?.TypeId ?? "";
        var dash = id.LastIndexOf('-');
        return dash > 0 ? id[..dash] : id;
    }

    private static readonly HashSet<string> LengthSpecs = new(StringComparer.Ordinal)
    {
        "autodesk.spec.aec:length", "autodesk.spec.aec.structural:reinforcementLength", "autodesk.spec.aec.structural:barDiameter",
        "autodesk.spec.aec.structural:reinforcementSpacing",
    };
    private static readonly HashSet<string> CountSpecs = new(StringComparer.Ordinal) { "autodesk.spec.aec:number", "autodesk.spec:spec.int64" };

    private static bool Compatible(string source, ForgeTypeId spec) =>
        source == "bar_quantity" ? CountSpecs.Contains(BaseSpec(spec)) : LengthSpecs.Contains(BaseSpec(spec));

    internal static Dictionary<Guid, (Definition Def, ElementBinding Binding)> BindingsByGuid(Document doc, out Dictionary<string, int> names)
    {
        var d = new Dictionary<Guid, (Definition, ElementBinding)>();
        names = new Dictionary<string, int>(StringComparer.Ordinal);
        var it = doc.ParameterBindings.ForwardIterator();
        while (it.MoveNext())
        {
            var def = it.Key;
            if (def == null) continue;
            names[def.Name] = names.TryGetValue(def.Name, out var c) ? c + 1 : 1;
            if (def is InternalDefinition idf && doc.GetElement(idf.Id) is SharedParameterElement spe && it.Current is ElementBinding b)
                d[spe.GuidValue] = (def, b);
        }
        return d;
    }

    private static List<long> CategoryIds(ElementBinding b)
    {
        var l = new List<long>();
        foreach (Category x in b.Categories) l.Add(x.Id.Value);
        return l;
    }

    private static bool HasCategory(ElementBinding b, Category c) => CategoryIds(b).Contains(c.Id.Value);

    private static CategorySet Set(Document doc, IEnumerable<long> ids, Category? plus = null)
    {
        var cs = new CategorySet();
        foreach (var id in ids) if (Category.GetCategory(doc, new ElementId(id)) is { } c) cs.Insert(c);
        if (plus != null) cs.Insert(plus);
        return cs;
    }

    private static ElementBinding Make(bool type, CategorySet cs) => type ? new TypeBinding(cs) : new InstanceBinding(cs);

    private static Category RebarCat(Document doc) =>
        Category.GetCategory(doc, BuiltInCategory.OST_Rebar) ?? throw new HostError(ErrorCodes.NotFound, "Structural Rebar category not found.");

    private sealed record BindingState(bool Exists, string? Kind, HashSet<long> Categories, ForgeTypeId? Group);

    private static BindingState StateOf(Document doc, Guid g)
    {
        if (!BindingsByGuid(doc, out _).TryGetValue(g, out var x)) return new BindingState(false, null, new HashSet<long>(), null);
        return new BindingState(true, x.Binding is TypeBinding ? "type" : "instance", CategoryIds(x.Binding).ToHashSet(), x.Def.GetGroupTypeId());
    }

    private static void ReInsertChecked(Document doc, Definition def, ElementBinding nb, ForgeTypeId? group, string what)
    {
        bool ok;
        try { ok = group != null ? doc.ParameterBindings.ReInsert(def, nb, group) : doc.ParameterBindings.ReInsert(def, nb); }
        catch (Exception ex) { throw new HostError(ErrorCodes.RevitApiError, $"Revit refused to {what}: {ex.GetType().Name}: {ex.Message}"); }
        if (!ok) throw new HostError(ErrorCodes.RevitApiError, $"Revit refused to {what} (ReInsert returned false); everything was rolled back.");
    }

    private static void RemoveChecked(Document doc, Definition def, string what)
    {
        bool ok;
        try { ok = doc.ParameterBindings.Remove(def); }
        catch (Exception ex) { throw new HostError(ErrorCodes.RevitApiError, $"Revit refused to {what}: {ex.GetType().Name}: {ex.Message}"); }
        if (!ok) throw new HostError(ErrorCodes.RevitApiError, $"Revit refused to {what} (Remove returned false); everything was rolled back.");
    }

    /// <summary>Values of a GUID on every element (instances and types) of the given categories — the values a binding
    /// change must leave exactly as they are.</summary>
    private sealed record Kept(HashSet<long> Categories, Dictionary<long, TagValue> Values);

    private static Kept ValuesOn(Document doc, Guid g, IEnumerable<long> categoryIds)
    {
        var cats = categoryIds.ToHashSet();
        var d = new Dictionary<long, TagValue>();
        if (cats.Count > 0)
            foreach (var e in new FilteredElementCollector(doc).WherePasses(new ElementMulticategoryFilter(cats.Select(c => new ElementId(c)).ToList())))
                if (e.get_Parameter(g) is { } p && TagParamCompute.Current(p) is { HasValue: true } v) d[e.Id.Value] = v;
        return new Kept(cats, d);
    }

    /// <summary>Re-read the binding and the kept values independently; any difference throws (operation rolled back).</summary>
    private static void VerifyBinding(Document doc, string name, Guid g, string kind, IEnumerable<long> categories, ForgeTypeId? group, Kept? kept)
    {
        var s = StateOf(doc, g);
        var problems = new JsonArray();
        var want = categories.ToHashSet();
        if (!s.Exists) problems.Add("binding missing");
        else
        {
            if (s.Kind != kind) problems.Add($"kind {s.Kind} instead of {kind}");
            if (!s.Categories.SetEquals(want))
                problems.Add(new JsonObject
                {
                    ["categories_missing"] = new JsonArray(want.Except(s.Categories).Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()),
                    ["categories_unexpected"] = new JsonArray(s.Categories.Except(want).Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()),
                });
            if (group != null && s.Group?.TypeId != group.TypeId) problems.Add($"group {s.Group?.TypeId} instead of {group.TypeId}");
        }
        if (kept != null)
        {
            var now = ValuesOn(doc, g, kept.Categories).Values;
            var changed = kept.Values.Where(kv => !now.TryGetValue(kv.Key, out var v) || !v.Same(kv.Value)).Select(kv => kv.Key).ToList();
            if (changed.Count > 0)
                problems.Add(new JsonObject
                {
                    ["values_changed_on_other_categories"] = changed.Count,
                    ["elements"] = new JsonArray(changed.Take(50).Select(i => (JsonNode)JsonValue.Create(i)!).ToArray()),
                    ["elements_truncated"] = changed.Count > 50,
                });
        }
        if (problems.Count > 0)
            throw new HostError(ErrorCodes.PostconditionFailed,
                $"Binding of {name} is not as required after the change; everything was rolled back.", new JsonObject { ["problems"] = problems });
    }

    /// <summary>Bind the document's own shared parameter definition; if Revit does not accept an internal definition,
    /// an external definition with the SAME GUID, name and data type is created in a temporary shared parameter file
    /// (the user's shared parameter file setting is restored at once; the temporary file is deleted).</summary>
    private static string InsertBinding(Document doc, SharedParameterElement spe, ElementBinding nb, ForgeTypeId group)
    {
        var def = spe.GetDefinition();
        try
        {
            if (doc.ParameterBindings.Insert(def, nb, group)) return "internal_definition";
        }
        catch (Exception) { /* fall through to the external definition with the same GUID */ }
        var app = doc.Application;
        var old = app.SharedParametersFilename;
        var tmp = Path.Combine(Path.GetTempPath(), $"cadmcp_sp_{Guid.NewGuid():N}.txt");
        File.WriteAllText(tmp, "");
        try
        {
            app.SharedParametersFilename = tmp;
            var file = app.OpenSharedParameterFile() ?? throw new HostError(ErrorCodes.RevitApiError, "Temporary shared parameter file could not be opened.");
            var grp = file.Groups.Create("CadMcp");
            var ext = grp.Definitions.Create(new ExternalDefinitionCreationOptions(def.Name, def.GetDataType()) { GUID = spe.GuidValue });
            if (!doc.ParameterBindings.Insert(ext, nb, group))
                throw new HostError(ErrorCodes.RevitApiError, $"Revit refused the binding of {def.Name}.");
            return "external_definition_same_guid";
        }
        finally
        {
            app.SharedParametersFilename = old ?? "";
            try { File.Delete(tmp); } catch { }
        }
    }

    private sealed record Blocker(long Element, string Reason);

    /// <summary>Values on the elements the host manages for this GUID that a destructive change would lose: recorded
    /// overrides, manual edits (differ from the ledger), values without a host record; with
    /// <paramref name="outsideScope"/> also values on rebar outside the scope (the engineer's own). With
    /// <paramref name="refill"/> (a re-binding refills every empty value) also the engineer's manual CLEARS (policy A,
    /// POST-STAB-FIX-01 REAUD-004): an empty value with a recorded override, or with a host write in the ledger — the
    /// refill would overwrite the clear (or keep the override and fail its own postcondition).</summary>
    private static List<Blocker> Blockers(Document doc, TagParamMapModel map, Guid g, bool typeBinding, bool outsideScope, bool refill = false)
    {
        var res = new List<Blocker>();
        var managed = typeBinding ? new FilteredElementCollector(doc).OfClass(typeof(RebarBarType)).ToElements()
                                  : new FilteredElementCollector(doc).OfClass(typeof(Rebar)).ToElements();
        foreach (var el in managed)
        {
            if (el.get_Parameter(g) is not { } p) continue;
            var cur = TagParamCompute.Current(p);
            if (!cur.HasValue)
            {
                if (!refill || (el is Rebar && !TagParamCompute.InScope(el, map.Scope))) continue;
                var eid = el.Id.Value;
                if (map.IsOverride(eid, g)) res.Add(new Blocker(eid, "manual_override"));
                else if (TagValuePolicy.IsManualClear(cur, map.Ledger.Get(g, eid))) res.Add(new Blocker(eid, "manual_clear"));
                continue;
            }
            var id = el.Id.Value;
            if (el is Rebar && !TagParamCompute.InScope(el, map.Scope))
            {
                if (outsideScope) res.Add(new Blocker(id, "outside_scope"));
                continue;
            }
            if (map.IsOverride(id, g)) res.Add(new Blocker(id, "manual_override"));
            else if (map.Ledger.Get(g, id) is not { } last) res.Add(new Blocker(id, "unknown_provenance"));
            else if (!cur.Same(last)) res.Add(new Blocker(id, "manual_edit"));
        }
        return res;
    }

    private static JsonObject BlockersJson(List<Blocker> b) => new()
    {
        ["count"] = b.Count,
        ["by_reason"] = new JsonObject(b.GroupBy(x => x.Reason).Select(gr => KeyValuePair.Create(gr.Key, (JsonNode?)JsonValue.Create(gr.Count())))),
        ["elements"] = new JsonArray(b.Take(50).Select(x => (JsonNode)new JsonObject { ["element_id"] = x.Element, ["reason"] = x.Reason }).ToArray()),
        ["elements_truncated"] = b.Count > 50,
    };

    /// <summary>Values on rebar the host did not write (outside the scope): re-binding would destroy them.</summary>
    private static int ValuesOutsideScope(Document doc, TagParamMapModel map, Guid g) =>
        new FilteredElementCollector(doc).OfClass(typeof(Rebar)).Cast<Rebar>()
            .Count(r => !TagParamCompute.InScope(r, map.Scope) && r.get_Parameter(g) is { } p && TagParamCompute.Current(p).HasValue);

    private static JsonNode Bind(OpContext ctx)
    {
        var doc = ctx.Doc;
        var arr = ctx.Args["params"] as JsonArray ?? throw new HostError(ErrorCodes.BadRequest, "params (array) is required.");
        var scope = Json.Str(ctx.Args, "rebar_scope", false) ?? "owned";
        if (scope is not ("owned" or "all")) throw new HostError(ErrorCodes.BadRequest, "rebar_scope must be owned | all.");
        var dryRun = (bool?)ctx.Args["dry_run"] ?? false;
        var retireMissing = (bool?)ctx.Args["retire_missing"] ?? false;
        var profile = Json.Str(ctx.Args, "profile", false) ?? "";
        var rebarCat = RebarCat(doc);
        var old = TagParamMap.Read(doc);
        var bound = BindingsByGuid(doc, out var bindingNames);
        var shared = new FilteredElementCollector(doc).OfClass(typeof(SharedParameterElement)).Cast<SharedParameterElement>().ToList();
        var projectParamNames = new FilteredElementCollector(doc).OfClass(typeof(ParameterElement)).Cast<ParameterElement>()
            .Where(p => p is not SharedParameterElement).Select(p => p.GetDefinition()?.Name).Where(n => n != null).ToHashSet(StringComparer.Ordinal);
        var familyNames = new FilteredElementCollector(doc).OfClass(typeof(Family)).Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        var plans = new List<Plan>();
        var report = new JsonArray();
        var seen = new HashSet<Guid>();
        foreach (var n in arr)
        {
            var p = n as JsonObject ?? throw new HostError(ErrorCodes.BadRequest, "Each params entry must be an object.");
            if (!Guid.TryParse(Json.Str(p, "guid", true), out var guid)) throw new HostError(ErrorCodes.BadRequest, "guid must be a GUID.");
            var name = Json.Str(p, "name", true)!;
            var pref = Json.Str(p, "binding", true)!;
            var source = Json.Str(p, "source", true)!;
            Guid? sourceGuid = Guid.TryParse(Json.Str(p, "source_guid", false), out var sg) ? sg : null;
            if (pref is not ("type" or "instance")) throw new HostError(ErrorCodes.BadRequest, $"{name}: binding must be type | instance.");
            if (!TagParamMap.Sources.Contains(source)) throw new HostError(ErrorCodes.BadRequest, $"{name}: source must be one of {string.Join(", ", TagParamMap.Sources)}.");
            if (pref == "type" && !TagParamMap.TypeSources.Contains(source))
                throw new HostError(ErrorCodes.BadRequest, $"{name}: a type binding needs a bar-type source ({string.Join(", ", TagParamMap.TypeSources)}).");
            if (source == "shape_param" && sourceGuid == null) throw new HostError(ErrorCodes.BadRequest, $"{name}: shape_param needs source_guid.");
            if (!seen.Add(guid)) throw new HostError(ErrorCodes.BadRequest, $"GUID {guid} is listed twice.");
            var usedBy = (p["used_by"] as JsonArray)?.Select(x => (string?)x).Where(x => !string.IsNullOrEmpty(x)).ToList() ?? new List<string?>();
            if (usedBy.Count > 0 && !usedBy.Any(f => familyNames.Contains(f!)))
            {
                report.Add(new JsonObject { ["guid"] = guid.ToString(), ["name"] = name, ["action"] = "no_tag_family_in_document",
                    ["note"] = "none of the tag families that read it is loaded; not bound (derived parameters only where needed)" });
                continue;
            }
            var spe = SharedParameterElement.Lookup(doc, guid);
            if (spe == null)
            {
                report.Add(new JsonObject { ["guid"] = guid.ToString(), ["name"] = name, ["action"] = "absent_in_document",
                    ["note"] = "no family or schedule of this document uses the GUID; nothing added to the parameter system" });
                continue;
            }
            var def = spe.GetDefinition();
            if (def.Name != name)
                throw new HostError(ErrorCodes.IdNameMismatch, $"GUID {guid} is named '{def.Name}' in this document, not '{name}'.");
            var clash = shared.Where(s => s.Name == name && s.GuidValue != guid).Select(s => s.GuidValue.ToString()).ToList();
            if (clash.Count > 0 || projectParamNames.Contains(name))
                throw new HostError(ErrorCodes.Ambiguous, $"Parameter name '{name}' is also used by another parameter in this document; refusing to bind.",
                    new JsonObject { ["other_guids"] = new JsonArray(clash.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()) });
            var spec = def.GetDataType();
            if (!Compatible(source, spec))
                throw new HostError(ErrorCodes.UnitMismatch, $"{name}: data type '{spec.TypeId}' does not fit source '{source}'.");
            var prior = old?.Entries.FirstOrDefault(e => e.Guid == guid);
            var priorHost = prior is { Action: "bound_new" or "category_added" };
            Plan plan;
            if (bound.TryGetValue(guid, out var ex))
            {
                var kind = ex.Binding is TypeBinding ? "type" : "instance";
                if (kind == "type" && !TagParamMap.TypeSources.Contains(source))
                    throw new HostError(ErrorCodes.BadRequest, $"{name} is bound as a TYPE parameter in this document; source '{source}' is per bar set.");
                var has = HasCategory(ex.Binding, rebarCat);
                var action = has ? "already_bound" : "category_added";
                var recorded = priorHost ? prior!.Action : action;
                var orig = priorHost ? prior!.OriginalCategories : (has ? new List<long>() : CategoryIds(ex.Binding));
                plan = new Plan(guid, name, source, sourceGuid, kind, action, recorded, spe, ex.Def, ex.Binding, orig);
            }
            else plan = new Plan(guid, name, source, sourceGuid, pref, "bound_new", "bound_new", spe, null, null, new List<long>());
            plans.Add(plan);
            report.Add(PlanJson(plan));
        }
        // entries of the stored map that this profile no longer binds (absent, or no tag family reads them any more)
        var retire = retireMissing && old != null ? old.Entries.Where(e => plans.All(p => p.Guid != e.Guid)).ToList() : new List<TagParamEntry>();
        if (dryRun || (plans.Count == 0 && retire.Count == 0))
            return new JsonObject
            {
                ["dry_run"] = dryRun, ["params"] = report, ["scope"] = scope, ["would_retire"] = Names(retire),
                ["binding_names_before"] = Dup(bindingNames), ["note"] = plans.Count == 0 ? "nothing to bind: no map written" : null,
            };

        // the host-write context (AUD-011) is held by ctx.Tx through the commit, where the updater runs
        var errorsBefore = TagParamUpdater.ErrorsTotal(doc);
        var res = ctx.Tx("bind tag parameters", () =>
        {
            foreach (var e in new FilteredElementCollector(doc).OfClass(typeof(Rebar))) ctx.AllowNonOwnedChange(e);
            foreach (var e in new FilteredElementCollector(doc).OfClass(typeof(RebarBarType))) ctx.AllowNonOwnedChange(e);
            var paths = new JsonObject();
            foreach (var pl in plans.Where(x => x.Action != "already_bound"))
            {
                if (pl.Action == "category_added")
                {
                    // AUD-008: the binding as it is NOW plus Structural Rebar; kind, group and every value on the other
                    // categories kept (checked after the change)
                    var before = StateOf(doc, pl.Guid);
                    var kept = ValuesOn(doc, pl.Guid, before.Categories);
                    ReInsertChecked(doc, pl.ExistingDef!, Make(before.Kind == "type", Set(doc, before.Categories, rebarCat)), before.Group,
                        $"add Structural Rebar to the binding of {pl.Name}");
                    doc.Regenerate();
                    VerifyBinding(doc, pl.Name, pl.Guid, before.Kind!, before.Categories.Append(rebarCat.Id.Value), before.Group, kept);
                    paths[pl.Name] = "reinsert";
                }
                else
                {
                    paths[pl.Name] = InsertBinding(doc, pl.Spe, Make(pl.Kind == "type", Set(doc, Array.Empty<long>(), rebarCat)), GroupTypeId.Data);
                    doc.Regenerate();
                    VerifyBinding(doc, pl.Name, pl.Guid, pl.Kind, new[] { rebarCat.Id.Value }, null, null);
                }
            }
            var map = old ?? new TagParamMapModel();
            // a binding created now for a GUID the map already knew (the engineer removed it): its values went with the old
            // binding, so the ledger and the overrides of that GUID describe nothing any more (S1 live checkpoint)
            var recreated = plans.Where(p => p.Action == "bound_new" && old?.Entries.Any(e => e.Guid == p.Guid) == true).ToList();
            var overridesDropped = 0;
            foreach (var pl in recreated)
            {
                map.Ledger.Forget(pl.Guid);
                overridesDropped += map.RemoveOverrides(o => o.Guid == pl.Guid);
            }
            var retired = new JsonArray();
            var done = new HashSet<Guid>();
            foreach (var e in retire)
            {
                var r = Retire(doc, map, e, rebarCat);
                retired.Add(r);
                if ((bool?)r["complete"] == true) done.Add(e.Guid);
            }
            // a refused retirement keeps its entry, its overrides and its values (AUD-002): nothing changed for it
            map.Entries.RemoveAll(e => done.Contains(e.Guid) || plans.Any(p => p.Guid == e.Guid));
            foreach (var g in done) { map.Ledger.Forget(g); map.RemoveOverrides(o => o.Guid == g); }
            map.Entries.AddRange(plans.Select(p => new TagParamEntry(p.Guid, p.Name, p.Kind, p.Source, p.SourceGuid, p.Recorded, p.OriginalCategories)));
            map.Scope = scope;
            var fromProfile = map.Profile;
            map.Profile = profile;
            var refused = retire.Where(e => !done.Contains(e.Guid)).ToList();
            map.History.Add(new JsonObject
            {
                ["utc"] = DateTime.UtcNow.ToString("o"), ["op"] = "bind", ["profile"] = profile, ["from_profile"] = fromProfile,
                ["retired"] = Names(retire.Where(e => done.Contains(e.Guid))), ["retire_refused"] = Names(refused),
                ["retired_details"] = retired.DeepClone(), ["request_id"] = ctx.RequestId,
                ["binding_recreated"] = new JsonArray(recreated.Select(p => (JsonNode)JsonValue.Create(p.Name)!).ToArray()),
                ["overrides_dropped_with_lost_binding"] = overridesDropped,
            });
            var (values, outs) = TagParamCompute.Run(doc, map, true, e => ctx.AllowNonOwnedChange(e));
            var rebind = RebindWhereClearImpossible(ctx, map, outs, rebarCat);
            var (control, _) = TagParamCompute.Run(doc, map, false);
            var ds = TagParamMap.Write(doc, map);
            return (JsonNode)new JsonObject
            {
                ["dry_run"] = false, ["params"] = report, ["insert_path"] = paths, ["retired"] = retired, ["retire_refused"] = Names(refused),
                ["binding_recreated"] = new JsonArray(recreated.Select(p => (JsonNode)JsonValue.Create(p.Name)!).ToArray()),
                ["overrides_dropped_with_lost_binding"] = overridesDropped,
                ["scope"] = scope, ["map_storage_id"] = ds.Id.Value, ["map_entries"] = map.Entries.Count, ["values"] = values,
                ["rebind_clear"] = rebind, ["control"] = control, ["remaining_discrepancies"] = control["remaining_discrepancies"]?.DeepClone(),
                ["postcheck"] = PostCheck(doc, map, rebarCat),
            };
        });
        TagParamUpdater.SyncDocumentTriggers(doc);
        return WithUpdater(doc, errorsBefore, (JsonObject)res);
    }

    private static JsonObject PlanJson(Plan pl) => new()
    {
        ["guid"] = pl.Guid.ToString(), ["name"] = pl.Name, ["action"] = pl.Action, ["recorded_action"] = pl.Recorded, ["binding"] = pl.Kind,
        ["source"] = pl.Source, ["source_guid"] = pl.SourceGuid?.ToString(), ["spec"] = pl.Spe.GetDefinition().GetDataType().TypeId,
        ["kept_existing_kind"] = pl.ExistingBinding != null, ["hide_when_no_value"] = pl.Spe.ShouldHideWhenNoValue(),
        ["original_categories"] = pl.OriginalCategories.Count,
    };

    private static JsonArray Names(IEnumerable<TagParamEntry> l) => new(l.Select(e => (JsonNode)JsonValue.Create(e.Name)!).ToArray());

    /// <summary>
    /// Retire an entry of an earlier profile (AUD-002/008). Refused — nothing changed, entry and overrides kept — when
    /// manual overrides, manual edits or values of unknown provenance exist on the managed elements. Otherwise a binding
    /// the host created loses Structural Rebar (removed entirely only when no other category is bound now), every other
    /// category and its values stay; a binding the host did not create (or with the engineer's values outside the scope)
    /// is kept and the host's own values are cleared — only when every one of them can be cleared, never partially.
    /// </summary>
    private static JsonObject Retire(Document doc, TagParamMapModel map, TagParamEntry e, Category rebarCat)
    {
        var res = new JsonObject { ["parameter"] = e.Name, ["guid"] = e.Guid.ToString(), ["recorded_action"] = e.Action,
            ["original_categories"] = new JsonArray(e.OriginalCategories.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()) };
        var bound = BindingsByGuid(doc, out _);
        if (!bound.TryGetValue(e.Guid, out var b)) { res["status"] = "not_bound"; res["complete"] = true; return res; }
        var isType = b.Binding is TypeBinding;
        var blockers = Blockers(doc, map, e.Guid, isType, outsideScope: false);
        if (blockers.Count > 0)
        {
            res["status"] = "refused";
            res["complete"] = false;
            res["reason"] = "manual overrides, manual edits or values of unknown provenance on the elements the host manages: kept, nothing changed";
            res["blocking"] = BlockersJson(blockers);
            return res;
        }
        var outside = isType ? 0 : ValuesOutsideScope(doc, map, e.Guid);
        var before = StateOf(doc, e.Guid);
        var others = before.Categories.Where(c => c != rebarCat.Id.Value).ToHashSet();
        var kept = ValuesOn(doc, e.Guid, others);
        if (e.Action is "bound_new" or "category_added" && outside == 0)
        {
            if (others.Count == 0)
            {
                RemoveChecked(doc, b.Def, $"remove the binding of {e.Name}");
                doc.Regenerate();
                if (StateOf(doc, e.Guid).Exists)
                    throw new HostError(ErrorCodes.PostconditionFailed, $"The binding of {e.Name} is still present after Remove; everything was rolled back.");
                res["status"] = "binding_removed";
            }
            else
            {
                ReInsertChecked(doc, b.Def, Make(isType, Set(doc, others)), before.Group, $"remove Structural Rebar from the binding of {e.Name}");
                doc.Regenerate();
                VerifyBinding(doc, e.Name, e.Guid, before.Kind!, others, before.Group, kept);
                res["status"] = e.Action == "category_added" ? "binding_restored" : "rebar_removed_from_binding";
                res["categories_kept"] = others.Count;
                var gone = e.OriginalCategories.Where(c => !others.Contains(c)).ToList();
                if (gone.Count > 0)
                    res["original_categories_no_longer_bound"] = new JsonArray(gone.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray());
                var added = others.Where(c => !e.OriginalCategories.Contains(c)).ToList();
                if (added.Count > 0)
                    res["categories_added_since_bind_kept"] = new JsonArray(added.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray());
            }
            res["complete"] = true;
            return res;
        }
        // binding kept: clear the host's own values (every value on the managed elements is the host's — see blockers)
        res["status"] = outside > 0 ? "binding_kept_values_outside_scope" : "binding_kept_not_host_created";
        res["values_outside_scope"] = outside;
        var managed = (isType ? new FilteredElementCollector(doc).OfClass(typeof(RebarBarType)).ToElements()
                              : new FilteredElementCollector(doc).OfClass(typeof(Rebar)).ToElements().Where(r => TagParamCompute.InScope(r, map.Scope)).ToList())
            .Select(el => (el, p: el.get_Parameter(e.Guid))).Where(x => x.p != null && TagParamCompute.Current(x.p).HasValue).ToList();
        if (managed.Any(x => !TagParamCompute.CanClear(doc, x.p!) || x.p!.IsReadOnly))
        {
            res["status"] = "refused";
            res["complete"] = false;
            res["reason"] = "the host's values cannot be cleared one by one (HideWhenNoValue off or read-only) and the binding must be kept: nothing changed";
            res["values_to_clear"] = managed.Count;
            return res;
        }
        var cleared = 0;
        foreach (var (el, p) in managed)
        {
            var wr = TagParamCompute.Write(p, null);
            if (wr != WriteResult.Cleared)
                throw new HostError(ErrorCodes.PostconditionFailed, $"The value of {e.Name} on element {el.Id.Value} could not be cleared ({wr}); the migration was rolled back.");
            cleared++;
        }
        VerifyBinding(doc, e.Name, e.Guid, before.Kind!, before.Categories, before.Group, kept);
        res["cleared"] = cleared;
        res["complete"] = true;
        return res;
    }

    /// <summary>
    /// For entries whose values could not be cleared: re-bind (only bindings the host created) and refill — refused when
    /// any value the host must keep would be destroyed (AUD-010: the blocking elements are listed; a shared parameter
    /// with HideWhenNoValue clears one by one). The binding is rebuilt from its CURRENT categories with its group, every
    /// Remove / ReInsert result is checked, the binding and the values on other categories are re-read, and the refilled
    /// values must all equal native — otherwise the whole operation is rolled back.
    /// </summary>
    private static JsonArray RebindWhereClearImpossible(OpContext ctx, TagParamMapModel map, List<TagParamCompute.Outcome> outs, Category rebarCat)
    {
        var doc = ctx.Doc;
        var res = new JsonArray();
        foreach (var e in outs.Where(o => o.Result == WriteResult.ClearImpossible).Select(o => o.Entry).DistinctBy(x => x.Guid))
        {
            var j = new JsonObject { ["parameter"] = e.Name, ["recorded_action"] = e.Action,
                ["values_needing_clear"] = outs.Count(o => o.Entry.Guid == e.Guid && o.Result == WriteResult.ClearImpossible) };
            res.Add(j);
            if (e.Action is not ("bound_new" or "category_added")) { j["status"] = "refused"; j["reason"] = "binding not created by the host"; continue; }
            if (!BindingsByGuid(doc, out _).TryGetValue(e.Guid, out var b)) { j["status"] = "refused"; j["reason"] = "not bound"; continue; }
            var isType = b.Binding is TypeBinding;
            var blockers = Blockers(doc, map, e.Guid, isType, outsideScope: true, refill: true);
            if (blockers.Count > 0)
            {
                j["status"] = "refused";
                j["reason"] = "re-binding would destroy values the host must keep (manual overrides, manual edits and clears, values of unknown provenance, "
                              + "values on rebar outside the scope); the stale values stay reported until they are resolved";
                j["blocking"] = BlockersJson(blockers);
                continue;
            }
            var spe = SharedParameterElement.Lookup(doc, e.Guid)!;
            var before = StateOf(doc, e.Guid);
            var others = before.Categories.Where(c => c != rebarCat.Id.Value).ToHashSet();
            var kept = ValuesOn(doc, e.Guid, others);
            if (others.Count == 0)
            {
                RemoveChecked(doc, b.Def, $"remove the binding of {e.Name} for re-binding");
                doc.Regenerate();
                j["insert_path"] = InsertBinding(doc, spe, Make(isType, Set(doc, Array.Empty<long>(), rebarCat)), before.Group ?? GroupTypeId.Data);
            }
            else
            {
                ReInsertChecked(doc, b.Def, Make(isType, Set(doc, others)), before.Group, $"take Structural Rebar out of the binding of {e.Name}");
                doc.Regenerate();
                if (!BindingsByGuid(doc, out _).TryGetValue(e.Guid, out var b2))
                    throw new HostError(ErrorCodes.PostconditionFailed, $"The binding of {e.Name} disappeared while re-binding; everything was rolled back.");
                ReInsertChecked(doc, b2.Def, Make(isType, Set(doc, others, rebarCat)), before.Group, $"put Structural Rebar back into the binding of {e.Name}");
                j["insert_path"] = "reinsert";
            }
            doc.Regenerate();
            VerifyBinding(doc, e.Name, e.Guid, before.Kind!, before.Categories, before.Group, kept);
            // the host's values went with the binding: the ledger forgets them, the refill writes and records native values
            map.Ledger.Forget(e.Guid);
            var (refill, _) = TagParamCompute.Run(doc, map, true, el => ctx.AllowNonOwnedChange(el), x => x.Guid == e.Guid);
            var (_, rest) = TagParamCompute.Run(doc, map, false, null, x => x.Guid == e.Guid);
            if (rest.Count > 0)
                throw new HostError(ErrorCodes.PostconditionFailed,
                    $"{e.Name}: {rest.Count} values still differ from native after re-binding and refill; everything was rolled back.",
                    new JsonObject { ["results"] = new JsonArray(rest.GroupBy(o => o.Result.ToString())
                        .Select(gr => (JsonNode)new JsonObject { ["result"] = gr.Key, ["count"] = gr.Count() }).ToArray()) });
            j["status"] = "rebound_and_refilled";
            j["refill"] = refill;
        }
        return res;
    }

    private static JsonArray PostCheck(Document doc, TagParamMapModel map, Category rebarCat)
    {
        var after = BindingsByGuid(doc, out _);
        return new JsonArray(map.Entries.Select(p =>
        {
            var has = after.TryGetValue(p.Guid, out var b);
            var cats = has ? CategoryIds(b.Binding) : new List<long>();
            return (JsonNode)new JsonObject
            {
                ["name"] = p.Name, ["recorded_action"] = p.Action,
                ["bound_to_rebar"] = has && cats.Contains(rebarCat.Id.Value),
                ["binding"] = has ? (b.Binding is TypeBinding ? "type" : "instance") : null,
                ["binding_kind_as_mapped"] = has && (b.Binding is TypeBinding ? "type" : "instance") == p.Binding,
                ["group"] = has ? b.Def.GetGroupTypeId()?.TypeId : null,
                ["original_categories_kept"] = has && p.OriginalCategories.All(c => cats.Contains(c)),
                ["categories"] = cats.Count,
                ["hide_when_no_value"] = SharedParameterElement.Lookup(doc, p.Guid)?.ShouldHideWhenNoValue(),
            };
        }).ToArray());
    }

    private static JsonArray Dup(Dictionary<string, int> names) =>
        new(names.Where(kv => kv.Value > 1).Select(kv => (JsonNode)new JsonObject { ["name"] = kv.Key, ["bindings"] = kv.Value }).ToArray());

    private static TagParamMapModel RequireMap(Document doc) =>
        TagParamMap.Read(doc) ?? throw new HostError(ErrorCodes.NotFound, "This document has no tag parameter map (run model.bind_tag_parameters first).");

    /// <summary>Updater state after a full recomputation (AUD-011/022): errors raised DURING this operation are reported
    /// and stay unresolved; otherwise earlier errors are resolved by the recomputation.</summary>
    private static JsonObject WithUpdater(Document doc, long errorsBefore, JsonObject res)
    {
        var during = TagParamUpdater.ErrorsTotal(doc) - errorsBefore;
        if (during == 0) TagParamUpdater.ResolveErrors(doc);
        res["updater_errors_during_operation"] = during;
        res["updater"] = TagParamUpdater.Stats(doc);
        return res;
    }

    private static JsonNode Sync(OpContext ctx)
    {
        var doc = ctx.Doc;
        var map = RequireMap(doc);
        if (map.Entries.Count == 0) throw new HostError(ErrorCodes.NotFound, "The tag parameter map has no entries.");
        var reset = (bool?)ctx.Args["reset_overrides"] ?? false;
        var rebarCat = RebarCat(doc);
        var errorsBefore = TagParamUpdater.ErrorsTotal(doc);
        var res = ctx.Tx("sync tag parameters", () =>
        {
            var dropped = 0;
            if (reset)
            {
                dropped = map.RemoveOverrides(_ => true);
                map.History.Add(new JsonObject
                {
                    ["utc"] = DateTime.UtcNow.ToString("o"), ["op"] = "sync_reset_overrides", ["dropped"] = dropped, ["request_id"] = ctx.RequestId,
                    ["note"] = "explicit: recorded overrides, manual edits and values of unknown provenance are overwritten with native values",
                });
            }
            var (values, outs) = TagParamCompute.Run(doc, map, true, e => ctx.AllowNonOwnedChange(e), null, reset);
            var rebind = RebindWhereClearImpossible(ctx, map, outs, rebarCat);
            var (control, _) = TagParamCompute.Run(doc, map, false);
            if (map.NeedsWrite) TagParamMap.Write(doc, map);
            return (JsonNode)new JsonObject
            {
                ["overrides_dropped"] = dropped, ["values"] = values, ["rebind_clear"] = rebind, ["control"] = control,
            };
        });
        return WithUpdater(doc, errorsBefore, (JsonObject)res);
    }

    private static JsonNode Status(OpContext ctx)
    {
        var doc = ctx.Doc;
        var map = RequireMap(doc);
        var rebarCat = RebarCat(doc);
        BindingsByGuid(doc, out var names);
        var (st, _) = TagParamCompute.Run(doc, map, false);
        st["entries"] = map.Entries.Count;
        st["map"] = TagParamMap.ToJson(map);
        var bindings = PostCheck(doc, map, rebarCat);
        st["bindings"] = bindings;
        st["binding_names_duplicated"] = Dup(names);
        st["updater"] = TagParamUpdater.Stats(doc);
        // host gate (AUD-005/011): what the host knows that blocks issue of documentation. It never allows release by
        // itself — the independent check after reopen (cadmcp.validation.tag_params) decides.
        var reasons = new JsonArray();
        if ((int?)st["remaining_discrepancies"] > 0) reasons.Add("remaining_discrepancies");
        if ((int?)st["overrides_differing"] > 0) reasons.Add("overrides_differing_from_native");
        if (TagParamUpdater.ErrorsUnresolved(doc) > 0) reasons.Add("updater_errors_unresolved");
        if (bindings.Any(b => (bool?)b!["bound_to_rebar"] != true || (bool?)b!["original_categories_kept"] != true || (bool?)b!["binding_kind_as_mapped"] != true))
            reasons.Add("bindings");
        st["host_gate"] = new JsonObject
        {
            ["gate"] = reasons.Count == 0 ? "NO_HOST_BLOCKER" : "RELEASE_BLOCKED", ["reasons"] = reasons,
            ["note"] = "the host gate never allows release by itself: the independent check after reopen decides",
        };
        return st;
    }
}
