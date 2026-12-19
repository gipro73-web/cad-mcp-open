using System.Globalization;
using System.Text.Json.Nodes;

namespace CadMcp.Host.Core;

/// <summary>
/// Value of a derived tag parameter as Revit stores it (doubles in internal units, integers, text), independent of the
/// Revit API so that the write decisions can be tested without Revit (STABILIZATION-01 S1, AUD-003).
/// </summary>
public readonly record struct TagValue
{
    public bool HasValue { get; init; }
    public double? Number { get; init; }
    public string? Text { get; init; }

    public static TagValue Empty => default;
    public static TagValue Of(double d) => new() { HasValue = true, Number = d };
    public static TagValue OfText(string? s) => string.IsNullOrEmpty(s) ? Empty : new() { HasValue = true, Text = s };

    /// <summary>Equal within <see cref="TagValuePolicy.Tolerance"/> (internal units) for numbers, exactly for text.</summary>
    public bool Same(TagValue o)
    {
        if (!HasValue || !o.HasValue) return HasValue == o.HasValue;
        if (Number is { } a && o.Number is { } b) return Math.Abs(a - b) <= TagValuePolicy.Tolerance;
        if (Number is not null || o.Number is not null) return false;
        return string.Equals(Text, o.Text, StringComparison.Ordinal);
    }

    public JsonNode? ToJson() => !HasValue ? null : Number is { } n ? JsonValue.Create(n) : JsonValue.Create(Text);

    public static TagValue FromJson(JsonNode? n)
    {
        if (n is not JsonValue v) return Empty;
        if (v.TryGetValue<double>(out var d)) return Of(d);
        if (v.TryGetValue<long>(out var l)) return Of(l);
        return v.TryGetValue<string>(out var s) ? OfText(s) : Empty;
    }

    public override string ToString() => !HasValue ? "<empty>" : Number is { } n ? n.ToString("R", CultureInfo.InvariantCulture) : Text!;
}

/// <summary>What the host does with one derived value.</summary>
public enum TagDecision
{
    /// <summary>The stored value equals the native value: nothing to do (the value is recorded as matching).</summary>
    Unchanged,
    /// <summary>The host may write (or clear) the native value: the stored value is still exactly the value the host
    /// itself wrote last (the native value changed since), or it is empty with no ledger record, or the engineer
    /// explicitly asked to reset.</summary>
    Write,
    /// <summary>A recorded manual override: kept.</summary>
    KeepOverride,
    /// <summary>The stored value differs from the value the host wrote last — an edit nobody recorded (add-in unloaded,
    /// updater off, no write scope), a manual clear included (policy A, REAUD-004): kept and recorded as a manual
    /// override.</summary>
    KeepManualEdit,
    /// <summary>A non-empty value the host has no record of writing (a map from before the ledger, a copied element): an
    /// unknown history is not a permission to overwrite — kept and reported until the engineer resolves it.</summary>
    KeepUnknownProvenance,
}

public static class TagValuePolicy
{
    /// <summary>Numerical tolerance in Revit internal units (feet): 1e-9 ft ≈ 3e-7 mm.</summary>
    public const double Tolerance = 1e-9;

    /// <summary>
    /// POST-STAB-FIX-01 (REAUD-004), owner decision: policy A — a deliberate manual CLEAR is preserved like any other
    /// manual edit. The ledger is consulted before the empty-value rule: an empty value where the ledger holds the host's
    /// last (non-empty) write is the engineer's clear made while nothing recorded it (add-in unloaded, updater
    /// suspended, no write scope) -> <see cref="TagDecision.KeepManualEdit"/> (recorded as an override by a writing sync,
    /// overwritten only by an explicit reset_overrides). An empty value WITHOUT a ledger record is filled: a newly bound
    /// parameter, a map migrated from schema /2, a value the host cleared itself (the ledger holds no empty values), and a
    /// binding the host re-created or re-bound — those paths forget the GUID's ledger first (TagWriteLedger.Forget).
    /// Limitation: a binding the engineer removes AND adds again outside the host looks exactly like a manual clear of
    /// every recorded value; it is kept and reported (reset_overrides, or let model.bind_tag_parameters re-create it).
    /// </summary>
    public static TagDecision Decide(TagValue current, TagValue expected, TagValue? lastWritten, bool overrideRecorded, bool resetOverrides)
    {
        if (current.Same(expected)) return TagDecision.Unchanged;
        if (resetOverrides) return TagDecision.Write;              // explicit engineer decision (reset_overrides)
        if (overrideRecorded) return TagDecision.KeepOverride;
        if (lastWritten is { } w) return current.Same(w) ? TagDecision.Write : TagDecision.KeepManualEdit;
        // no ledger record: writing into an empty value destroys nothing (new binding, migration, re-created binding)
        if (!current.HasValue) return TagDecision.Write;
        return TagDecision.KeepUnknownProvenance;
    }

