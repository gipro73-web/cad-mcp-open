using System.Text.Json.Nodes;

namespace CadMcp.Host.Core;

/// <summary>Receipt statuses (journal and wire). A key's last record decides what a replay with that key does.</summary>
public static class ReceiptStatus
{
    /// <summary>Durable intent written before execution; the outcome is not recorded yet.</summary>
    public const string Pending = "pending";
    /// <summary>Reservation withdrawn; the request never executed.</summary>
    public const string Released = "released";
    /// <summary>Refused before execution (policy, document guard, key conflict). Returned, never journaled for a key.</summary>
    public const string NotStarted = "not_started";
    public const string Committed = "committed";
    /// <summary>The operation failed and every transaction it started is proven rolled back; nothing it did persists.</summary>
    public const string RolledBack = "rolled_back";
    /// <summary>The operation failed after at least one of its effects was committed; the rest did not happen.</summary>
    public const string PartiallyCommitted = "partially_committed";
    /// <summary>Whether (part of) the operation persisted cannot be proven. Blocking for the key.</summary>
    public const string OutcomeUnknown = "outcome_unknown";
    /// <summary>In-doubt attempt reconciled: its stamped elements exist, it committed.</summary>
    public const string RecoveredCommitted = "recovered_committed";
    /// <summary>In-doubt attempt reconciled: proven not applied (create-only, no stamped element); may run afresh.</summary>
    public const string AbandonedNotApplied = "abandoned_not_applied";
    /// <summary>In-doubt repeat-safe attempt (save/export) superseded by a new execution under the same key.</summary>
    public const string SupersededRepeatSafe = "superseded_repeat_safe";

    /// <summary>Records after which the same key may execute afresh.</summary>
    public static bool Restartable(string? status) => status is AbandonedNotApplied or SupersededRepeatSafe;
}

/// <summary>Named fault-injection points of a write; honoured only by test builds of the Revit host (AUD-006).</summary>
public static class FaultPoints
{
    public const string BeforeRun = "before_run";
    public const string AfterRun = "after_run";
    public const string ReceiptIo = "receipt_io";
    public const string FailureReceiptIo = "failure_receipt_io";
}

/// <summary>
/// What a write attempt has provably done (AUD-006): units of work (transaction groups, raw transactions, effects outside
/// transactions such as a save or a file export) with the end state the host could actually prove. An uncertain unit
/// makes the whole failed attempt OUTCOME_UNKNOWN — never "rolled back".
/// </summary>
public sealed class EffectLedger
{
    private readonly List<JsonObject> _units = new();
    private readonly Dictionary<string, int> _open = new(StringComparer.Ordinal);
    private int _committed, _unproven;

    public bool AnyCommitted => _committed > 0;
    public bool AnyUnproven => _unproven > 0 || _open.Values.Any(v => v > 0);

    public void Committed(string unit) { _committed++; _units.Add(Unit(unit, "committed")); }
    public void RolledBack(string unit) => _units.Add(Unit(unit, "rolled_back"));
    public void Unproven(string unit, string why) { _unproven++; _units.Add(Unit(unit, "unproven", why)); }

    /// <summary>An effect outside Revit transactions starts; until <see cref="EndExternal"/> it is unproven.</summary>
    public void BeginExternal(string unit)
    {
        _open[unit] = _open.GetValueOrDefault(unit) + 1;
        _units.Add(Unit(unit, "started"));
    }

    /// <summary>The external effect finished; <paramref name="applied"/> = whether it now exists (file written, document saved).</summary>
    public void EndExternal(string unit, bool applied)
    {
        if (_open.GetValueOrDefault(unit) <= 0) throw new InvalidOperationException($"External effect '{unit}' was not started.");
        _open[unit]--;
        if (applied) Committed(unit);
        else _units.Add(Unit(unit, "not_applied"));
    }

    /// <summary>Status of an attempt that ended with an exception.</summary>
    public string StatusAfterFailure() =>
        AnyUnproven ? ReceiptStatus.OutcomeUnknown : AnyCommitted ? ReceiptStatus.PartiallyCommitted : ReceiptStatus.RolledBack;

