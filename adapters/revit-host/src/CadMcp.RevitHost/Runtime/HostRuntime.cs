// Execution model (one ExternalEvent, a FIFO queue, one live command per Execute, re-raise while
// work remains) follows the design of BIMwright rvt-mcp v2.5.2 McpEventHandler (Apache-2.0).
// Implementation written for cad-mcp-core.
using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CadMcp.Host.Core;
using CadMcp.Host.Core.Lifecycle;

namespace CadMcp.RevitHost;

internal sealed class Session
{
    public bool Open;
    public string? Client;
    public readonly string Id = Guid.NewGuid().ToString("N");
}

internal sealed class WorkItem
{
    public readonly JsonObject Request;
    public readonly OpInfo Op;
    public readonly JsonObject Args;
    public readonly string RequestId;
    public readonly string? Key;
    public readonly DateTimeOffset Enqueued = DateTimeOffset.UtcNow;
    private int _state; // 0 queued, 1 running, 2 done, 3 cancelled
    private readonly ManualResetEventSlim _done = new(false);
    public JsonObject? Response;

    public WorkItem(JsonObject request, OpInfo op, JsonObject args, string requestId, string? key)
    {
        Request = request; Op = op; Args = args; RequestId = requestId; Key = key;
    }

    public bool TryStart() => Interlocked.CompareExchange(ref _state, 1, 0) == 0;
    public bool TryCancelQueued() => Interlocked.CompareExchange(ref _state, 3, 0) == 0;
    public string State => Volatile.Read(ref _state) switch { 0 => "queued", 1 => "running", 2 => "done", _ => "cancelled" };
    public bool Wait(int ms) => _done.Wait(ms);

    public void Complete(JsonObject response)
    {
        Response = response;
        Volatile.Write(ref _state, 2);
        _done.Set();
    }
}

internal sealed class HostRuntime : IExternalEventHandler
{
    public const string HostVersion = "0.1.0";
    private readonly ConcurrentQueue<WorkItem> _queue = new();
    private readonly ConcurrentQueue<Action<UIApplication>> _lifecycleQueue = new();
    private readonly ConcurrentDictionary<string, WorkItem> _inflight = new(StringComparer.Ordinal);
    private readonly LifecycleQueueLatch _lifecycleLatch = new();
    private readonly ExternalEvent _event;
    private readonly PipeServer _pipe;
    private readonly string _revitVersion;
    private readonly string _revitBuild;
    internal readonly ReceiptStore Receipts;
    internal readonly ChangeCapture Changes = new();
    public string PipeName { get; }

    public HostRuntime(UIControlledApplication uic)
    {
        _event = ExternalEvent.Create(this);
        _revitVersion = uic.ControlledApplication.VersionNumber;
        _revitBuild = uic.ControlledApplication.VersionBuild;
        Receipts = new ReceiptStore(Path.Combine(HostPaths.Root, "receipts.jsonl"));
        uic.ControlledApplication.DocumentChanged += Changes.OnDocumentChanged;
        // S4 (ADR-S4-4): every change of a document invalidates its ownership index; closing drops it (all builds, all modes)
        uic.ControlledApplication.DocumentChanged += OwnershipTracking.OnDocumentChanged;
        uic.ControlledApplication.DocumentClosing += OwnershipTracking.OnDocumentClosing;
        PipeName = Protocol.PipePrefix + Environment.ProcessId;
        _pipe = new PipeServer(PipeName, this);
    }

    public void Start() => _pipe.Start();
    public void Stop() => _pipe.Stop();
    public string GetName() => "CadMcp.RevitHost";

    /// <summary>Schedules an operator-launched lifecycle action on the serialized Revit UI ExternalEvent queue (DM-05 Part C).</summary>
    internal void EnqueueLifecycleAction(Action<UIApplication> action)
    {
        _lifecycleQueue.Enqueue(action);
        _event.Raise();
    }

    /// <summary>
    /// Atomically blocks new MCP requests from entering the queue during final shutdown check and exit posting (DM05-OBS-03).
    /// </summary>
    internal bool TryBeginLifecycleEvaluation() => _lifecycleLatch.TryBeginEvaluation();
    internal void CancelLifecycleEvaluation() => _lifecycleLatch.CancelEvaluation();
    internal void MarkLifecycleExitPosted() => _lifecycleLatch.MarkExitPosted();
    internal bool HasQueuedRequests => !_queue.IsEmpty;

