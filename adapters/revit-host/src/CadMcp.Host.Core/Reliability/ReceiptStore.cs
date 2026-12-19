using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace CadMcp.Host.Core;

/// <summary>
/// Idempotent operation receipts, crash-aware and shared safely by several Revit processes (audit IA-06).
///
/// A write is identified by its idempotency key and bound to the canonical intent hash (operation + arguments +
/// persistent document fingerprint). Protocol, all under one cross-process mutex per journal file:
///   1. Begin: re-read lines other processes appended (Sync), then
///      - same key + same hash, final receipt     -> Replay (no re-execution);
///      - same key + different hash               -> Conflict (refused);
///      - same key, intent still open, owner alive -> Pending (executing in this or another process);
///      - same key, intent open, owner gone or no
///        longer executing it                       -> InDoubt: the process may have committed in Revit and died
///                                                     (or failed to write the receipt) — the host must reconcile
///                                                     against the document before anything is re-executed;
///      - new key, or a key whose last record is restartable (reconciliation proved the earlier attempt not applied,
///        or superseded a repeat-safe one) -> an "intent" line (status pending, owner pid + process start time) is
///        appended and flushed to disk BEFORE the Revit transaction runs -> Started.
///   2. Complete appends the final receipt; Release appends "released" for a request that never executed; Abandon only
///      drops the local in-flight mark of one request (its durable intent stays open on disk -> InDoubt later).
/// The journal is append-only JSONL; the last line per key wins; a torn last line is ignored.
/// </summary>
public sealed class ReceiptStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, JsonObject> _byKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonObject> _byRequest = new(StringComparer.Ordinal);
    /// <summary>Keys executing in THIS process, with the request id that holds each (AUD-006).</summary>
    private readonly Dictionary<string, string> _localInflight = new(StringComparer.Ordinal);
    private readonly string? _journalPath;
    private readonly Mutex? _mutex;
    private readonly int _pid;
    private readonly string _processStart;
    private readonly Func<int, string?, bool> _isAlive;
    private long _offset;
    private string _carry = "";

    public enum BeginOutcome { Started, Replay, Pending, Conflict, InDoubt }

    /// <summary>Test seam (unit tests only): an exception returned here is thrown before a line is appended.</summary>
    internal Func<JsonObject, Exception?>? AppendFault { get; set; }

    public ReceiptStore(string? journalPath, int? pid = null, string? processStart = null, Func<int, string?, bool>? isAlive = null)
    {
        _journalPath = journalPath;
        using (var me = Process.GetCurrentProcess())
        {
            _pid = pid ?? me.Id;
            _processStart = processStart ?? me.StartTime.ToUniversalTime().ToString("o");
        }
        _isAlive = isAlive ?? DefaultIsAlive;
        if (journalPath != null)
        {
            var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(journalPath).ToUpperInvariant())))[..32];
            _mutex = new Mutex(false, @"Local\CadMcp.Receipts." + id);
            WithLock(Sync);
        }
    }

    /// <summary>A pid is alive when a process with that id exists and (if recorded) has the same start time.</summary>
    public static bool DefaultIsAlive(int pid, string? start)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited) return false;
            return start == null || p.StartTime.ToUniversalTime().ToString("o") == start;
        }
        catch { return false; }
    }

    private T WithLock<T>(Func<T> f)
    {
        lock (_gate)
        {
            if (_mutex == null) return f();
            try { _mutex.WaitOne(); }
            catch (AbandonedMutexException) { /* previous owner died; the journal is append-only, we own it now */ }
            try { return f(); }
            finally { _mutex.ReleaseMutex(); }
        }
    }

    private void WithLock(Action a) => WithLock(() => { a(); return 0; });

    /// <summary>Read lines appended since the last sync (by this or another process).</summary>
    private void Sync()
    {
        if (_journalPath == null || !File.Exists(_journalPath)) return;
        using var fs = new FileStream(_journalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length < _offset) { _offset = 0; _carry = ""; _byKey.Clear(); _byRequest.Clear(); }
        fs.Seek(_offset, SeekOrigin.Begin);
        using var sr = new StreamReader(fs, new UTF8Encoding(false));
        var text = _carry + sr.ReadToEnd();
        _offset = fs.Length;
        var lines = text.Split('\n');
        _carry = text.EndsWith('\n') ? "" : lines[^1];
        foreach (var line in lines.Take(lines.Length - 1)) Apply(line);
    }

    private void Apply(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        try
        {
            var r = JsonNode.Parse(line)!.AsObject();
            var key = (string?)r["idempotency_key"];
            var rid = (string?)r["request_id"];
            if ((string?)r["status"] == ReceiptStatus.Released)
            {
                if (key != null && _byKey.TryGetValue(key, out var cur) && (string?)cur["request_id"] == rid) _byKey.Remove(key);
                return;
            }
            if (key != null) _byKey[key] = r;
            if (rid != null) _byRequest[rid] = r;
        }
        catch { /* a torn or foreign line must not block startup */ }
    }

    private void Append(JsonObject r)
    {
        if (AppendFault?.Invoke(r) is { } fault) throw fault;
        if (_journalPath == null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_journalPath)!);
        using var fs = new FileStream(_journalPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        var bytes = new UTF8Encoding(false).GetBytes(r.ToJsonString() + "\n");
        fs.Write(bytes, 0, bytes.Length);
        fs.Flush(true);          // durable before the Revit transaction starts
        _offset = fs.Length;     // our own line is already applied in memory
    }

    private void DropLocal(string key, string? requestId)
    {
        if (requestId != null && _localInflight.TryGetValue(key, out var holder) && holder == requestId) _localInflight.Remove(key);
    }

    /// <summary>Reserve a key for execution (durably), or classify the existing record.</summary>
    public BeginOutcome Begin(string key, string intentHash, JsonObject pendingReceipt, out JsonObject receipt)
    {
        JsonObject? outReceipt = null;
        var outcome = WithLock(() =>
        {
            Sync();
            // a reconciled intent proven not applied in the document (or a superseded repeat-safe one) may run afresh
            if (_byKey.TryGetValue(key, out var existing) && !ReceiptStatus.Restartable((string?)existing["status"]))
            {
                outReceipt = (JsonObject)existing.DeepClone();
                if (!string.Equals((string?)existing["intent_hash"], intentHash, StringComparison.Ordinal)) return BeginOutcome.Conflict;
                if ((string?)existing["status"] != ReceiptStatus.Pending) return BeginOutcome.Replay;
                var opid = (int?)existing["owner_pid"] ?? -1;
                var ostart = (string?)existing["owner_process_start"];
                if (opid == _pid && ostart == _processStart)
                    return _localInflight.TryGetValue(key, out var holder) && holder == (string?)existing["request_id"]
                        ? BeginOutcome.Pending : BeginOutcome.InDoubt;
                return _isAlive(opid, ostart) ? BeginOutcome.Pending : BeginOutcome.InDoubt;
            }
            var intent = (JsonObject)pendingReceipt.DeepClone();
            intent["status"] = ReceiptStatus.Pending;
            intent["idempotency_key"] = key;
            intent["intent_hash"] = intentHash;
            intent["owner_pid"] = _pid;
            intent["owner_process_start"] = _processStart;
            intent["intent_utc"] = DateTimeOffset.UtcNow.ToString("o");
            Append(intent);
            var rid = (string)intent["request_id"]!;
            _byKey[key] = intent;
            _byRequest[rid] = intent;
            _localInflight[key] = rid;
            outReceipt = intent;
            return BeginOutcome.Started;
        });
        receipt = outReceipt!;
        return outcome;
    }

    /// <summary>Release a reservation whose request never executed (safe to retry).</summary>
    public void Release(string key, string requestId) => WithLock(() =>
    {
        Sync();
        if (_byKey.TryGetValue(key, out var r) && (string?)r["request_id"] == requestId && (string?)r["status"] == ReceiptStatus.Pending)
        {
            Append(new JsonObject { ["request_id"] = requestId, ["idempotency_key"] = key, ["status"] = ReceiptStatus.Released, ["utc"] = DateTimeOffset.UtcNow.ToString("o") });
            _byKey.Remove(key);
            _byRequest.Remove(requestId);
        }
        DropLocal(key, requestId);
    });

    /// <summary>
    /// Append the final receipt (committed, rolled back, recovered, outcome unknown ...). On an I/O failure nothing changes
    /// in memory and the exception propagates: the caller must <see cref="Abandon"/> the request.
    /// </summary>
    public void Complete(JsonObject receipt) => WithLock(() =>
    {
        Sync();
        var key = (string?)receipt["idempotency_key"];
        var rid = (string?)receipt["request_id"];
        Append(receipt);
        if (key != null) { _byKey[key] = receipt; DropLocal(key, rid); }
        if (rid != null) _byRequest[rid] = receipt;
    });

    /// <summary>
    /// The request no longer executes in this process: drop its local in-flight mark without writing. A durable intent
    /// that was never completed stays open on disk and is reconciled (InDoubt) by the next attempt with this key.
    /// Only the request that holds the mark can drop it.
    /// </summary>
    public void Abandon(string key, string requestId) => WithLock(() => DropLocal(key, requestId));

    /// <summary>Whether <paramref name="key"/> is executing in this process (diagnostics and tests).</summary>
    public bool IsLocallyInflight(string key) => WithLock(() => _localInflight.ContainsKey(key));

    public JsonObject? Find(string? requestId, string? key) => WithLock(() =>
    {
        Sync();
        if (requestId != null && _byRequest.TryGetValue(requestId, out var r)) return (JsonObject?)r.DeepClone();
        if (key != null && _byKey.TryGetValue(key, out var k)) return (JsonObject?)k.DeepClone();
        return null;
    });
}
