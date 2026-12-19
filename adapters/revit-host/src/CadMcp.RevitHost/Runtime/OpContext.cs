using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using CadMcp.Host.Core;

namespace CadMcp.RevitHost;

/// <summary>Per-request execution context on the Revit UI thread.</summary>
internal sealed class OpContext
{
    public readonly UIApplication App;
    public readonly Document? DocOrNull;
    public readonly WorkItem Item;
    public readonly HostRuntime Runtime;
    public readonly string? IntentHash;
    /// <summary>What this attempt provably did (AUD-006); decides rolled_back / partially_committed / outcome_unknown.</summary>
    public readonly EffectLedger Effects = new();
    public bool AnyCommitted => Effects.AnyCommitted;
    private readonly List<JsonObject> _tx = new();
    private readonly HashSet<long> _added = new(), _modified = new(), _deleted = new();
    private readonly List<JsonObject> _warnings = new();
    private readonly HashSet<long> _allowedNonOwned = new();
    /// <summary>Task area of the authorising write scope (ADR-S2-3); null for reads and scopes without one.</summary>
    public readonly TaskArea? Area;
    private HashSet<long>? _areaIds;
    private readonly HashSet<long> _areaChanged = new();
    /// <summary>POST-STAB-FIX-01 (REAUD-007): the engineer's drawing elements are protected from cascades. False only for
    /// one test-build request that reproduces the behaviour before the fix (test fault annotation_guard_off).</summary>
    public readonly bool AnnotationGuard;

    public OpContext(UIApplication app, Document? doc, WorkItem item, HostRuntime runtime, string? intentHash, TaskArea? area = null,
                     bool annotationGuard = true)
    {
        App = app; DocOrNull = doc; Item = item; Runtime = runtime; IntentHash = intentHash; Area = area; AnnotationGuard = annotationGuard;
    }

    /// <summary>Members of the task area in the document as it was before this operation changed anything.</summary>
    private HashSet<long> AreaIds => _areaIds ??= Area == null ? new HashSet<long>() : TaskAreaIndex.Members(Doc, Area);

    public bool InTaskArea(long id) => Area != null && AreaIds.Contains(id);

    /// <summary>
    /// The element may be changed by this operation (ADR-S2-3): either the host created it (verified stamp) and nobody
    /// edited it since — as before S2 — or it lies inside the task area of the operator's write scope, whoever created it
    /// (the engineer's elements, manual edits, copies, legacy stamps). Anything else is refused as before; the message says
    /// whether a task area exists. Elements admitted through the area are reported in the receipt.
    /// </summary>
    public void RequireModifiable(Element e, string what)
    {
        try
        {
            Ownership.RequireOwnedUnedited(e, what);
        }
        catch (HostError ex) when (ex.Code is ErrorCodes.NotOwned or ErrorCodes.ManualEditDetected)
        {
            if (InTaskArea(e.Id.Value))
            {
                _areaChanged.Add(e.Id.Value);
                _allowedNonOwned.Add(e.Id.Value);
                return;
            }
            var details = ex.Details?.DeepClone().AsObject() ?? new JsonObject();
            details["task_area"] = Area == null ? "none" : "outside";
            throw new HostError(ex.Code, ex.Message + (Area == null
                ? " The write scope has no task area; include the element in a task area to change it."
                : " It is outside the task area of the write scope."), details);
        }
    }

    public JsonObject? TaskAreaJson()
    {
        if (Area == null) return null;
        var j = Area.Summary();
        j["members"] = _areaIds?.Count;
        j["changed_through_area"] = new JsonArray(_areaChanged.OrderBy(i => i).Take(500).Select(i => (JsonNode)JsonValue.Create(i)!).ToArray());
        j["changed_through_area_count"] = _areaChanged.Count;
        j["changed_through_area_truncated"] = _areaChanged.Count > 500;
        return j;
    }

    public Document Doc => DocOrNull ?? throw new HostError(ErrorCodes.NoDocument, "No active document.");
    public JsonObject Args => Item.Args;
    public string RequestId => Item.RequestId;

