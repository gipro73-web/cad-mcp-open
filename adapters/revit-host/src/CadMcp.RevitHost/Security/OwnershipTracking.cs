using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.DB.Structure;
using CadMcp.Host.Core;

namespace CadMcp.RevitHost;

/// <summary>
/// Revit side of the ownership index (STABILIZATION-01 S4, AUD-009, ADR-S4-4). The mode is fixed per Revit process by
/// CADMCP_OWNERSHIP_INDEX (on — default; verify — proof mode; off — the full pass, fallback; any other value: off). The
/// index is advanced by every DocumentChanged of
/// a document and dropped on DocumentClosing (both subscribed by HostRuntime for every build); OpContext.Tx records the
/// state at the end of each successful host transaction and drops it on any failure.
/// </summary>
internal static class OwnershipTracking
{
    public static readonly OwnershipIndexMode Mode =
        OwnershipIndexRules.ParseMode(Environment.GetEnvironmentVariable("CADMCP_OWNERSHIP_INDEX"));

    public static readonly OwnershipIndex<Document> Index = new((a, b) => a.Equals(b));

    public static void OnDocumentChanged(object? sender, DocumentChangedEventArgs e)
    {
        try { Index.Changed(e.GetDocument()); }
        catch (Exception ex)
        {
            Index.Poison("DocumentChanged handler failed: " + ex.GetType().Name);
            HostLog.Write("ownership index disabled (change not attributable): " + ex);
        }
        // S4 evidence: which operations reached the handler (committed, undone, redone, rolled back)
        string op;
        try { op = e.Operation.ToString(); } catch (Exception) { op = "unknown"; }
        PerfCounters.Count("document_changed." + op);
    }

    public static void OnDocumentClosing(object? sender, DocumentClosingEventArgs e)
    {
        PerfCounters.Count("document_closing");
        try { Index.Forget(e.Document); }
        catch (Exception ex)
        {
            Index.Poison("DocumentClosing handler failed: " + ex.GetType().Name);
            HostLog.Write("ownership index disabled (closing not handled): " + ex);
        }
    }

