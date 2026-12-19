using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using Autodesk.Revit.DB.Structure;
using CadMcp.Host.Core;

namespace CadMcp.RevitHost;

/// <summary>
/// Dynamic model updater (optional registration): keeps derived tag parameters equal to native values in the
/// transaction that changed the rebar or bar type. Acts only on documents with a tag parameter map, only on rebar in the
/// map's scope, only where an unexpired operator scope allows model.sync_tag_parameters (otherwise it writes nothing and
/// the values go stale until sync — the ledger then tells a native change from a manual edit). A direct edit of a
/// derived parameter by the engineer is a manual override: recorded in the map and kept. Edits made while the host is
/// writing THE SAME document (HostWriteContext) are the host's own and are not overrides.
/// S1 (AUD-011/022): errors are counted per document, logged with the stack trace and stay UNRESOLVED (blocking the
/// host's release gate in params.tag_status) until a full model.sync_tag_parameters recomputes every value; the
/// clear_impossible / write_failed counters are DISTINCT pending (element, parameter) pairs, so a second invocation in
/// the same transaction does not double them; document state and triggers are dropped when the document closes.
/// </summary>
internal sealed class TagParamUpdater : IUpdater
{
    public static readonly Guid UpdaterGuid = new("6f0c2a8e-3b1d-4c61-9a57-cad0c0de0011");
    public static long Executions, ExecutionsWithoutEffect, Writes, Clears, SkippedNoScope, OverridesRecorded, Errors;
    private static string? _lastError;
    private static AddInId? _addIn;
    private static readonly List<DocState> Docs = new();
    private readonly UpdaterId _id;

    private sealed class DocState
    {
        public readonly Document Doc;
        public DocState(Document d) { Doc = d; }
        public HashSet<(Guid, string)> Triggers = new();
        public long Executions, Errors, ErrorsUnresolved;
        public string? LastError;
        public readonly HashSet<(long, Guid)> ClearImpossible = new(), WriteFailed = new();
#if CADMCP_TEST_BUILD
        /// <summary>test.tag_param_updater (test builds only, AUD-023): switches of THIS document — suspension, and fail_next
        /// (the next N executions throw inside Execute, as a defect would: counted, logged, unresolved, blocking the gate).</summary>
        public bool SuspendedByTest;
        public int FailNext;
#endif
    }

    public TagParamUpdater(AddInId addInId) { _id = new UpdaterId(addInId, UpdaterGuid); }

    private static DocState State(Document doc)
    {
        lock (Docs)
        {
            var s = Docs.FirstOrDefault(x => x.Doc.Equals(doc));
            if (s == null) Docs.Add(s = new DocState(doc));
            return s;
        }
    }

    public static void Register(AddInId addInId)
    {
        _addIn = addInId;
        var u = new TagParamUpdater(addInId);
        if (UpdaterRegistry.IsUpdaterRegistered(u._id)) return;
        UpdaterRegistry.RegisterUpdater(u, true);
        UpdaterRegistry.AddTrigger(u._id, new ElementClassFilter(typeof(Rebar)), Element.GetChangeTypeAny());
        UpdaterRegistry.AddTrigger(u._id, new ElementClassFilter(typeof(Rebar)), Element.GetChangeTypeElementAddition());
        UpdaterRegistry.AddTrigger(u._id, new ElementClassFilter(typeof(RebarBarType)), Element.GetChangeTypeAny());
        UpdaterRegistry.AddTrigger(u._id, new ElementClassFilter(typeof(RebarBarType)), Element.GetChangeTypeElementAddition());
    }

