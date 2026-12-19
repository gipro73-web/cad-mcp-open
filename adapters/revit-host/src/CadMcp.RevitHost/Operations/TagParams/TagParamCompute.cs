using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using Autodesk.Revit.DB.Structure;
using CadMcp.Host.Core;

namespace CadMcp.RevitHost;

/// <summary>Outcome of one derived value. Compare mode reports Stale / StaleNeedsClear where write mode would write.</summary>
internal enum WriteResult
{
    Unchanged, Written, Cleared, WriteFailed, ClearImpossible, Override, ManualEdit, UnknownProvenance, MissingParameter, ReadOnly,
    Stale, StaleNeedsClear,
}

/// <summary>Native values and writing of derived parameters (idempotent; clears instead of leaving stale values).</summary>
internal static class TagParamCompute
{
    private const double Tol = 1e-6;
    private static double? Dbl(Parameter? p) => p != null && p.HasValue && p.StorageType == StorageType.Double ? p.AsDouble() : null;
    private static int? Int(Parameter? p) => p != null && p.HasValue && p.StorageType == StorageType.Integer ? p.AsInteger() : null;

    /// <summary>Revit's own Spacing parameter (assigned / layout value); null when Revit shows no spacing.</summary>
    public static double? NativeSpacingParam(Rebar r) => Dbl(r.get_Parameter(BuiltInParameter.REBAR_ELEM_BAR_SPACING)) is { } v && v > 1e-9 ? v : null;

    /// <summary>Actual spacing between INCLUDED bars, from the bar position transforms. null with a flag when the set
    /// has one bar, is single, is not shape-driven (FreeForm) or its included bars are not equally spaced.</summary>
    public static double? ActualSpacing(Rebar r, out string? flag)
    {
        flag = null;
        if (r.LayoutRule == RebarLayoutRule.Single) { flag = "single"; return null; }
        if (!r.IsRebarShapeDriven()) { flag = "not_shape_driven"; return null; }
        var acc = r.GetShapeDrivenAccessor();
        var pts = new List<XYZ>();
        for (var i = 0; i < r.NumberOfBarPositions; i++)
            if (BarIncluded(r, i)) pts.Add(acc.GetBarPositionTransform(i).Origin);
        if (pts.Count < 2) { flag = "one_bar"; return null; }
        var d = new List<double>();
        for (var i = 1; i < pts.Count; i++) d.Add(pts[i].DistanceTo(pts[i - 1]));
        if (d.Max() - d.Min() > Tol) { flag = "non_uniform_spacing"; return null; }
        return d[0];
    }

    /// <summary>Rebar.DoesBarExistAtPosition; an exception (documented precondition) counts as an excluded bar.</summary>
    public static bool BarIncluded(Rebar r, int i)
    {
        try { return r.DoesBarExistAtPosition(i); } catch (Exception) { return false; }
    }

    /// <summary>Length of one bar; null with a flag for a set whose bars have different lengths.</summary>
    public static double? BarLength(Rebar r, out string? flag)
    {
        flag = null;
        var min = Dbl(r.get_Parameter(BuiltInParameter.REBAR_MIN_LENGTH));
        var max = Dbl(r.get_Parameter(BuiltInParameter.REBAR_MAX_LENGTH));
        if (min is { } a && max is { } b && Math.Abs(a - b) > Tol) { flag = "varying_length"; return null; }
        return Dbl(r.get_Parameter(BuiltInParameter.REBAR_ELEM_LENGTH));
    }

    public static object? Native(Document doc, Rebar r, TagParamEntry e, out string? flag)
    {
        flag = null;
        switch (e.Source)
        {
            case "bar_diameter":
                return Dbl(doc.GetElement(r.GetTypeId())?.get_Parameter(BuiltInParameter.REBAR_BAR_DIAMETER));
            case "bar_length":
                return BarLength(r, out flag);
            case "bar_quantity":
                return Int(r.get_Parameter(BuiltInParameter.REBAR_ELEM_QUANTITY_OF_BARS));
            case "bar_spacing":
                return ActualSpacing(r, out flag);
            case "bar_spacing_where_native_empty":
                // twin of the built-in Spacing label: stored only where Revit shows no spacing of its own
                if (NativeSpacingParam(r) != null) { flag = "native_spacing_shown"; return null; }
                return ActualSpacing(r, out flag);
            case "shape_param":
                // AUD-018: no single segment value on a FreeForm or a varying-length set
                if (!r.IsRebarShapeDriven()) { flag = "not_shape_driven"; return null; }
                BarLength(r, out var lf);
                if (lf != null) { flag = lf; return null; }
                var v = e.SourceGuid is { } g ? Dbl(r.get_Parameter(g)) : null;
                if (v == null) flag = "no_segment";
                return v;
            default:
                return null;
        }
    }