    /// <summary>True when the value is the engineer's manual clear of a value the host wrote (policy A, REAUD-004): a
    /// destructive re-binding would refill it, so it blocks re-binding like any other manual edit.</summary>
    public static bool IsManualClear(TagValue current, TagValue? lastWritten) => !current.HasValue && lastWritten is { HasValue: true };

    /// <summary>The ledger value after the decision was carried out (null = no record).</summary>
    public static TagValue? LedgerAfter(TagDecision d, TagValue current, TagValue expected, TagValue? lastWritten, bool writeSucceeded) => d switch
    {
        TagDecision.Unchanged => current.HasValue ? current : null,
        TagDecision.Write when writeSucceeded => expected.HasValue ? expected : null,
        _ => lastWritten,
    };
}

/// <summary>
/// Last value the host wrote (or found equal to the native value) per element and derived GUID. Stored with the tag
/// parameter map in the same DataStorage entity, so it is written in the same transaction as the values themselves:
/// Undo / Redo, a rolled back operation and a reopened document keep both consistent.
/// </summary>
public sealed class TagWriteLedger
{
    private readonly Dictionary<Guid, Dictionary<long, TagValue>> _v = new();

    /// <summary>Set when the ledger was changed since it was read (the map must be written).</summary>
    public bool Changed { get; private set; }

    public int Count => _v.Values.Sum(d => d.Count);

    public TagValue? Get(Guid g, long element) => _v.TryGetValue(g, out var d) && d.TryGetValue(element, out var x) ? x : null;

    public void Put(Guid g, long element, TagValue? value)
    {
        if (value is not { HasValue: true } v)
        {
            if (_v.TryGetValue(g, out var d0) && d0.Remove(element))
            {
                Changed = true;
                if (d0.Count == 0) _v.Remove(g);
            }
            return;
        }
        if (!_v.TryGetValue(g, out var d)) _v[g] = d = new Dictionary<long, TagValue>();
        if (d.TryGetValue(element, out var old) && old.Same(v)) return;
        d[element] = v;
        Changed = true;
    }

    /// <summary>Drop records of elements that no longer exist and of GUIDs that are no longer derived.</summary>
    public int Prune(Func<long, bool> exists, ISet<Guid> guids)
    {
        var n = 0;
        foreach (var g in _v.Keys.ToList())
        {
            if (!guids.Contains(g)) { n += _v[g].Count; _v.Remove(g); continue; }
            foreach (var id in _v[g].Keys.Where(id => !exists(id)).ToList()) { _v[g].Remove(id); n++; }
            if (_v[g].Count == 0) _v.Remove(g);
        }
        if (n > 0) Changed = true;
        return n;
    }

    public void Forget(Guid g)
    {
        if (_v.Remove(g)) Changed = true;
    }

    public JsonObject ToJson()
    {
        var o = new JsonObject();
        foreach (var (g, d) in _v.OrderBy(k => k.Key))
        {
            var e = new JsonObject();
            foreach (var (id, val) in d.OrderBy(k => k.Key)) e[id.ToString(CultureInfo.InvariantCulture)] = val.ToJson();
            o[g.ToString()] = e;
        }
        return o;
    }

    public static TagWriteLedger FromJson(JsonNode? n)
    {
        var l = new TagWriteLedger();
        if (n is not JsonObject o) return l;
        foreach (var (gk, gv) in o)
        {
            if (!Guid.TryParse(gk, out var g) || gv is not JsonObject d) continue;
            foreach (var (ik, iv) in d)
                if (long.TryParse(ik, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && TagValue.FromJson(iv) is { HasValue: true } v)
                {
                    if (!l._v.TryGetValue(g, out var dd)) l._v[g] = dd = new Dictionary<long, TagValue>();
                    dd[id] = v;
                }
        }
        return l;
    }
}

/// <summary>Bounded report lists (AUD-032): every list states its full count and whether it was truncated.</summary>
public static class ReportLists
{
    public const int Limit = 300;

    public static void Add<T>(JsonObject target, string name, IEnumerable<T> items, Func<T, JsonNode> toJson, int limit = Limit)
    {
        var all = items as IList<T> ?? items.ToList();
        target[name] = new JsonArray(all.Take(limit).Select(toJson).ToArray());
        target[name + "_count"] = all.Count;
        if (all.Count > limit)
        {
            var t = target["truncated"] as JsonArray;
            if (t == null) target["truncated"] = t = new JsonArray();
            t.Add(name);
        }
    }
}