    /// <summary>Document-specific triggers on the derived parameters themselves, so that a direct edit by the engineer
    /// can be told apart (UpdaterData.IsChangeTriggered). Brought in line with the map after bind (retired GUIDs lose
    /// their trigger) and when a document is opened.</summary>
    public static void SyncDocumentTriggers(Document doc)
    {
        if (_addIn == null) return;
        var map = TagParamMap.Read(doc, withLedger: false);
        var id = new UpdaterId(_addIn, UpdaterGuid);
        var want = new HashSet<(Guid, string)>();
        foreach (var e in map?.Entries ?? new List<TagParamEntry>())
            if (SharedParameterElement.Lookup(doc, e.Guid) != null) want.Add((e.Guid, e.Binding));
        var st = State(doc);
        if (st.Triggers.SetEquals(want)) return;
        UpdaterRegistry.RemoveDocumentTriggers(id, doc);
        foreach (var (g, binding) in want)
        {
            var spe = SharedParameterElement.Lookup(doc, g)!;
            var cls = binding == "type" ? typeof(RebarBarType) : typeof(Rebar);
            UpdaterRegistry.AddTrigger(id, doc, new ElementClassFilter(cls), Element.GetChangeTypeParameter(spe.Id));
        }
        st.Triggers = want;
    }

    /// <summary>DocumentClosing: drop the document's state (Revit drops its document triggers with the document).</summary>
    public static void ForgetDocument(Document doc)
    {
        lock (Docs) Docs.RemoveAll(x => x.Doc.Equals(doc));
    }

    public static void Unregister(AddInId addInId)
    {
        var id = new UpdaterId(addInId, UpdaterGuid);
        if (UpdaterRegistry.IsUpdaterRegistered(id)) UpdaterRegistry.UnregisterUpdater(id);
    }

    public static long ErrorsTotal(Document doc) => State(doc).Errors;

#if CADMCP_TEST_BUILD
    /// <summary>test.tag_param_updater (test builds, fixtures only): changes the switches of this document alone (AUD-023).</summary>
    public static void SetTestSwitches(Document doc, bool? enabled, int? failNext)
    {
        var s = State(doc);
        if (enabled is { } e) s.SuspendedByTest = !e;
        if (failNext is { } f) Interlocked.Exchange(ref s.FailNext, f);
    }

    private static bool TestSuspended(Document doc) => State(doc).SuspendedByTest;
    private static int TestFailNext(Document doc) => Volatile.Read(ref State(doc).FailNext);
#else
    private static bool TestSuspended(Document doc) => false;
    private static int TestFailNext(Document doc) => 0;
#endif
    public static long ErrorsUnresolved(Document doc) => State(doc).ErrorsUnresolved;

    /// <summary>After a full recomputation (bind / sync) without a new updater error: earlier errors are resolved.</summary>
    public static void ResolveErrors(Document doc) => State(doc).ErrorsUnresolved = 0;

    public static JsonObject Stats(Document? doc = null)
    {
        int docs;
        lock (Docs) docs = Docs.Count;
        var j = new JsonObject
        {
            ["enabled"] = doc == null || !TestSuspended(doc), ["executions"] = Interlocked.Read(ref Executions), ["executions_without_effect"] = Interlocked.Read(ref ExecutionsWithoutEffect),
            ["writes"] = Interlocked.Read(ref Writes), ["clears"] = Interlocked.Read(ref Clears),
            ["skipped_no_write_scope"] = Interlocked.Read(ref SkippedNoScope), ["overrides_recorded"] = Interlocked.Read(ref OverridesRecorded),
            ["errors"] = Interlocked.Read(ref Errors), ["last_error"] = _lastError, ["documents_tracked"] = docs,
            ["fail_next"] = doc == null ? 0 : TestFailNext(doc),
        };
        if (doc != null)
        {
            var s = State(doc);
            j["document"] = new JsonObject
            {
                ["executions"] = s.Executions, ["errors"] = s.Errors, ["errors_unresolved"] = s.ErrorsUnresolved, ["last_error"] = s.LastError,
                ["clear_impossible_pending"] = s.ClearImpossible.Count, ["write_failed_pending"] = s.WriteFailed.Count,
                ["trigger_parameters"] = s.Triggers.Count,
            };
            j["clear_impossible"] = s.ClearImpossible.Count;
            j["write_failed"] = s.WriteFailed.Count;
        }
        else
        {
            lock (Docs)
            {
                j["clear_impossible"] = Docs.Sum(x => x.ClearImpossible.Count);
                j["write_failed"] = Docs.Sum(x => x.WriteFailed.Count);
            }
        }
        return j;
    }