    public JsonArray ToJson() => new(_units.Select(u => (JsonNode)u.DeepClone()).ToArray());

    private static JsonObject Unit(string unit, string state, string? why = null)
    {
        var o = new JsonObject { ["unit"] = unit, ["state"] = state };
        if (why != null) o["why"] = why;
        return o;
    }
}

/// <summary>One write execution as seen by <see cref="WriteLifecycle"/> (the Revit host adapts its OpContext).</summary>
public interface IWriteAttempt
{
    EffectLedger Effects { get; }
    /// <summary>Run the operation; may throw anything.</summary>
    JsonNode? Run();
    /// <summary>Receipt for this attempt with the given status (transactions, changes, warnings, effects).</summary>
    JsonObject Receipt(string status, JsonNode? result);
}

/// <summary>
/// Write lifecycle after the key was reserved (<see cref="ReceiptStore.BeginOutcome.Started"/>), AUD-006:
///  - every exception of the operation — <see cref="HostError"/> or any other — ends in a final receipt whose status is
///    what the effect ledger proves (rolled_back / partially_committed / outcome_unknown), never an assumed rollback;
///  - a receipt that cannot be written leaves the durable intent open (the next attempt with the key reconciles it) and
///    answers RECEIPT_WRITE_FAILED with the status that could not be recorded;
///  - whatever happens, the request's local in-flight mark is dropped, so the key is never stuck in OPERATION_PENDING;
///  - nothing is retried here, and never under a new key.
/// </summary>
public static class WriteLifecycle
{
    public static bool IsJournalFailure(Exception e) => e is IOException or UnauthorizedAccessException;

    public static JsonObject Execute(ReceiptStore store, string key, string requestId, string intentHash, IWriteAttempt attempt,
                                     Action<string>? fault = null, Action<string>? log = null)
    {
        try
        {
            JsonNode? result;
            try
            {
                fault?.Invoke(FaultPoints.BeforeRun);
                result = attempt.Run();
                fault?.Invoke(FaultPoints.AfterRun);
            }
            catch (Exception ex)
            {
                return Failed(store, key, requestId, intentHash, attempt, ex, fault, log);
            }
            var receipt = SafeReceipt(attempt, key, requestId, intentHash, ReceiptStatus.Committed, result, log);
            try
            {
                fault?.Invoke(FaultPoints.ReceiptIo);
                store.Complete(receipt);
            }
            catch (Exception io) when (IsJournalFailure(io))
            {
                log?.Invoke("receipt write failed after commit: " + io);
                return Protocol.Fail(requestId, new HostError(ErrorCodes.ReceiptWriteFailed,
                    "The operation committed in Revit but its receipt could not be written. Replay with the same idempotency_key to reconcile; do not use a new key.",
                    new JsonObject { ["request_id"] = requestId, ["committed"] = true, ["status"] = ReceiptStatus.Committed }), receipt);
            }
            return Protocol.Ok(requestId, result, receipt);
        }
        finally
        {
            // the request no longer executes: drop the local mark (no-op after Complete); an uncompleted durable intent stays
            store.Abandon(key, requestId);
        }
    }

    private static JsonObject Failed(ReceiptStore store, string key, string requestId, string intentHash, IWriteAttempt attempt, Exception ex,
                                     Action<string>? fault, Action<string>? log)
    {
        var status = attempt.Effects.StatusAfterFailure();
        var err = ex as HostError ?? new HostError(ErrorCodes.RevitApiError, ex.GetType().Name + ": " + ex.Message,
            new JsonObject { ["exception_type"] = ex.GetType().FullName });
        if (ex is not HostError) log?.Invoke("operation exception (" + status + "): " + ex);
        var receipt = SafeReceipt(attempt, key, requestId, intentHash, status, null, log);
        receipt["error"] = err.ToJson();
        try
        {
            fault?.Invoke(FaultPoints.FailureReceiptIo);
            store.Complete(receipt);
        }
        catch (Exception io) when (IsJournalFailure(io))
        {
            log?.Invoke("receipt write failed after a failed operation: " + io);
            return Protocol.Fail(requestId, new HostError(ErrorCodes.ReceiptWriteFailed,
                $"The operation failed ({err.Code}, outcome {status}) and its receipt could not be written. Replay with the same idempotency_key to reconcile; do not use a new key.",
                new JsonObject { ["request_id"] = requestId, ["committed"] = status != ReceiptStatus.RolledBack, ["status"] = status, ["error"] = err.ToJson() }), receipt);
        }
        return Protocol.Fail(requestId, err, receipt);
    }

