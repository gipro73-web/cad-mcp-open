using System.Text.Json.Nodes;

namespace CadMcp.Host.Core;

/// <summary>How the host obtains the ownership state around a write (STABILIZATION-01 S4, AUD-009, ADR-S4-4).</summary>
public enum OwnershipIndexMode
{
    /// <summary>Full ownership pass before and after every host transaction (behaviour before S4): the fallback,
    /// CADMCP_OWNERSHIP_INDEX=off.</summary>
    Off,
    /// <summary>Full passes decide; the index and the incremental pass are computed as well and every difference is
    /// counted and logged (proof mode).</summary>
    Verify,
    /// <summary>The index replaces the full pass before a transaction while it is valid, and the state after a
    /// transaction is updated incrementally from the transaction's own changes. Default since the S4 live proofs
    /// (invalidation by change, undo, redo, rollback, close; verify: no difference from the full pass).</summary>
    On,
}

/// <summary>
/// The ownership state (owned element id → digest matches) recorded at the end of the last host transaction of each
/// document, valid only while the document has not changed since: every DocumentChanged of the document — committed,
/// undone, redone or rolled back, by anyone — advances the document's epoch, and a state recorded at an older epoch is
/// never returned. A failed host transaction and a closing document drop the state. Nothing is persisted: a reopened
/// document starts with a full pass. Revit-independent so that the rules are unit-tested; TDoc is the Revit Document.
/// </summary>
public sealed class OwnershipIndex<TDoc> where TDoc : class
{
    private sealed class State
    {
        public required TDoc Doc;
        public long Epoch;
        public Dictionary<long, bool>? Snapshot;
        public long SnapshotEpoch = -1;
    }

    private readonly Func<TDoc, TDoc, bool> _same;
    private readonly List<State> _docs = new();
    private long _hits, _misses, _invalidations, _mismatchedIds, _mismatchPasses;
    private string? _lastMismatch, _poisoned;

    public OwnershipIndex(Func<TDoc, TDoc, bool> sameDocument) { _same = sameDocument; }

    private State Get(TDoc doc)
    {
        var s = _docs.FirstOrDefault(x => _same(x.Doc, doc));
        if (s == null) _docs.Add(s = new State { Doc = doc });
        return s;
    }

    /// <summary>DocumentChanged of <paramref name="doc"/> (any operation, any author).</summary>
    public void Changed(TDoc doc)
    {
        lock (_docs) Get(doc).Epoch++;
    }

    /// <summary>A change could not be attributed to a document (the change handler failed): from now on no recorded
    /// state is ever returned in this process — every transaction takes the full pass.</summary>
    public void Poison(string why)
    {
        lock (_docs) _poisoned ??= $"{DateTime.UtcNow:o} {why}";
    }

    /// <summary>The recorded state if nothing changed the document since it was recorded (a copy), else null.</summary>
    public Dictionary<long, bool>? Valid(TDoc doc)
    {
        lock (_docs)
        {
            var s = Get(doc);
            if (_poisoned == null && s.Snapshot != null && s.SnapshotEpoch == s.Epoch) { _hits++; return new Dictionary<long, bool>(s.Snapshot); }
            _misses++;
            return null;
        }
    }

    /// <summary>Record the state at the end of a successful host transaction: valid until the next change.</summary>
    public void Record(TDoc doc, IReadOnlyDictionary<long, bool> snapshot)
    {
        lock (_docs)
        {
            var s = Get(doc);
            s.Snapshot = new Dictionary<long, bool>(snapshot);
            s.SnapshotEpoch = s.Epoch;
        }
    }

    public void Invalidate(TDoc doc)
    {
        lock (_docs)
        {
            var s = Get(doc);
            if (s.Snapshot != null) _invalidations++;
            s.Snapshot = null;
            s.SnapshotEpoch = -1;
        }
    }

    /// <summary>DocumentClosing: the document's state ends with it.</summary>
    public void Forget(TDoc doc)
    {
        lock (_docs) _docs.RemoveAll(x => _same(x.Doc, doc));
    }

    /// <summary>Verify mode: record a difference between the index / incremental state and the full pass.</summary>
    public void NoteMismatch(string where, IReadOnlyCollection<long> ids)
    {
        if (ids.Count == 0) return;
        lock (_docs)
        {
            _mismatchPasses++;
            _mismatchedIds += ids.Count;
            _lastMismatch = $"{DateTime.UtcNow:o} {where}: {ids.Count} element(s), first {string.Join(",", ids.Take(20))}";
        }
    }