    /// <summary>
    /// A non-owned model element this operation is declared to modify (e.g. Project Information for
    /// doc.set_project_info, the source family when a type is duplicated). Anything else is a cascade.
    /// </summary>
    public void AllowNonOwnedChange(Element e) => _allowedNonOwned.Add(e.Id.Value);

    /// <summary>
    /// Run <paramref name="body"/> as one undoable unit (audit IA-07):
    ///  - a TransactionGroup holds the operation transaction and the ownership-digest refresh;
    ///  - every Start/Commit status is checked and reported as it actually is (never assumed);
    ///  - errors and blocking warnings roll back; other warnings are recorded and left in the model;
    ///  - after the operation commits, its DocumentChanged delta is checked for unwanted cascades — deletion of a
    ///    non-owned model element, modification of a non-owned model element the operation did not declare, any
    ///    change to an owned element the engineer edited (its digest was stale before), and (POST-STAB-FIX-01, REAUD-007)
    ///    deletion of the engineer's drawing element or a dimension of the engineer that lost segments
    ///    (<see cref="CascadeRules"/>) — and the whole group is rolled back with CASCADE_BLOCKED if one is found;
    ///  - digests are refreshed only for owned elements that this transaction made stale (they matched before and do
    ///    not now), so host-caused changes never look like manual edits and manual edits are never laundered.
    /// </summary>
    public T Tx<T>(string name, Func<T> body)
    {
        using var perf = PerfCounters.Time("op.tx");
        var collector = new FailureCollector();
        if (Area != null) _ = AreaIds;   // task area membership is fixed before anything changes
        // S4 (AUD-009): one pass over the unchanged document before the operation (one scan, one map read). With the
        // ownership index on (ADR-S4-4) the state recorded at the end of the last host transaction replaces the pass
        // while nothing changed the document since; verify mode computes both and the full pass decides.
        var mode = OwnershipTracking.Mode;
        var passBefore = new DigestContext(Doc);
        var indexed = mode == OwnershipIndexMode.Off ? null : OwnershipTracking.Index.Valid(Doc);
        Dictionary<long, bool> before;
        if (indexed != null && mode == OwnershipIndexMode.On)
        {
            before = indexed;
            PerfCounters.Count("ownership.before_from_index");
        }
        else
        {
            before = Ownership.Snapshot(passBefore);
            if (indexed != null) NoteMismatch("before: index vs full pass", OwnershipIndexRules.Mismatches(indexed, before));
        }
        var derivedBefore = mode == OwnershipIndexMode.Off ? null : new HashSet<Guid>(passBefore.Derived);
        var staleBefore = before.Where(kv => !kv.Value).Select(kv => kv.Key).ToHashSet();
        // KR-02 (27.11.2026): digest of every manually edited owned element before the operation. Revit regenerates
        // dependent elements (a schedule recalculates when rebar is added) and reports them as modified; that is not a
        // change of the engineer's edit. Only a change of the edited element's own user-controllable state (its digest)
        // is a cascade violation.
        var staleDigest = staleBefore.ToDictionary(id => id, id => Doc.GetElement(new ElementId(id)) is { } se ? Ownership.Digest(se, passBefore) : "");
        var (modelBefore, drawingBefore) = ElementsBefore(Doc);
        using var g = new TransactionGroup(Doc, "CadMcp: " + name);
        if (g.Start() != TransactionStatus.Started)
            throw new HostError(ErrorCodes.TransactionNotCommitted, $"Transaction group '{name}' could not start.");
        using var t = new Transaction(Doc, "CadMcp: " + name);
        var opts = t.GetFailureHandlingOptions();
        opts.SetFailuresPreprocessor(collector);
        opts.SetClearAfterRollback(true);
        opts.SetForcedModalHandling(false);
        t.SetFailureHandlingOptions(opts);
        Runtime.Changes.Begin(Doc);
        var groupCommitted = false;
        // AUD-011: the whole group (body, commit with the dynamic updaters, digest refresh) is a host write to THIS document
        using var writing = HostWriteContext.Enter(Doc, Item.Op.Name);
        try
        {
            if (t.Start() != TransactionStatus.Started)
                throw new HostError(ErrorCodes.TransactionNotCommitted, $"Transaction '{name}' could not start.");
            T result;
            try
            {
                result = body();
            }
            catch
            {
                if (t.HasStarted() && !t.HasEnded()) t.RollBack();
                _tx.Add(new JsonObject { ["name"] = name, ["status"] = "RolledBack", ["failures"] = collector.ToJson() });
                throw;
            }
            var status = t.Commit();
            _tx.Add(new JsonObject { ["name"] = name, ["status"] = status.ToString(), ["failures"] = collector.ToJson() });
            foreach (var w in collector.Messages) _warnings.Add((JsonObject)w.DeepClone());
            if (status != TransactionStatus.Committed)
                throw new HostError(ErrorCodes.TransactionNotCommitted, $"Transaction '{name}' ended with status {status}.",
                    new JsonObject { ["failures"] = collector.ToJson() });
            var delta = Runtime.Changes.End();

            // one pass over the committed state: cascade check and digest refresh (the refresh changes only stamps,
            // which no digest covers)
            var passAfter = new DigestContext(Doc);
            var violations = CascadeViolations(delta, before, staleBefore, modelBefore, drawingBefore, staleDigest, passAfter);
            if (violations.Count > 0)
            {
                _tx.Add(new JsonObject { ["name"] = name, ["status"] = "GroupRolledBack", ["reason"] = "cascade", ["violations"] = violations.DeepClone() });
                throw new HostError(ErrorCodes.CascadeBlocked,
                    "The operation changed elements it must not touch (non-owned model elements, the engineer's annotations outside the task area "
                    + "or manually edited owned elements); everything was rolled back.",
                    new JsonObject { ["violations"] = violations });
            }

            // state after the operation: incremental from its own changes (index on), or the full pass (off; verify
            // computes both and the full pass decides)
            List<long> caught = new();
            var incremental = mode == OwnershipIndexMode.Off ? null
                : OwnershipTracking.IncrementalAfter(Doc, before, derivedBefore!, delta, passAfter, out caught);
            if (caught.Count > 0)
            {
                // REAUD-006 evidence: owned elements the S4/S5 rules would have left stale (see OwnershipTracking)
                PerfCounters.Count("ownership_index.reaud006_caught", caught.Count);
                HostLog.Write($"ownership index: wider rules (REAUD-006) caught {caught.Count} element(s) in {Item.Op.Name} {RequestId}: {string.Join(",", caught.Take(50))}");
            }
            Dictionary<long, bool> after;
            if (incremental != null && mode == OwnershipIndexMode.On) after = incremental;
            else
            {
                after = Ownership.Snapshot(passAfter);
                if (incremental != null) NoteMismatch("after: incremental vs full pass", OwnershipIndexRules.Mismatches(incremental, after));
            }
            var refreshed = RefreshNewlyStale(staleBefore, delta.Deleted, passAfter, after);
            var gs = g.Assimilate();
            _tx.Add(new JsonObject { ["name"] = name + " (group)", ["status"] = gs.ToString() });
            if (gs != TransactionStatus.Committed)
                throw new HostError(ErrorCodes.TransactionNotCommitted, $"Transaction group '{name}' ended with status {gs}.");
            groupCommitted = true;
            Effects.Committed(name);
            Record(delta);
            if (mode != OwnershipIndexMode.Off) RecordIndex(after, refreshed);
            return result;
        }
        catch
        {
            OwnershipTracking.Index.Invalidate(Doc);   // any failure: the next transaction takes the full pass
            if (!groupCommitted) SettleFailedGroup(g, name);
            throw;
        }
        finally
        {
            Runtime.Changes.End();
        }
    }