    /// <summary>
    /// Ownership state after a host transaction from the state before it and the transaction's own changes: every stamped
    /// element that was added or modified is digested again, and so is every owned element whose digest reads another
    /// element the transaction touched — grids (always, see below), views (owned elements hidden in them, when owned
    /// elements were added or deleted), multi-rebar annotations (their dimension and tag), viewports and schedule
    /// instances (their view), dimensions and tags (the elements they reference), rebar (their host). Recomputing more
    /// than needed is harmless; an element missed here would keep its old state, and verify mode counts every such case.
    /// Returns null when the derived tag-parameter set changed (bind): the caller takes the full pass.
    ///
    /// Grids (STABILIZATION-01 S5, b22 regression on 552635f): a grid's head and view-specific extents in a view are
    /// stored by Revit in a per-view element without category ("ExtentElem", not the grid, not the view), and only that
    /// element is reported as modified. The S4 rule "grids when an owned plan view was touched" missed it: the grid kept
    /// its old digest, was not refreshed and the next host write to it was refused as a manual edit (8 of 106 calls of
    /// the b22 sheet). Every owned grid is now digested again after every host transaction (owned grids x owned plan
    /// views; grids are few), as the full pass did.
    ///
    /// POST-STAB-FIX-01 (REAUD-006): the same class of hidden dependency is closed conservatively for the other digests
    /// that read state outside the element (<see cref="OwnershipIndexRules.Dependant"/>): viewports and schedule
    /// instances always; views also after a view template, graphics style or filter element changed; dimensions, tags,
    /// multi-reference annotations and rebar also after an existing element type was edited. <paramref name="caught"/>
    /// lists the elements only the wider rules digested again and whose state changed — what the S4/S5 rules would have
    /// left stale (host.status counter ownership_index.reaud006_caught, ids in host.log).
    /// </summary>
    public static Dictionary<long, bool>? IncrementalAfter(Document doc, IReadOnlyDictionary<long, bool> before,
        HashSet<Guid> derivedBefore, (long[] Added, long[] Modified, long[] Deleted) delta, DigestContext passAfter, out List<long> caught)
    {
        using var perf = PerfCounters.Time("ownership.incremental_after");
        caught = new List<long>();
        if (!passAfter.Derived.SetEquals(derivedBefore)) return null;
        var touched = delta.Added.Concat(delta.Modified).ToHashSet();
        var added = delta.Added.ToHashSet();
        var deleted = delta.Deleted.ToHashSet();
        var touchedOrDeleted = new HashSet<long>(touched); touchedOrDeleted.UnionWith(deleted);
        var gone = new List<long>(delta.Deleted);
        var recompute = new HashSet<long>();
        var ownedHideableAddedOrDeleted = delta.Deleted.Any(before.ContainsKey);
        bool typeEdited = false, viewSettingsChanged = false;
        foreach (var id in touched)
        {
            var e = doc.GetElement(new ElementId(id));
            if (e == null) continue;
            // REAUD-006: changes that move state read by the digests of other owned elements (stamped or not)
            if (e is ElementType && !added.Contains(id)) typeEdited = true;
            if (e is GraphicsStyle or FilterElement || (e is View { IsTemplate: true } && !added.Contains(id))) viewSettingsChanged = true;
            if (!Ownership.HasStamp(e)) { gone.Add(id); continue; }
            recompute.Add(id);
            if (!before.ContainsKey(id) && e is not View && e is not ElementType) ownedHideableAddedOrDeleted = true;
        }
        var widened = new List<long>();
        foreach (var e in passAfter.Owned)
        {
            var id = e.Id.Value;
            if (recompute.Contains(id)) continue;
            bool dependant, s5Rule;
            try
            {
                OwnedDigestKind kind;
                (kind, s5Rule) = e switch
                {
                    Grid => (OwnedDigestKind.Grid, true),   // view-specific state lives in ExtentElem, see the summary
                    ViewSchedule => (OwnedDigestKind.Schedule, false),
                    View { IsTemplate: false } => (OwnedDigestKind.View, ownedHideableAddedOrDeleted),
                    MultiReferenceAnnotation m => (OwnedDigestKind.MultiReferenceAnnotation,
                        touchedOrDeleted.Contains(m.DimensionId.Value) || touchedOrDeleted.Contains(m.TagId.Value)),
                    Viewport vp => (OwnedDigestKind.Viewport, touched.Contains(vp.ViewId.Value)),
                    ScheduleSheetInstance si => (OwnedDigestKind.ScheduleInstance, touched.Contains(si.ScheduleId.Value)),
                    Dimension d => (OwnedDigestKind.Dimension, References(d).Any(touchedOrDeleted.Contains)),
                    IndependentTag t => (OwnedDigestKind.Tag, t.GetTaggedLocalElementIds().Any(x => touchedOrDeleted.Contains(x.Value))),
                    Rebar r => (OwnedDigestKind.Rebar, touched.Contains(r.GetHostId().Value)),
                    _ => (OwnedDigestKind.Other, false),
                };
                dependant = OwnershipIndexRules.Dependant(kind, s5Rule, typeEdited, viewSettingsChanged);
            }
            catch (Exception)
            {
                dependant = s5Rule = true;   // dependencies unknown: digest it again
            }
            if (!dependant) continue;
            recompute.Add(id);
            if (!s5Rule) widened.Add(id);
        }
        var fresh = new Dictionary<long, bool>();
        foreach (var id in recompute)
        {
            var e = doc.GetElement(new ElementId(id));
            var st = e == null ? null : Ownership.Read(e, passAfter);
            if (st != null && (string?)st["owner"] == Ownership.Owner) fresh[id] = (bool?)st["digest_matches"] == true;
            else gone.Add(id);
        }
        PerfCounters.Count("ownership.incremental_recomputed", fresh.Count);
        PerfCounters.Count("ownership.incremental_widened", widened.Count);
        caught = OwnershipIndexRules.CaughtByWiderRules(widened, before, fresh);
        return OwnershipIndexRules.Merge(before, gone, fresh);
    }

    private static IEnumerable<long> References(Dimension d)
    {
        var refs = d.References;
        if (refs == null) yield break;
        foreach (Reference r in refs)
            if (r?.ElementId is { } id && id != ElementId.InvalidElementId) yield return id.Value;
    }
}