    // ---------------------------------------------------------------- pipe threads
    public JsonObject Handle(JsonObject req, Session session)
    {
        var id = (string?)req["id"] ?? Guid.NewGuid().ToString("N");
        try
        {
            if ((int?)req["v"] != Protocol.Version)
                throw new HostError(ErrorCodes.ProtocolMismatch, $"Protocol v{Protocol.Version} required.");
            var opName = (string?)req["op"];
            var op = Ops.Registry.Get(opName);   // only what this build exposes (AUD-012)
            var args = req["args"] as JsonObject ?? new JsonObject();
            if (!session.Open && op.Name != "session.open")
                throw new HostError(ErrorCodes.SessionRequired, "Call session.open first on this connection.");

            switch (op.Name)
            {
                case "session.open":
                    if ((int?)args["protocol"] != Protocol.Version)
                        throw new HostError(ErrorCodes.ProtocolMismatch, $"Client protocol must be {Protocol.Version}.");
                    session.Open = true;
                    session.Client = (string?)args["client"];
                    return Protocol.Ok(id, new JsonObject
                    {
                        ["session_id"] = session.Id,
                        ["protocol"] = Protocol.Version,
                        ["host"] = Status(),
                        ["operations"] = Ops.Registry.ToJson(),
                    });
                case "host.status":
                    return Protocol.Ok(id, Status());
                case "op.status":
                    var rid = (string?)args["request_id"];
                    if (rid != null && _inflight.TryGetValue(rid, out var wi) && wi.State is "queued" or "running")
                        return Protocol.Ok(id, new JsonObject { ["request_id"] = rid, ["status"] = wi.State });
                    var found = Receipts.Find(rid, (string?)args["idempotency_key"] ?? (string?)req["idempotency_key"]);
                    if (found == null) throw new HostError(ErrorCodes.NotFound, "No receipt for this request id / key in this host journal.");
                    return Protocol.Ok(id, found);
            }

            if (_lifecycleLatch.IsBlockingNewWork && op.Name != "host.status" && op.Name != "op.status")
                throw new HostError("HOST_SHUTTING_DOWN", "Host is executing graceful lifecycle shutdown; refusing new requests.");

            string? key = null;
            if (op.Kind == OpKind.Write)
            {
                key = (string?)req["idempotency_key"];
                if (string.IsNullOrWhiteSpace(key) || key.Length > 128)
                    throw new HostError(ErrorCodes.IdempotencyKeyRequired, "Writes require an idempotency_key (1-128 chars).");
            }
            var timeout = Math.Clamp((int?)req["timeout_ms"] ?? Protocol.DefaultTimeoutMs, 1, Protocol.MaxTimeoutMs);
            var item = new WorkItem(req, op, args, id, key);
            _inflight[id] = item;
            _queue.Enqueue(item);
            if (_lifecycleLatch.IsBlockingNewWork && item.TryCancelQueued())
            {
                _inflight.TryRemove(id, out _);
                throw new HostError("HOST_SHUTTING_DOWN", "Host entered graceful lifecycle shutdown before request started; nothing was executed.");
            }
            _event.Raise();
            if (item.Wait(timeout))
            {
                _inflight.TryRemove(id, out _);
                return item.Response!;
            }
            if (item.TryCancelQueued())
            {
                _inflight.TryRemove(id, out _);
                throw new HostError(ErrorCodes.TimeoutQueued,
                    "Timed out before Revit started the request; nothing was executed. Safe to retry with the same key.", retryable: true);
            }
            return Protocol.Fail(id, new HostError(ErrorCodes.OperationPending,
                "Revit is still executing this request. Do not retry blindly; poll op.status with request_id.",
                new JsonObject { ["request_id"] = id, ["state"] = item.State }),
                new JsonObject { ["request_id"] = id, ["status"] = "pending", ["idempotency_key"] = key });
        }
        catch (HostError e)
        {
            return Protocol.Fail(id, e);
        }
        catch (Exception e)
        {
            return Protocol.Fail(id, new HostError(ErrorCodes.BadRequest, e.Message));
        }
    }