    /// <summary>
    /// API capability probe (KR-01): run <paramref name="body"/> inside a transaction that is ALWAYS rolled back, so
    /// nothing can persist whatever the body does; failures are collected without modal dialogs. Used only by probe
    /// operations on disposable fixtures; the outcome is the returned description, never a model change.
    /// </summary>
    public T ProbeRolledBack<T>(string name, Func<T> body)
    {
        var collector = new FailureCollector();
        using var t = new Transaction(Doc, "CadMcp probe (rolled back): " + name);
        var opts = t.GetFailureHandlingOptions();
        opts.SetFailuresPreprocessor(collector);
        opts.SetClearAfterRollback(true);
        opts.SetForcedModalHandling(false);
        t.SetFailureHandlingOptions(opts);
        if (t.Start() != TransactionStatus.Started)
            throw new HostError(ErrorCodes.TransactionNotCommitted, $"Probe transaction '{name}' could not start.");
        try
        {
            return body();
        }
        finally
        {
            var unit = "probe " + name;
            string st;
            try
            {
                if (t.HasStarted() && !t.HasEnded()) t.RollBack();
                st = t.GetStatus().ToString();
            }
            catch (Exception ex) { st = "rollback failed: " + ex.GetType().Name; }
            _tx.Add(new JsonObject { ["name"] = name, ["status"] = st + " (probe)", ["failures"] = collector.ToJson() });
            if (st == nameof(TransactionStatus.RolledBack)) Effects.RolledBack(unit);
            else
            {
                Effects.Unproven(unit, st);
                // a probe whose rollback cannot be proven must not report success
                throw new HostError(ErrorCodes.TransactionNotCommitted, $"Probe transaction '{name}' could not be proven rolled back ({st}).");
            }
        }
    }