    private static JsonObject SafeReceipt(IWriteAttempt attempt, string key, string requestId, string intentHash, string status, JsonNode? result, Action<string>? log)
    {
        JsonObject r;
        try { r = attempt.Receipt(status, result); }
        catch (Exception e)
        {
            log?.Invoke("receipt build failed: " + e);
            r = new JsonObject { ["status"] = status, ["result"] = result?.DeepClone(), ["receipt_build_error"] = e.GetType().Name + ": " + e.Message };
        }
        r["request_id"] = requestId;
        r["idempotency_key"] = key;
        r["intent_hash"] = intentHash;   // a replay must match the intent, never turn into a conflict
        r["status"] = status;
        r["effects"] = attempt.Effects.ToJson();
        return r;
    }
}

public enum ReconcileVerdict { RecoveredCommitted, ProvenNotApplied, RepeatSafe, UnknownOtherDocument, UnknownStampedNotCreateOnly, UnknownModifying,
    UnknownUnverifiedStamps }

/// <summary>Elements carrying an in-doubt request's stamp: identity-bound (stamp v4 of this very element) and the rest
/// (stamp copied to another element, or a legacy stamp without element identity) — ADR-S2-3, S1-L4.</summary>
public sealed record StampedElements(IReadOnlyCollection<long> Verified, IReadOnlyCollection<long> Unverified)
{
    public static readonly StampedElements None = new(Array.Empty<long>(), Array.Empty<long>());
}

/// <summary>
/// Reconciliation of an in-doubt key (intent journaled, outcome lost) against the active document (IA-06, AUD-014),
/// driven only by the operation's declared <see cref="ReconcilePolicy"/>.
/// </summary>
public static class Reconciliation
{
    public static ReconcileVerdict Decide(ReconcilePolicy policy, bool sameDocument, int stamped) => Decide(policy, sameDocument, stamped, 0);

    /// <summary>
    /// Only identity-bound stamps prove what the request created (S1-L4): a copied or legacy stamp alone is neither proof of
    /// commit nor of non-application — the outcome stays unknown (blocking) for every policy.
    /// </summary>
    public static ReconcileVerdict Decide(ReconcilePolicy policy, bool sameDocument, int verified, int unverified)
    {
        if (!sameDocument) return ReconcileVerdict.UnknownOtherDocument;
        if (verified > 0) return policy == ReconcilePolicy.CreateOnly ? ReconcileVerdict.RecoveredCommitted : ReconcileVerdict.UnknownStampedNotCreateOnly;
        if (unverified > 0) return ReconcileVerdict.UnknownUnverifiedStamps;
        return policy switch
        {
            ReconcilePolicy.CreateOnly => ReconcileVerdict.ProvenNotApplied,
            ReconcilePolicy.RepeatSafe => ReconcileVerdict.RepeatSafe,
            _ => ReconcileVerdict.UnknownModifying,
        };
    }

    /// <summary>
    /// Returns the response to send, or null when the earlier attempt is proven not applied (or superseded, repeat-safe)
    /// and the operation may run afresh under the same key. <paramref name="stampedBy"/> lists elements stamped by a request id.
    /// </summary>
    public static JsonObject? Run(ReceiptStore store, OpInfo op, string key, string requestId, JsonObject intentRec, string intent,
                                  string fingerprint, Func<string, IReadOnlyCollection<long>> stampedBy) =>
        Run(store, op, key, requestId, intentRec, intent, fingerprint, rid => new StampedElements(stampedBy(rid), Array.Empty<long>()));