    private JsonObject Status() => new()
    {
        ["host"] = "CadMcp.RevitHost",
        ["host_version"] = HostVersion,
        ["protocol"] = Protocol.Version,
        ["pid"] = Environment.ProcessId,
        ["revit_version"] = _revitVersion,
        ["revit_build"] = _revitBuild,
        ["queue_length"] = _queue.Count,
        ["write_policy"] = WritePolicy.Load().Summary(),
        ["test_faults_compiled"] = TestFaultsCompiled,
        ["build"] = BuildJson(),
        ["transport"] = "local named pipe, current-user ACL, network denied, no on-disk secret",
        ["perf"] = PerfCounters.StatusJson(),   // S4 measurements (AUD-009): counters, timings, process memory
        ["ownership_index"] = OwnershipTracking.Index.ToJson(OwnershipTracking.Mode),   // ADR-S4-4
    };

    // ---------------------------------------------------------------- Revit UI thread
    public void Execute(UIApplication app)
    {
        if (!_queue.TryDequeue(out var item))
        {
            if (_lifecycleQueue.TryDequeue(out var lifecycleAction))
            {
                try { lifecycleAction(app); }
                catch (Exception ex) { HostLog.Write("lifecycle action crash: " + ex); }
                finally
                {
                    if (!_queue.IsEmpty || !_lifecycleQueue.IsEmpty) _event.Raise();
                }
            }
            return;
        }
        try
        {
            if (!item.TryStart()) return; // cancelled while queued
            item.Complete(Dispatch(app, item));
        }
        catch (Exception ex)
        {
            HostLog.Write("dispatch crash: " + ex);
            // last resort: a request that reached the journal never keeps its key locally "executing" (AUD-006)
            if (item.Key != null) Receipts.Abandon(item.Key, item.RequestId);
            item.Complete(Protocol.Fail(item.RequestId, new HostError(ErrorCodes.RevitApiError, ex.GetType().Name + ": " + ex.Message)));
        }
        finally
        {
            // a request that outlived its caller's timeout is answered by op.status from the journal; no stale entry stays
            _inflight.TryRemove(item.RequestId, out _);
            if (!_queue.IsEmpty || !_lifecycleQueue.IsEmpty) _event.Raise();
        }
    }