    public void Execute(UpdaterData data)
    {
        using var perf = PerfCounters.Time("updater.execute");
        Document? doc = null;
        try
        {
            doc = data.GetDocument();
            var map = TagParamMap.Read(doc);
            if (map == null || map.Entries.Count == 0) return;
            var st = State(doc);
#if CADMCP_TEST_BUILD
            if (st.SuspendedByTest) return;
#endif
            Interlocked.Increment(ref Executions);
            st.Executions++;
#if CADMCP_TEST_BUILD
            if (Volatile.Read(ref st.FailNext) > 0 && Interlocked.Decrement(ref st.FailNext) >= 0)
                throw new InvalidOperationException("injected updater failure (test.tag_param_updater fail_next)");
#endif
            try { WritePolicy.Load().Authorize("model.sync_tag_parameters", doc.PathName, doc.CreationGUID.ToString("D"), DateTimeOffset.UtcNow); }
            catch (HostError)
            {
                Interlocked.Increment(ref SkippedNoScope);
                return;      // no operator write scope for this document: nothing is written (the ledger detects edits later)
            }
            var hostWriting = HostWriteContext.IsActive(doc);
            var pids = map.Entries.ToDictionary(e => e.Guid, e => SharedParameterElement.Lookup(doc, e.Guid)?.Id);
            var effect = false;
            var modified = data.GetModifiedElementIds();
            foreach (var id in modified.Concat(data.GetAddedElementIds()))
            {
                var el = doc.GetElement(id);
                if (el is not (Rebar or RebarBarType)) continue;
                if (el is Rebar r0 && !TagParamCompute.InScope(r0, map.Scope)) continue;
                if (!hostWriting && modified.Contains(id))
                    foreach (var e in map.Entries.Where(x => (x.Binding == "type") == (el is RebarBarType)))
                        if (pids[e.Guid] is { } pid && data.IsChangeTriggered(id, Element.GetChangeTypeParameter(pid))
                            && map.AddOverride(id.Value, e.Guid, "updater_direct_edit"))
                            Interlocked.Increment(ref OverridesRecorded);
                var outs = el is Rebar r ? TagParamCompute.ApplyRebar(doc, r, map, true) : TagParamCompute.ApplyType(el, map, true);
                st.ClearImpossible.RemoveWhere(k => k.Item1 == id.Value);
                st.WriteFailed.RemoveWhere(k => k.Item1 == id.Value);
                foreach (var o in outs)
                    switch (o.Result)
                    {
                        case WriteResult.Written: Interlocked.Increment(ref Writes); effect = true; break;
                        case WriteResult.Cleared: Interlocked.Increment(ref Clears); effect = true; break;
                        case WriteResult.ClearImpossible: st.ClearImpossible.Add((id.Value, o.Entry.Guid)); break;
                        case WriteResult.WriteFailed or WriteResult.ReadOnly or WriteResult.MissingParameter: st.WriteFailed.Add((id.Value, o.Entry.Guid)); break;
                        case WriteResult.ManualEdit: Interlocked.Increment(ref OverridesRecorded); break;
                    }
            }
            if (map.NeedsWrite) { TagParamMap.Write(doc, map); effect = true; }
            if (!effect) Interlocked.Increment(ref ExecutionsWithoutEffect);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref Errors);
            var msg = DateTime.UtcNow.ToString("o") + " " + ex.GetType().Name + ": " + ex.Message;
            _lastError = msg;
            if (doc != null)
            {
                var st = State(doc);
                st.Errors++;
                st.ErrorsUnresolved++;
                st.LastError = msg;
            }
            HostLog.Write("tag parameter updater error: " + ex);
        }
    }

    public UpdaterId GetUpdaterId() => _id;
    public ChangePriority GetChangePriority() => ChangePriority.Structure;
    public string GetUpdaterName() => "CadMcp tag parameters";
    public string GetAdditionalInformation() =>
        "Keeps shared parameters read by rebar tags equal to native rebar values (CadMcp host, KR-06). Optional.";
}