    public static object? NativeOfType(Element barType, TagParamEntry e) =>
        e.Source == "bar_diameter" ? Dbl(barType.get_Parameter(BuiltInParameter.REBAR_BAR_DIAMETER)) : null;

    /// <summary>The stored value as the provenance rules see it.</summary>
    public static TagValue Current(Parameter p)
    {
        if (!p.HasValue) return TagValue.Empty;
        return p.StorageType switch
        {
            StorageType.Double => TagValue.Of(p.AsDouble()),
            StorageType.Integer => TagValue.Of(p.AsInteger()),
            StorageType.String => TagValue.OfText(p.AsString()),
            _ => TagValue.Of(p.AsElementId().Value),
        };
    }

    /// <summary>The native value converted to what the parameter would store.</summary>
    public static TagValue Expected(Parameter p, object? v)
    {
        if (v == null) return TagValue.Empty;
        return p.StorageType switch
        {
            StorageType.Double => TagValue.Of(Convert.ToDouble(v)),
            StorageType.Integer => TagValue.Of(Math.Round(Convert.ToDouble(v))),
            StorageType.String => TagValue.OfText(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)),
            _ => TagValue.Empty,
        };
    }

    public static bool Equal(Parameter p, object? v) => Current(p).Same(Expected(p, v));

    /// <summary>A measurable spec that can be shown in millimetres (length, bar diameter, reinforcement length / spacing).</summary>
    private static bool IsLength(Parameter p)
    {
        var t = p.Definition?.GetDataType();
        return t != null && UnitUtils.IsMeasurableSpec(t) && UnitUtils.GetValidUnits(t).Any(u => u.TypeId == UnitTypeId.Millimeters.TypeId);
    }

    /// <summary>Stored value for reports: lengths in mm, other numbers as stored (a Number-spec count such as
    /// ADSK_Количество is a Double, not a length: S1 live checkpoint, it was reported ×304.8), text.</summary>
    public static JsonNode? StoredJson(Parameter? p)
    {
        if (p == null || !p.HasValue) return null;
        return p.StorageType switch
        {
            StorageType.Double => IsLength(p) ? Units.ToMm(p.AsDouble()) : p.AsDouble(),
            StorageType.Integer => p.AsInteger(),
            StorageType.String => p.AsString(),
            _ => null,
        };
    }

    /// <summary>A value can be removed from this parameter on one element (text: empty string; otherwise ClearValue needs
    /// HideWhenNoValue on the shared parameter definition).</summary>
    public static bool CanClear(Document doc, Parameter p) =>
        p.StorageType == StorageType.String || (p.IsShared && SharedParameterElement.Lookup(doc, p.GUID) is { } spe && spe.ShouldHideWhenNoValue());

    public static WriteResult Write(Parameter? p, object? v)
    {
        if (p == null) return WriteResult.MissingParameter;
        if (Equal(p, v)) return WriteResult.Unchanged;
        if (p.IsReadOnly) return WriteResult.ReadOnly;
        if (v == null)
        {
            if (p.StorageType == StorageType.String) return p.Set("") ? WriteResult.Cleared : WriteResult.WriteFailed;
            try { if (p.ClearValue()) return WriteResult.Cleared; } catch (Exception) { }
            return WriteResult.ClearImpossible;   // ClearValue needs HideWhenNoValue on the shared parameter definition
        }
        var ok = p.StorageType switch
        {
            StorageType.Double => p.Set(Convert.ToDouble(v)),
            StorageType.Integer => p.Set((int)Math.Round(Convert.ToDouble(v))),
            StorageType.String => p.Set(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)),
            _ => false,
        };
        return ok ? WriteResult.Written : WriteResult.WriteFailed;
    }

    /// <summary>"owned" = created by the host (verified stamp); a bar copied by the engineer carries a copied stamp and is
    /// not in the owned scope (S1-L4, ADR-S2-3).</summary>
    public static bool InScope(Element e, string scope) => scope == "all" || Ownership.IsHostCreated(e);

    public sealed record Outcome(Element Element, TagParamEntry Entry, WriteResult Result, object? Expected, string? Flag, JsonNode? Stored = null);

    /// <summary>One derived value: decide with the ledger (TagValuePolicy), write only when allowed, keep the ledger in
    /// step (write mode only; compare mode changes nothing).</summary>
    private static void ApplyOne(Document doc, Element el, Parameter? p, TagParamEntry e, object? v, string? flag, TagParamMapModel map,
                                 bool write, bool reset, List<Outcome> res)
    {
        if (p == null) { res.Add(new Outcome(el, e, WriteResult.MissingParameter, v, flag)); return; }
        var id = el.Id.Value;
        var cur = Current(p);
        var exp = Expected(p, v);
        var last = map.Ledger.Get(e.Guid, id);
        var d = TagValuePolicy.Decide(cur, exp, last, map.IsOverride(id, e.Guid), reset);
        switch (d)
        {
            case TagDecision.Unchanged:
                if (write) map.Ledger.Put(e.Guid, id, TagValuePolicy.LedgerAfter(d, cur, exp, last, false));
                return;
            case TagDecision.KeepOverride:
                res.Add(new Outcome(el, e, WriteResult.Override, v, flag, StoredJson(p)));
                return;
            case TagDecision.KeepManualEdit:
                res.Add(new Outcome(el, e, WriteResult.ManualEdit, v, flag, StoredJson(p)));
                if (write) map.AddOverride(id, e.Guid, "differs_from_last_host_write");
                return;
            case TagDecision.KeepUnknownProvenance:
                res.Add(new Outcome(el, e, WriteResult.UnknownProvenance, v, flag, StoredJson(p)));
                return;
        }
        if (p.IsReadOnly) { res.Add(new Outcome(el, e, WriteResult.ReadOnly, v, flag, StoredJson(p))); return; }
        if (!write)
        {
            res.Add(new Outcome(el, e, v == null ? WriteResult.StaleNeedsClear : WriteResult.Stale, v, flag, StoredJson(p)));
            return;
        }
        var stored = StoredJson(p);
        var wr = Write(p, v);
        res.Add(new Outcome(el, e, wr, v, flag, stored));
        map.Ledger.Put(e.Guid, id, TagValuePolicy.LedgerAfter(d, cur, exp, last, wr is WriteResult.Written or WriteResult.Cleared));
        if (reset && wr is WriteResult.Written or WriteResult.Cleared) map.RemoveOverrides(o => o.ElementId == id && o.Guid == e.Guid);
    }

    public static List<Outcome> ApplyRebar(Document doc, Rebar r, TagParamMapModel map, bool write, Func<TagParamEntry, bool>? only = null, bool reset = false)
    {
        var res = new List<Outcome>();
        if (!InScope(r, map.Scope)) return res;
        foreach (var e in map.Entries.Where(x => x.Binding == "instance" && (only == null || only(x))))
        {
            var v = Native(doc, r, e, out var flag);
            ApplyOne(doc, r, r.get_Parameter(e.Guid), e, v, flag, map, write, reset, res);
        }
        return res;
    }

    public static List<Outcome> ApplyType(Element t, TagParamMapModel map, bool write, Func<TagParamEntry, bool>? only = null, bool reset = false)
    {
        var res = new List<Outcome>();
        foreach (var e in map.Entries.Where(x => x.Binding == "type" && (only == null || only(x))))
            ApplyOne(t.Document, t, t.get_Parameter(e.Guid), e, NativeOfType(t, e), null, map, write, reset, res);
        return res;
    }

    private static bool WillWrite(Outcome o) => o.Result is WriteResult.Stale or WriteResult.StaleNeedsClear;

    /// <summary>Outcomes that still need the engineer or the host: everything except a recorded override (which the
    /// independent check reports as blocking when it differs from the native value).</summary>
    public static int Discrepancies(IEnumerable<Outcome> all) => all.Count(o => o.Result != WriteResult.Override);

    /// <summary>Compare (write=false) or recompute (write=true) every derived value; per-result lists with counts.</summary>
    public static (JsonObject Json, List<Outcome> All) Run(Document doc, TagParamMapModel map, bool write, Action<Element>? declare = null,
                                                         Func<TagParamEntry, bool>? only = null, bool reset = false)
    {
        using var perf = PerfCounters.Time(write ? "tag_compute.run_write" : "tag_compute.run_compare");
        PerfCounters.Count("scan.rebar_and_bar_types");
        var all = new List<Outcome>();
        int rebarIn = 0, prunedLedger = 0, prunedOverrides = 0;
        if (write)
        {
            // records of deleted elements and retired GUIDs (an override of a deleted bar must not block anything)
            bool Exists(long id) => doc.GetElement(new ElementId(id)) != null;
            prunedLedger = map.Ledger.Prune(Exists, map.Entries.Select(e => e.Guid).ToHashSet());
            prunedOverrides = map.RemoveOverrides(o => !Exists(o.ElementId));
        }
        foreach (var t in new FilteredElementCollector(doc).OfClass(typeof(RebarBarType)).Cast<Element>())
        {
            if (write && declare != null && ApplyType(t, map, false, only, reset).Any(WillWrite)) declare(t);
            all.AddRange(ApplyType(t, map, write, only, reset));
        }
        var flags = new List<JsonObject>();
        foreach (var r in new FilteredElementCollector(doc).OfClass(typeof(Rebar)).Cast<Rebar>())
        {
            if (!InScope(r, map.Scope)) continue;
            rebarIn++;
            if (write && declare != null && ApplyRebar(doc, r, map, false, only, reset).Any(WillWrite)) declare(r);
            all.AddRange(ApplyRebar(doc, r, map, write, only, reset));
            var assigned = NativeSpacingParam(r);
            var actual = ActualSpacing(r, out var sf);
            BarLength(r, out var lf);
            if (sf is "non_uniform_spacing" or "not_shape_driven" || lf != null || (assigned is { } a && actual is { } b && Math.Abs(a - b) > 1e-6))
                flags.Add(new JsonObject
                {
                    ["element_id"] = r.Id.Value, ["layout_rule"] = r.LayoutRule.ToString(), ["spacing_flag"] = sf, ["length_flag"] = lf,
                    ["assigned_spacing_mm"] = assigned is { } x ? Units.ToMm(x) : null, ["actual_spacing_mm"] = actual is { } y ? Units.ToMm(y) : null,
                });
        }
        static JsonNode Item(Outcome o) => new JsonObject
        {
            ["element_id"] = o.Element.Id.Value, ["kind"] = o.Element is Rebar ? "rebar" : "bar_type", ["parameter"] = o.Entry.Name,
            ["expected"] = o.Expected switch { null => null, double d => Units.ToMm(d), _ => JsonValue.Create(Convert.ToDouble(o.Expected)) },
            ["stored"] = o.Stored?.DeepClone(), ["flag"] = o.Flag,
        };
        void L(JsonObject target, string name, WriteResult r) => ReportLists.Add(target, name, all.Where(o => o.Result == r).ToList(), Item);
        var j = new JsonObject { ["scope"] = map.Scope, ["rebar_in_scope"] = rebarIn, ["mode"] = write ? "write" : "compare" };
        L(j, "overrides", WriteResult.Override);
        L(j, "manual_edits", WriteResult.ManualEdit);
        L(j, "unknown_provenance", WriteResult.UnknownProvenance);
        L(j, "missing_parameter", WriteResult.MissingParameter);
        L(j, "read_only", WriteResult.ReadOnly);
        ReportLists.Add(j, "layout_flags", flags, f => f);
        if (write)
        {
            L(j, "written", WriteResult.Written);
            L(j, "cleared", WriteResult.Cleared);
            L(j, "write_failed", WriteResult.WriteFailed);
            L(j, "clear_impossible", WriteResult.ClearImpossible);
        }
        else
        {
            L(j, "stale", WriteResult.Stale);
            L(j, "stale_needs_clear", WriteResult.StaleNeedsClear);
            j["remaining_discrepancies"] = Discrepancies(all);
            j["overrides_differing"] = all.Count(o => o.Result == WriteResult.Override);
        }
        j["ledger"] = new JsonObject
        {
            ["map_schema_read"] = map.SchemaVersion, ["records"] = map.Ledger.Count,
            ["pruned_records"] = write ? prunedLedger : null, ["pruned_overrides_of_deleted_elements"] = write ? prunedOverrides : null,
        };
        return (j, all);
    }
}