    private JsonObject Dispatch(UIApplication app, WorkItem item)
    {
        if (_lifecycleLatch.IsBlockingNewWork)
        {
            return Protocol.Fail(item.RequestId,
                new HostError("HOST_SHUTTING_DOWN", "Host is in graceful lifecycle shutdown; request was not executed."));
        }
        var target = DocumentTargetGuard.Capture(app);
        var doc = app.ActiveUIDocument?.Document;
        var started = DateTimeOffset.UtcNow;
        using var perf = PerfCounters.Time("request." + item.Op.Name);
        try
        {
            if (item.Op.NeedsDocument)
            {
                if (doc == null) throw new HostError(ErrorCodes.NoDocument, "No active document in Revit.");
                var expected = (string?)item.Request["expected_document_id"];
                var token = (string?)target["document_id"];
                if (item.Op.Kind == OpKind.Write && string.IsNullOrEmpty(expected))
                    throw new HostError(ErrorCodes.DocumentUnconfirmed, "Writes require expected_document_id from doc.list.");
                if (!string.IsNullOrEmpty(expected) && !string.Equals(expected, token, StringComparison.Ordinal))
                    throw new HostError(ErrorCodes.DocumentChanged,
                        "The active document differs from expected_document_id; nothing was executed.",
                        new JsonObject { ["active_document_title"] = doc.Title });
            }

            if (item.Op.Stability == OpStability.TestOnly) RequireTestSession(item.Op, doc);

            if (item.Op.Kind == OpKind.Read)
            {
                var ctxR = new OpContext(app, doc, item, this, null);
                var result = Ops.Run(item.Op.Name, ctxR);
                return Protocol.Ok(item.RequestId, result, Receipt(item, target, "read_ok", started, null, ctxR));
            }

            // ---- write path: policy (inside Revit), worksharing, idempotency, transaction
            var policy = WritePolicy.Load();
            var scope = policy.Authorize(item.Op.Name, doc!.PathName, doc.CreationGUID.ToString("D"), DateTimeOffset.UtcNow);
            if (doc.IsWorkshared) throw new HostError(ErrorCodes.Unsupported, "Workshared documents are out of scope in v0.");
            var fingerprint = DocumentTargetGuard.Fingerprint(doc);
            var intent = CanonicalJson.IntentHash(item.Op.Name, item.Args, fingerprint);
            var pending = Receipt(item, target, ReceiptStatus.Pending, started, null, null);
            pending["intent_hash"] = intent;
            pending["document_fingerprint"] = fingerprint;
            pending["scope_approved_by"] = scope.ApprovedBy;
            ReceiptStore.BeginOutcome begin;
            JsonObject existing;
            try { begin = Receipts.Begin(item.Key!, intent, pending, out existing); }
            catch (Exception io) when (WriteLifecycle.IsJournalFailure(io)) { throw JournalUnavailable(item, io); }
            if (begin == ReceiptStore.BeginOutcome.InDoubt)
            {
                // reconciliation is driven only by the operation's declared policy (AUD-014), never by its name
                var resolved = Reconciliation.Run(Receipts, item.Op, item.Key!, item.RequestId, existing, intent, fingerprint,
                    rid => Ownership.CreatedByRequest(doc!, rid));   // only identity-bound stamps prove a result (S1-L4)
                if (resolved != null) return resolved;
                try { begin = Receipts.Begin(item.Key!, intent, pending, out existing); }   // proven not applied / superseded
                catch (Exception io) when (WriteLifecycle.IsJournalFailure(io)) { throw JournalUnavailable(item, io); }
            }
            switch (begin)
            {
                case ReceiptStore.BeginOutcome.InDoubt:
                    throw new HostError(ErrorCodes.OutcomeUnknown, "The earlier attempt with this key is in doubt and could not be reconciled.");
                case ReceiptStore.BeginOutcome.Conflict:
                    throw new HostError(ErrorCodes.IdempotencyConflict,
                        "This idempotency_key was already used with a different operation, arguments or document. Nothing was executed.",
                        new JsonObject { ["original_request_id"] = (string?)existing["request_id"] });
                case ReceiptStore.BeginOutcome.Pending:
                    throw new HostError(ErrorCodes.OperationPending, "The original request with this key is still executing.");
                case ReceiptStore.BeginOutcome.Replay:
                    existing["replayed"] = true;
                    var st0 = (string?)existing["status"];
                    if (st0 is ReceiptStatus.Committed or ReceiptStatus.RecoveredCommitted)
                        return Protocol.Ok(item.RequestId, existing["result"]?.DeepClone(), existing);
                    if (st0 == ReceiptStatus.OutcomeUnknown)
                        return Protocol.Fail(item.RequestId, new HostError(ErrorCodes.OutcomeUnknown,
                            "Replayed: the earlier attempt with this key is in doubt and could not be reconciled (" + (string?)existing["reason"]
                            + "). Blocking until the engineer has inspected the model."), existing);
                    return Protocol.Fail(item.RequestId, new HostError((string?)existing["error"]?["code"] ?? "FAILED",
                        "Replayed earlier failed outcome (" + st0 + "): " + (string?)existing["error"]?["message"]), existing);
            }

            var attempt = new HostWriteAttempt(new OpContext(app, doc, item, this, intent, scope.Area,
                annotationGuard: !TestFaultNamed("annotation_guard_off", policy, doc, item.Key)), target, started, intent, fingerprint, scope.ApprovedBy);
            return WriteLifecycle.Execute(Receipts, item.Key!, item.RequestId, intent, attempt, point => TestFault(point, policy, doc, item.Key), HostLog.Write);
        }
        catch (HostError e)
        {
            return Protocol.Fail(item.RequestId, e, Receipt(item, target, ReceiptStatus.NotStarted, started, null, null));
        }
    }

    private static JsonObject BuildJson()
    {
        var j = Ops.Build.ToJson();
        j["operations_exposed"] = Ops.Registry.Operations.Count;
        j["operations_in_catalog"] = OperationCatalog.All.Count;
        return j;
    }