    public static JsonObject? Run(ReceiptStore store, OpInfo op, string key, string requestId, JsonObject intentRec, string intent,
                                  string fingerprint, Func<string, StampedElements> stampedBy)
    {
        var oldRid = (string?)intentRec["request_id"] ?? "";
        var same = string.Equals((string?)intentRec["document_fingerprint"], fingerprint, StringComparison.Ordinal);
        var found = same ? stampedBy(oldRid) : StampedElements.None;
        var stamped = found.Verified;
        var verdict = Decide(op.Reconcile, same, found.Verified.Count, found.Unverified.Count);
        static JsonNode IdArray(IEnumerable<long> ids) => new JsonArray(ids.OrderBy(i => i).Select(i => (JsonNode)JsonValue.Create(i)!).ToArray());
        JsonNode Ids() => IdArray(stamped);

        JsonObject Final(string status, JsonNode? result, string? reason)
        {
            var r = new JsonObject
            {
                ["request_id"] = oldRid, ["idempotency_key"] = key, ["op"] = op.Name, ["status"] = status,
                ["intent_hash"] = intent, ["document_fingerprint"] = fingerprint, ["reconciled_by_request"] = requestId,
                ["reconciled_utc"] = DateTimeOffset.UtcNow.ToString("o"), ["reconcile_policy"] = op.Reconcile.ToString(),
                ["reconcile_verdict"] = verdict.ToString(), ["result"] = result?.DeepClone(),
            };
            if (reason != null) r["reason"] = reason;
            try { store.Complete(r); }
            catch (Exception e) when (WriteLifecycle.IsJournalFailure(e))
            {
                throw new HostError(ErrorCodes.ReceiptWriteFailed,
                    "The in-doubt attempt with this key could not be reconciled durably (journal not writable); nothing was executed. Retry later with the same key.",
                    new JsonObject { ["verdict"] = verdict.ToString() }, retryable: true);
            }
            return r;
        }

        switch (verdict)
        {
            case ReconcileVerdict.RecoveredCommitted:
            {
                var res = new JsonObject { ["recovered"] = true, ["element_ids"] = Ids() };
                var r = Final(ReceiptStatus.RecoveredCommitted, res, null);
                r["replayed"] = true;
                return Protocol.Ok(requestId, res, r);
            }
            case ReconcileVerdict.ProvenNotApplied:
                Final(ReceiptStatus.AbandonedNotApplied, null, "create-only operation and no element stamped by the in-doubt request exists in the document");
                return null;
            case ReconcileVerdict.RepeatSafe:
                Final(ReceiptStatus.SupersededRepeatSafe, null, "repeat-safe operation (save / export): the earlier attempt's effect is not provable from the document; it is executed again under the same key");
                return null;
        }
        var (reason, message) = verdict switch
        {
            ReconcileVerdict.UnknownOtherDocument => ("the in-doubt intent belongs to another document",
                "The earlier attempt with this key belongs to another document and cannot be reconciled here. Blocking."),
            ReconcileVerdict.UnknownUnverifiedStamps => ("elements carry the in-doubt request's stamp, but none is proven to be an element the request created (stamp copied to another element, or a legacy stamp without element identity)",
                "Elements carry the earlier attempt's ownership stamp, but a copied or legacy stamp proves neither that the attempt applied nor that it did not; "
                + "the engineer must inspect the model. Blocking: this key will keep returning OUTCOME_UNKNOWN."),
            ReconcileVerdict.UnknownStampedNotCreateOnly => ("elements stamped by the in-doubt request exist, but the operation also modifies existing elements",
                "The earlier attempt with this key applied at least partly (stamped elements exist) and this operation modifies existing elements; "
                + "the engineer must inspect the model. Blocking: this key will keep returning OUTCOME_UNKNOWN."),
            _ => ("modifying operation: the document cannot prove whether it applied",
                "The earlier attempt with this key may or may not have applied (crash or lost receipt) and this operation modifies existing elements; "
                + "the engineer must inspect the model. Blocking: this key will keep returning OUTCOME_UNKNOWN."),
        };
        var u = Final(ReceiptStatus.OutcomeUnknown, null, reason);
        if (stamped.Count > 0) u["element_ids"] = Ids();
        if (found.Unverified.Count > 0) u["unverified_stamp_element_ids"] = IdArray(found.Unverified);
        return Protocol.Fail(requestId, new HostError(ErrorCodes.OutcomeUnknown, message), u);
    }
}