    public JsonObject ToJson(OwnershipIndexMode mode)
    {
        lock (_docs)
            return new JsonObject
            {
                ["mode"] = mode.ToString().ToLowerInvariant(), ["documents"] = _docs.Count,
                ["documents_with_state"] = _docs.Count(d => d.Snapshot != null && d.SnapshotEpoch == d.Epoch),
                ["hits"] = _hits, ["misses"] = _misses, ["invalidations"] = _invalidations,
                ["verify_mismatch_passes"] = _mismatchPasses, ["verify_mismatched_elements"] = _mismatchedIds,
                ["verify_last_mismatch"] = _lastMismatch, ["disabled_after_handler_failure"] = _poisoned,
            };
    }
}

/// <summary>Pure rules of the incremental ownership state (ADR-S4-4).</summary>
public static class OwnershipIndexRules
{
    /// <summary>CADMCP_OWNERSHIP_INDEX: unset or empty — on (default); on | verify | off; any other value — off (the
    /// full pass: a mistyped setting never selects a mode nobody asked for).</summary>
    public static OwnershipIndexMode ParseMode(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        null or "" or "on" => OwnershipIndexMode.On,
        "verify" => OwnershipIndexMode.Verify,
        _ => OwnershipIndexMode.Off,
    };

    /// <summary>State after a host transaction: the state before without deleted and no-longer-stamped elements,
    /// overlaid with every element digested again (added, modified and their dependants).</summary>
    public static Dictionary<long, bool> Merge(IReadOnlyDictionary<long, bool> before, IEnumerable<long> gone,
                                               IReadOnlyDictionary<long, bool> recomputed)
    {
        var after = new Dictionary<long, bool>(before);
        foreach (var id in gone) after.Remove(id);
        foreach (var (id, ok) in recomputed) after[id] = ok;
        return after;
    }

    /// <summary>Ids present on one side only or with different values, sorted.</summary>
    public static List<long> Mismatches(IReadOnlyDictionary<long, bool> a, IReadOnlyDictionary<long, bool> b)
    {
        var ids = new SortedSet<long>();
        foreach (var (id, v) in a)
            if (!b.TryGetValue(id, out var w) || w != v) ids.Add(id);
        foreach (var id in b.Keys)
            if (!a.ContainsKey(id)) ids.Add(id);
        return ids.ToList();
    }

    /// <summary>
    /// POST-STAB-FIX-01 (REAUD-006): whether an owned element the transaction did not touch is digested again. Its digest
    /// reads state that Revit may change without reporting the element itself:
    ///  - viewports (the box centre follows the extents of the view's contents: a tag, a grid extent, a new element) and
    ///    schedules on sheets — always, like grids since S5 (they are few, their digest is cheap);
    ///  - views — also when view settings changed elsewhere: a view template (scale, detail level it controls), a graphics
    ///    style (a new subcategory enters every view's category state) or a filter element;
    ///  - dimensions, tags, multi-reference annotations and rebar — also when an existing element type was edited (bar,
    ///    cover, shape or family type: geometry they reference or regenerate from changes without them being reported).
    /// <paramref name="s5Rule"/> is the S4/S5 rule for the element (its own referenced / hosted / tagged elements touched).
    /// </summary>
    public static bool Dependant(OwnedDigestKind kind, bool s5Rule, bool typeEdited, bool viewSettingsChanged) => kind switch
    {
        OwnedDigestKind.Grid or OwnedDigestKind.Viewport or OwnedDigestKind.ScheduleInstance => true,
        OwnedDigestKind.View => s5Rule || viewSettingsChanged,
        OwnedDigestKind.Dimension or OwnedDigestKind.Tag or OwnedDigestKind.MultiReferenceAnnotation or OwnedDigestKind.Rebar => s5Rule || typeEdited,
        _ => s5Rule,
    };

    /// <summary>REAUD-006 evidence: elements digested again only because of the wider rules whose state differs from the
    /// state before — exactly the elements the S4/S5 rules would have left stale (verify mode would have counted them as
    /// mismatches; the next host write to them would have been refused as a manual edit).</summary>
    public static List<long> CaughtByWiderRules(IEnumerable<long> widened, IReadOnlyDictionary<long, bool> before,
                                                IReadOnlyDictionary<long, bool> recomputed)
    {
        var ids = new SortedSet<long>();
        foreach (var id in widened)
            if (recomputed.TryGetValue(id, out var now) && (!before.TryGetValue(id, out var was) || was != now)) ids.Add(id);
        return ids.ToList();
    }
}

/// <summary>What an owned element's digest reads beyond the element itself (REAUD-006); Other = only its own state.</summary>
public enum OwnedDigestKind { Other, Grid, Schedule, View, MultiReferenceAnnotation, Viewport, ScheduleInstance, Dimension, Tag, Rebar }