    /// <summary>
    /// Test-only operations (exposed by test builds alone) run only in a test session — CADMCP_TEST_FOREIGN_EDIT=1 for this
    /// Revit process — and only on a disposable fixture (a document in a fixtures folder inside an allowed policy root),
    /// whatever the handler checks itself (AUD-012/023: fixture-only and document-scoped).
    /// </summary>
    private static void RequireTestSession(OpInfo op, Document? doc)
    {
        if (Environment.GetEnvironmentVariable("CADMCP_TEST_FOREIGN_EDIT") != "1")
            throw new HostError(ErrorCodes.Unsupported, $"{op.Name} is available only in a test session (CADMCP_TEST_FOREIGN_EDIT=1).");
        if (doc == null || !Fixtures.IsFixture(doc.PathName ?? ""))
            throw new HostError(ErrorCodes.WriteNotApproved, $"{op.Name} runs only on disposable fixtures under the policy roots.");
    }

    /// <summary>The intent could not be journaled: nothing executed; a possibly written intent line is released (AUD-006).</summary>
    private HostError JournalUnavailable(WorkItem item, Exception io)
    {
        HostLog.Write("intent journal write failed: " + io);
        try { Receipts.Release(item.Key!, item.RequestId); }
        catch (Exception e) when (WriteLifecycle.IsJournalFailure(e)) { HostLog.Write("release after journal failure failed: " + e.Message); }
        return new HostError(ErrorCodes.ReceiptWriteFailed,
            "The intent could not be written to the receipt journal; nothing was executed. Retry with the same idempotency_key.",
            new JsonObject { ["request_id"] = item.RequestId, ["committed"] = false, ["status"] = ReceiptStatus.NotStarted }, retryable: true);
    }

    /// <summary>Whether this build honours CADMCP_TEST_FAULT (only test builds: -p:CadMcpTestBuild=true).</summary>
    internal const bool TestFaultsCompiled =
#if CADMCP_TEST_BUILD
        true;
#else
        false;
#endif

    /// <summary>
    /// Fault injection (CADMCP_TEST_FAULT) for reliability tests. Compiled only into test builds (CADMCP_TEST_BUILD) and
    /// honoured only for disposable fixtures under the policy roots. Values:
    ///   after_commit            — process dies after the operation committed (crash, restart, reconciliation);
    ///   exception_before_run    — non-HostError before the operation runs (nothing started: rolled_back);
    ///   exception_after_commit  — non-HostError after the operation's transactions committed (partially_committed);
    ///   receipt_io              — the committed receipt cannot be written (RECEIPT_WRITE_FAILED, intent stays open);
    ///   failure_receipt_io      — the receipt of a failed operation cannot be written.
    /// CADMCP_TEST_FAULT=by_key (S1 live checkpoint): the fault is named by the request's idempotency key
    /// ("...fault=&lt;value&gt;...") and fires only once per key (the key is recorded in test_faults_fired.txt before the
    /// fault fires), so every fault and the retry with the same key can be exercised in one Revit session: the retry runs
    /// without the fault, as after a real crash or a lost receipt.
    /// </summary>
    private static void TestFault(string point, WritePolicy policy, Document doc, string? key)
    {
#if CADMCP_TEST_BUILD
        var want = Environment.GetEnvironmentVariable("CADMCP_TEST_FAULT");
        if (string.IsNullOrEmpty(want)) return;
        var path = doc.PathName ?? "";
        if (!policy.IsDisposable(path) || path.IndexOf("\\fixtures\\", StringComparison.OrdinalIgnoreCase) < 0) return;
        var keyed = want == "by_key";
        if (keyed)
        {
            var at = (key ?? "").IndexOf("fault=", StringComparison.Ordinal);
            if (at < 0) return;
            want = key![(at + 6)..];
            var end = want.IndexOfAny(new[] { ':', ';', ' ', '|' });
            if (end >= 0) want = want[..end];
        }
        var hit = (want, point) switch
        {
            ("after_commit", FaultPoints.AfterRun) => true,
            ("exception_before_run", FaultPoints.BeforeRun) => true,
            ("exception_after_commit", FaultPoints.AfterRun) => true,
            ("receipt_io", FaultPoints.ReceiptIo) => true,
            ("failure_receipt_io", FaultPoints.FailureReceiptIo) => true,
            _ => false,
        };
        if (!hit) return;
        if (keyed)
        {
            var fired = Path.Combine(HostPaths.Root, "test_faults_fired.txt");
            if (File.Exists(fired) && File.ReadAllLines(fired).Contains(key, StringComparer.Ordinal)) return;
            Directory.CreateDirectory(HostPaths.Root);
            File.AppendAllLines(fired, new[] { key! });
        }
        HostLog.Write("test fault injected: " + want + " at " + point + (keyed ? " (key " + key + ")" : ""));
        switch (want)
        {
            case "after_commit": Environment.FailFast("CadMcp test fault after commit (CADMCP_TEST_FAULT=after_commit)"); break;
            case "exception_before_run":
            case "exception_after_commit": throw new InvalidOperationException("injected non-HostError (CADMCP_TEST_FAULT=" + want + ")");
            default: throw new IOException("injected receipt write failure (CADMCP_TEST_FAULT=" + want + ")");
        }
#endif
    }