    /// <summary>
    /// After a failure inside <see cref="Tx{T}"/>: roll the group back and record what can actually be proven. A group
    /// that cannot be proven rolled back makes the attempt OUTCOME_UNKNOWN (AUD-006).
    /// </summary>
    private void SettleFailedGroup(TransactionGroup g, string name)
    {
        try
        {
            if (g.HasStarted() && !g.HasEnded()) g.RollBack();
            var st = g.GetStatus();
            if (st == TransactionStatus.RolledBack) Effects.RolledBack(name);
            else if (st == TransactionStatus.Committed) Effects.Committed(name);
            else Effects.Unproven(name, "transaction group ended " + st);
        }
        catch (Exception ex)
        {
            Effects.Unproven(name, "group rollback failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>End state of a raw transaction outside <see cref="Tx{T}"/> (test operations only).</summary>
    public void NoteRawTransaction(string name, TransactionStatus st)
    {
        _tx.Add(new JsonObject { ["name"] = name, ["status"] = st.ToString() });
        if (st == TransactionStatus.Committed) Effects.Committed(name);
        else if (st == TransactionStatus.RolledBack) Effects.RolledBack(name);
        else Effects.Unproven(name, "transaction ended " + st);
    }

    /// <summary>REAUD-007: an engineer's drawing element as it was before the operation (whether the host owns it is
    /// decided by the ownership state, not here).</summary>
    private readonly record struct DrawingBefore(string Class, BuiltInCategory? Category, long ViewId, int Segments);

    /// <summary>
    /// The drawing elements protected from cascade deletion (POST-STAB-FIX-01, REAUD-007) — classes of the engineer's
    /// drawing work, not whole categories: tags, dimensions (and spot dimensions), text notes, multi-rebar annotations,
    /// generic annotation symbols, grids, levels, views, viewports and schedules on sheets. Detail lines, detail items and
    /// filled regions are model-category elements and were protected already.
    /// </summary>
    private static bool IsDrawingElement(Element e) => e is IndependentTag or SpatialElementTag or Dimension or TextNote
        or MultiReferenceAnnotation or AnnotationSymbol or Grid or Level or View or Viewport or ScheduleSheetInstance;

    /// <summary>One pass over every non-type element before the operation (S4): model-category ids, and (REAUD-007) the
    /// drawing elements with their dimension segments. The dimension and tag that a multi-reference annotation regenerates
    /// with its rebar set are parts of the annotation, not separate drawing work: the annotation itself is protected.</summary>
    private static (HashSet<long> Model, Dictionary<long, DrawingBefore> Drawing) ElementsBefore(Document doc)
    {
        using var perf = PerfCounters.Time("scan.model_elements");   // S4: every non-type element of the document
        var ids = new HashSet<long>();
        var drawing = new Dictionary<long, DrawingBefore>();
        var mraParts = new List<long>();
        foreach (var e in new FilteredElementCollector(doc).WhereElementIsNotElementType())
        {
            if (e.Category is { CategoryType: CategoryType.Model }) { ids.Add(e.Id.Value); continue; }
            if (!IsDrawingElement(e)) continue;
            if (e is MultiReferenceAnnotation m) { mraParts.Add(m.DimensionId.Value); mraParts.Add(m.TagId.Value); }
            drawing[e.Id.Value] = new DrawingBefore(e.GetType().Name, e.Category?.BuiltInCategory, e.OwnerViewId.Value,
                e is Dimension d ? CascadeRules.Segments(d.NumberOfSegments) : 0);
        }
        foreach (var p in mraParts) drawing.Remove(p);
        PerfCounters.Count("scan.drawing_elements", drawing.Count);
        return (ids, drawing);
    }

    private static JsonObject DrawingViolation(long id, string kind, DrawingBefore d) => new()
    {
        ["element_id"] = id, ["kind"] = kind, ["class"] = d.Class, ["category"] = d.Category?.ToString(),
        ["owner_view_id"] = d.ViewId > 0 ? d.ViewId : null,
    };

    private JsonArray CascadeViolations((long[] Added, long[] Modified, long[] Deleted) delta, Dictionary<long, bool> ownedBefore,
                                        HashSet<long> staleBefore, HashSet<long> modelBefore, Dictionary<long, DrawingBefore> drawingBefore,
                                        Dictionary<long, string> staleDigest, DigestContext passAfter)
    {
        var v = new JsonArray();
        foreach (var id in delta.Deleted)
        {
            if (InTaskArea(id)) { _areaChanged.Add(id); continue; }   // ADR-S2-3: inside the approved task
            var drawing = drawingBefore.TryGetValue(id, out var db);
            var kind = CascadeRules.Deleted(false, staleBefore.Contains(id), ownedBefore.ContainsKey(id), modelBefore.Contains(id), drawing, AnnotationGuard);
            if (kind == null) continue;
            v.Add(kind == CascadeRules.DeletedNonOwnedAnnotation ? DrawingViolation(id, kind, db) : new JsonObject { ["element_id"] = id, ["kind"] = kind });
        }
        foreach (var id in delta.Modified)
        {
            if (InTaskArea(id) && !ownedBefore.GetValueOrDefault(id)) { _areaChanged.Add(id); continue; }
            if (staleBefore.Contains(id))
            {
                // passive regeneration keeps the edited state (same digest): allowed, the edit stays protected and stale
                var now = Doc.GetElement(new ElementId(id)) is { } ee ? Ownership.Digest(ee, passAfter) : null;
                if (now == null || !staleDigest.TryGetValue(id, out var was) || now != was)
                    v.Add(new JsonObject { ["element_id"] = id, ["kind"] = "modified_manually_edited_owned" });
                continue;
            }
            if (ownedBefore.ContainsKey(id) || _allowedNonOwned.Contains(id)) continue;
            var e = Doc.GetElement(new ElementId(id));
            if (e == null) continue;
            // REAUD-007: the engineer's dimension survived but Revit dropped references the operation removed
            if (AnnotationGuard && e is Dimension dim && drawingBefore.TryGetValue(id, out var dd)
                && CascadeRules.LostReferences(dd.Segments, CascadeRules.Segments(dim.NumberOfSegments)))
            {
                var o = DrawingViolation(id, CascadeRules.NonOwnedAnnotationLostReferences, dd);
                o["segments_before"] = dd.Segments;
                o["segments_after"] = CascadeRules.Segments(dim.NumberOfSegments);
                v.Add(o);
                continue;
            }
            var isModel = e.Category is { CategoryType: CategoryType.Model };
            var isModelType = e is ElementType && e.Category is { CategoryType: CategoryType.Model };
            if (isModel || isModelType)
                v.Add(new JsonObject { ["element_id"] = id, ["kind"] = isModelType ? "modified_non_owned_model_type" : "modified_non_owned_model",
                                        ["class"] = e.GetType().Name, ["category"] = e.Category?.Name, ["name"] = e.Name });
        }
        return v;
    }

    /// <summary>Verify mode: a difference between the index or the incremental state and the full pass (the full pass
    /// decided). Counted in host.status and logged with the element ids.</summary>
    private void NoteMismatch(string where, List<long> ids)
    {
        if (ids.Count == 0) return;
        OwnershipTracking.Index.NoteMismatch(where, ids);
        PerfCounters.Count("ownership_index.verify_mismatched_elements", ids.Count);
        HostLog.Write($"ownership index verify mismatch ({where}) in {Item.Op.Name} {RequestId}: {ids.Count} element(s): {string.Join(",", ids.Take(50))}");
    }

    /// <summary>The state after a successful host transaction becomes the index of the document (refreshed elements now
    /// match). A failure here only drops the index.</summary>
    private void RecordIndex(Dictionary<long, bool> after, List<Element> refreshed)
    {
        try
        {
            foreach (var e in refreshed) after[e.Id.Value] = Ownership.IsHostCreated(e);
            OwnershipTracking.Index.Record(Doc, after);
        }
        catch (Exception ex)
        {
            OwnershipTracking.Index.Invalidate(Doc);
            HostLog.Write("ownership index not recorded: " + ex.Message);
        }
    }

    /// <summary>Refresh digests of owned elements this transaction made stale; Start/Commit statuses are checked.</summary>
    private List<Element> RefreshNewlyStale(HashSet<long> staleBefore, long[] deleted, DigestContext passAfter, Dictionary<long, bool> after)
    {
        var del = deleted.ToHashSet();
        var stale = after.Where(kv => !kv.Value && !staleBefore.Contains(kv.Key) && !del.Contains(kv.Key))
            .Select(kv => Doc.GetElement(new ElementId(kv.Key))).Where(e => e != null).Select(e => e!).ToList();
        if (stale.Count == 0) return stale;
        using var t = new Transaction(Doc, "CadMcp: refresh ownership digests");
        var st = t.Start();
        if (st != TransactionStatus.Started)
            throw new HostError(ErrorCodes.TransactionNotCommitted, $"Digest refresh could not start ({st}).");
        foreach (var e in stale) Ownership.Refresh(e, passAfter);
        var cs = t.Commit();
        _tx.Add(new JsonObject { ["name"] = "refresh ownership digests", ["status"] = cs.ToString(), ["elements"] = stale.Count });
        if (cs != TransactionStatus.Committed)
            throw new HostError(ErrorCodes.TransactionNotCommitted, $"Digest refresh ended with status {cs}; the operation was rolled back.");
        return stale;
    }

    private void Record((long[] Added, long[] Modified, long[] Deleted) delta)
    {
        foreach (var a in delta.Added) _added.Add(a);
        foreach (var m in delta.Modified) _modified.Add(m);
        foreach (var d in delta.Deleted) _deleted.Add(d);
    }

    public JsonArray TransactionsJson() => new(_tx.Select(x => (JsonNode)x.DeepClone()).ToArray());
    public JsonArray WarningsJson() => new(_warnings.Select(x => (JsonNode)x.DeepClone()).ToArray());

    public JsonObject ChangesJson()
    {
        static JsonArray Ids(IEnumerable<long> ids) => new(ids.OrderBy(i => i).Take(500).Select(i => (JsonNode)JsonValue.Create(i)!).ToArray());
        return new JsonObject
        {
            ["added"] = Ids(_added), ["modified"] = Ids(_modified), ["deleted"] = Ids(_deleted),
            ["counts"] = new JsonObject { ["added"] = _added.Count, ["modified"] = _modified.Count, ["deleted"] = _deleted.Count },
            // AUD-032: the id lists hold the first 500 ids; counts are always complete
            ["truncated"] = new JsonArray(new[] { ("added", _added.Count), ("modified", _modified.Count), ("deleted", _deleted.Count) }
                .Where(x => x.Item2 > 500).Select(x => (JsonNode)JsonValue.Create(x.Item1)!).ToArray()),
        };
    }
}

internal sealed class FailureCollector : IFailuresPreprocessor
{
    public readonly List<JsonObject> Messages = new();

    /// <summary>
    /// Warnings that are specifically justified as blocking for host writes (roll back, never keep):
    /// 9bb2e1e3-... "Rebar is placed completely outside of its host" (observed live in B1a, 2026-11-26).
    /// Every other warning is recorded in the receipt (severity, definition id, text, failing elements) and then
    /// acknowledged for this transaction, so an unattended run never waits on a modal Revit dialog (B2.3: 'Elements have
    /// duplicate "Mark" values' stopped the Weandrevit run at the second rebar set with positions in Mark). The condition
    /// itself stays in the model and is checked by the validators; nothing is globally suppressed.
    /// </summary>
    public static readonly HashSet<Guid> BlockingWarnings = new()
    {
        new Guid("9bb2e1e3-830c-40bf-ae33-18ddaf04c184"),
    };

    public FailureProcessingResult PreprocessFailures(FailuresAccessor fa)
    {
        var hasError = false;
        var acknowledge = new List<FailureMessageAccessor>();
        foreach (var m in fa.GetFailureMessages())
        {
            var sev = m.GetSeverity();
            if (sev == FailureSeverity.Error || sev == FailureSeverity.DocumentCorruption) hasError = true;
            var blocking = sev == FailureSeverity.Warning && BlockingWarnings.Contains(m.GetFailureDefinitionId().Guid);
            if (blocking) hasError = true;
            Messages.Add(new JsonObject
            {
                ["severity"] = sev.ToString(),
                ["definition_id"] = m.GetFailureDefinitionId().Guid.ToString(),
                ["text"] = m.GetDescriptionText(),
                ["elements"] = new JsonArray(m.GetFailingElementIds().Select(i => (JsonNode)JsonValue.Create(i.Value)!).ToArray()),
                ["acknowledged"] = sev == FailureSeverity.Warning && !blocking,
            });
            if (sev == FailureSeverity.Warning && !blocking) acknowledge.Add(m);
        }
        // Errors roll back the whole transaction; recorded non-blocking warnings are acknowledged (no modal dialog).
        if (hasError) return FailureProcessingResult.ProceedWithRollBack;
        foreach (var m in acknowledge) fa.DeleteWarning(m);
        return FailureProcessingResult.Continue;
    }

    public JsonArray ToJson() => new(Messages.Select(x => (JsonNode)x.DeepClone()).ToArray());
}

/// <summary>Collects DocumentChanged deltas for the transaction currently run by the host.</summary>
internal sealed class ChangeCapture
{
    private Document? _doc;
    private readonly HashSet<long> _a = new(), _m = new(), _d = new();

    public void Begin(Document doc)
    {
        _doc = doc; _a.Clear(); _m.Clear(); _d.Clear();
    }

    public (long[] Added, long[] Modified, long[] Deleted) End()
    {
        _doc = null;
        return (_a.ToArray(), _m.ToArray(), _d.ToArray());
    }

    public void OnDocumentChanged(object? sender, DocumentChangedEventArgs e)
    {
        if (_doc == null || !e.GetDocument().Equals(_doc)) return;
        foreach (var i in e.GetAddedElementIds()) _a.Add(i.Value);
        foreach (var i in e.GetModifiedElementIds()) _m.Add(i.Value);
        foreach (var i in e.GetDeletedElementIds()) _d.Add(i.Value);
    }
}