    /// <summary>
    /// A by-key test fault that changes how one request runs instead of failing it at a point (POST-STAB-FIX-01, REAUD-007):
    /// "annotation_guard_off" runs the request with the cascade check as it was before the fix (the engineer's annotations
    /// unprotected), so a live test shows on the same fixture what the guard prevents. Same gates as
    /// <see cref="TestFault"/>: test build, CADMCP_TEST_FAULT=by_key, disposable fixture, "fault=&lt;name&gt;" in the key;
    /// the receipt says so (test_fault). Production builds always return false.
    /// </summary>
    private static bool TestFaultNamed(string name, WritePolicy policy, Document doc, string? key)
    {
#if CADMCP_TEST_BUILD
        if (Environment.GetEnvironmentVariable("CADMCP_TEST_FAULT") != "by_key") return false;
        var path = doc.PathName ?? "";
        if (!policy.IsDisposable(path) || path.IndexOf("\\fixtures\\", StringComparison.OrdinalIgnoreCase) < 0) return false;
        var at = (key ?? "").IndexOf("fault=", StringComparison.Ordinal);
        if (at < 0) return false;
        var want = key![(at + 6)..];
        var end = want.IndexOfAny(new[] { ':', ';', ' ', '|' });
        if (end >= 0) want = want[..end];
        if (want != name) return false;
        HostLog.Write("test fault injected: " + name + " (key " + key + ")");
        return true;
#else
        return false;
#endif
    }

    internal static JsonObject Receipt(WorkItem item, JsonObject target, string status, DateTimeOffset started, JsonNode? result, OpContext? ctx)
    {
        var r = new JsonObject
        {
            ["request_id"] = item.RequestId,
            ["idempotency_key"] = item.Key,
            ["op"] = item.Op.Name,
            ["status"] = status,
            ["target"] = target.DeepClone(),
            ["started_utc"] = started.ToString("o"),
            ["finished_utc"] = DateTimeOffset.UtcNow.ToString("o"),
            ["result"] = result?.DeepClone(),
        };
        if (ctx != null)
        {
            r["transactions"] = ctx.TransactionsJson();
            r["changes"] = ctx.ChangesJson();
            r["warnings"] = ctx.WarningsJson();
            r["effects"] = ctx.Effects.ToJson();
            if (ctx.Area != null) r["task_area"] = ctx.TaskAreaJson();
            if (!ctx.AnnotationGuard) r["test_fault"] = "annotation_guard_off";
        }
        return r;
    }
}

/// <summary>A write execution of the Revit host as seen by <see cref="WriteLifecycle"/>.</summary>
internal sealed class HostWriteAttempt : IWriteAttempt
{
    private readonly OpContext _ctx;
    private readonly JsonObject _target;
    private readonly DateTimeOffset _started;
    private readonly string _intent, _fingerprint;
    private readonly string? _approvedBy;

    public HostWriteAttempt(OpContext ctx, JsonObject target, DateTimeOffset started, string intent, string fingerprint, string? approvedBy)
    {
        _ctx = ctx; _target = target; _started = started; _intent = intent; _fingerprint = fingerprint; _approvedBy = approvedBy;
    }

    public EffectLedger Effects => _ctx.Effects;

    public JsonNode? Run() => Ops.Run(_ctx.Item.Op.Name, _ctx);

    public JsonObject Receipt(string status, JsonNode? result)
    {
        var r = HostRuntime.Receipt(_ctx.Item, _target, status, _started, result, _ctx);
        r["intent_hash"] = _intent;
        r["document_fingerprint"] = _fingerprint;
        r["scope_approved_by"] = _approvedBy;
        return r;
    }
}
