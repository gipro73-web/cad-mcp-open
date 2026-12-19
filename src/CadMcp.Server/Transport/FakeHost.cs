using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CadMcp.Host.Core;
using CadMcp.Server.Catalog;

namespace CadMcp.Server.Transport;

/// <summary>
/// In-process fake host mirroring core/cadmcp/fake_host.py for offline contract tests on any OS.
/// Reuses <see cref="OperationCatalog"/>, <see cref="BuildProfile"/>, <see cref="CanonicalJson"/>,
/// <see cref="Protocol"/>, and <see cref="ErrorCodes"/> directly from <c>CadMcp.Host.Core</c>.
/// </summary>
public sealed class FakeHost : IHostTransport
{
    public const string DocId = "00000000000000000000000000000001";
    public const int TemplateLevelId = 101;

    public static readonly IReadOnlySet<string> Implemented = new HashSet<string>(StringComparer.Ordinal)
    {
        "host.status",
        "doc.list",
        "op.status",
        "element.get",
        "model.create_level",
        "model.set_instance_params",
    };

    private readonly object _sync = new();
    private readonly BuildProfile _profile;
    private readonly Dictionary<string, JsonObject> _receipts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Op, JsonObject Args)> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _levels = new(StringComparer.Ordinal)
    {
        ["Этаж 1"] = 0.0,
    };
    private readonly Dictionary<int, FakeElement> _elements = new()
    {
        [TemplateLevelId] = new FakeElement(
            Name: "Этаж 1",
            Category: "levels",
            Owned: false,
            Edited: false,
            Params: new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["Комментарии"] = JsonValue.Create("") }),
    };
    private readonly List<RecordedCall> _calls = [];

    public bool WriteEnabled { get; }
    public string Build { get; }
    public HashSet<int> TaskArea { get; }

    public IReadOnlyList<RecordedCall> Calls
    {
        get { lock (_sync) return _calls.ToArray(); }
    }

    public IReadOnlyDictionary<string, double> Levels
    {
        get { lock (_sync) return new Dictionary<string, double>(_levels, StringComparer.Ordinal); }
    }

    public FakeHost(bool writeEnabled = true, string build = "all", IEnumerable<int>? taskArea = null)
    {
        _profile = ToolCatalog.ProfileForToolset(build);
        WriteEnabled = writeEnabled;
        Build = build;
        TaskArea = taskArea is null ? [] : [.. taskArea];
    }

    public void ManualEdit(int elementId, IDictionary<string, JsonNode?> parameters)
    {
        lock (_sync)
        {
            var e = _elements[elementId];
            foreach (var (k, v) in parameters)
                e.Params[k] = v?.DeepClone();
            e.Edited = true;
        }
    }

    public JsonNode? GetElementParam(int elementId, string paramName)
    {
        lock (_sync)
        {
            return _elements[elementId].Params[paramName]?.DeepClone();
        }
    }

    public void CompletePending()
    {
        lock (_sync)
        {
            foreach (var (key, (op, args)) in _pending.ToArray())
            {
                _pending.Remove(key);
                var receipt = _receipts[key];
                try
                {
                    var res = Execute(op, args);
                    receipt["status"] = "committed";
                    receipt["result"] = res;
                }
                catch (RefusedException ex)
                {
                    receipt["status"] = "failed";
                    receipt["error"] = new JsonObject
                    {
                        ["code"] = ex.Code,
                        ["message"] = ex.Message,
                    };
                }
            }
        }
    }

    public Task<JsonObject> RequestAsync(
        string op,
        JsonObject args,
        string? idempotencyKey = null,
        string? expectedDocumentId = null,
        int? timeoutMs = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Request(op, args, idempotencyKey, expectedDocumentId, timeoutMs));
    }

    public JsonObject Request(
        string op,
        JsonObject args,
        string? idempotencyKey = null,
        string? expectedDocumentId = null,
        int? timeoutMs = null)
    {
        // Normalize to JsonElement-backed nodes matching real wire JSON deserialization.
        args = (JsonObject)JsonNode.Parse(args.ToJsonString(PipeHostClient.WireJsonOptions))!;
        lock (_sync)
        {
            var rid = Guid.NewGuid().ToString("N");
            _calls.Add(new RecordedCall(op, (JsonObject)args.DeepClone(), idempotencyKey, expectedDocumentId));

            JsonObject Fail(string code, string msg, JsonObject? receipt = null, JsonObject? details = null)
            {
                var err = new JsonObject
                {
                    ["code"] = code,
                    ["message"] = msg,
                    ["retryable"] = false,
                };
                if (details is not null)
                    err["details"] = details.DeepClone();
                return new JsonObject
                {
                    ["v"] = Protocol.Version,
                    ["id"] = rid,
                    ["ok"] = false,
                    ["error"] = err,
                    ["receipt"] = receipt?.DeepClone(),
                };
            }

            JsonObject Ok(JsonNode? result, JsonObject? receipt = null)
            {
                var resp = new JsonObject
                {
                    ["v"] = Protocol.Version,
                    ["id"] = rid,
                    ["ok"] = true,
                    ["result"] = result?.DeepClone(),
                };
                if (receipt is not null)
                    resp["receipt"] = receipt.DeepClone();
                return resp;
            }

            var entry = OperationCatalog.All.FirstOrDefault(o => string.Equals(o.Name, op, StringComparison.Ordinal));
            if (entry is null || !_profile.Exposes(entry))
                return Fail(ErrorCodes.UnknownOperation, $"Operation '{op}' is not in the host allowlist of this build ({Build}).");
            if (!Implemented.Contains(op))
                return Fail(ErrorCodes.UnknownOperation, $"FakeHost does not implement {op}");

            if (op == "host.status")
            {
                JsonNode? taskAreaNode = TaskArea.Count > 0
                    ? new JsonArray(TaskArea.Order().Select(i => (JsonNode)JsonValue.Create(i)!).ToArray())
                    : null;
                return Ok(new JsonObject
                {
                    ["host"] = "FakeHost",
                    ["protocol"] = Protocol.Version,
                    ["build"] = Build,
                    ["write_policy"] = new JsonObject
                    {
                        ["write_enabled"] = WriteEnabled,
                        ["task_area"] = taskAreaNode,
                    },
                });
            }

            if (op == "doc.list")
            {
                return Ok(new JsonObject
                {
                    ["documents"] = new JsonArray(new JsonObject
                    {
                        ["document_id"] = DocId,
                        ["title"] = "QA-фикстура Ø12",
                        ["is_active"] = true,
                    }),
                });
            }

            if (op == "op.status")
            {
                var wantRid = (string?)args["request_id"];
                var wantKey = (string?)args["idempotency_key"];
                foreach (var r in _receipts.Values)
                {
                    var matchRid = wantRid is not null && string.Equals((string?)r["request_id"], wantRid, StringComparison.Ordinal);
                    var matchKey = wantKey is not null && string.Equals((string?)r["idempotency_key"], wantKey, StringComparison.Ordinal);
                    if (matchRid || matchKey)
                        return Ok(r.DeepClone());
                }
                return Fail(ErrorCodes.NotFound, "No receipt for this request id / key in this host journal.");
            }

            if (expectedDocumentId is not null && !string.Equals(expectedDocumentId, DocId, StringComparison.Ordinal))
                return Fail(ErrorCodes.DocumentChanged, "active document differs");

            if (op == "element.get")
            {
                var ids = (args["ids"] as JsonArray ?? []).Select(x => x!.GetValue<int>()).ToList();
                var found = new JsonArray();
                var missing = new JsonArray();
                foreach (var id in ids)
                {
                    if (_elements.TryGetValue(id, out var el))
                        found.Add(el.ToJson(id));
                    else
                        missing.Add(id);
                }
                return Ok(new JsonObject
                {
                    ["elements"] = found,
                    ["missing"] = missing,
                });
            }

            // Writes: document identity, write scope, idempotency journal, then execution.
            if (expectedDocumentId is null)
                return Fail(ErrorCodes.DocumentUnconfirmed, "expected_document_id required");
            if (!WriteEnabled)
                return Fail(ErrorCodes.WriteNotApproved, "policy read-only");
            if (string.IsNullOrEmpty(idempotencyKey))
                return Fail(ErrorCodes.IdempotencyKeyRequired, "key required");

            var hash = ComputeIntentHash(op, args);
            if (_receipts.TryGetValue(idempotencyKey, out var existing))
            {
                if (!string.Equals((string?)existing["intent_hash"], hash, StringComparison.Ordinal))
                {
                    return Fail(
                        ErrorCodes.IdempotencyConflict,
                        "key reused with different intent",
                        details: new JsonObject { ["original_request_id"] = existing["request_id"]?.DeepClone() });
                }

                var status = (string?)existing["status"];
                if (status == "pending")
                    return Fail(ErrorCodes.OperationPending, "The original request with this key is still executing.");

                var replayed = (JsonObject)existing.DeepClone();
                replayed["replayed"] = true;

                if (status != "committed")
                {
                    var errObj = (JsonObject)existing["error"]!;
                    return Fail((string)errObj["code"]!, "Replayed earlier failed outcome: " + (string)errObj["message"]!, replayed);
                }

                return Ok(existing["result"]?.DeepClone(), replayed);
            }

            var baseReceipt = new JsonObject
            {
                ["request_id"] = rid,
                ["idempotency_key"] = idempotencyKey,
                ["intent_hash"] = hash,
                ["op"] = op,
            };

            if (op == "model.create_level" && string.Equals((string?)args["name"], "SLOW", StringComparison.Ordinal))
            {
                var pendingRec = (JsonObject)baseReceipt.DeepClone();
                pendingRec["status"] = "pending";
                pendingRec["result"] = null;
                _receipts[idempotencyKey] = pendingRec;
                _pending[idempotencyKey] = (op, (JsonObject)args.DeepClone());
                return Fail(
                    ErrorCodes.OperationPending,
                    "still running",
                    new JsonObject
                    {
                        ["request_id"] = rid,
                        ["status"] = "pending",
                        ["idempotency_key"] = idempotencyKey,
                    });
            }

            JsonObject execRes;
            try
            {
                execRes = Execute(op, args);
            }
            catch (RefusedException ex)
            {
                var failedRec = (JsonObject)baseReceipt.DeepClone();
                failedRec["status"] = "failed";
                failedRec["error"] = new JsonObject
                {
                    ["code"] = ex.Code,
                    ["message"] = ex.Message,
                };
                _receipts[idempotencyKey] = failedRec;
                return Fail(ex.Code, ex.Message, details: ex.Details);
            }

            var committedRec = (JsonObject)baseReceipt.DeepClone();
            committedRec["status"] = "committed";
            committedRec["result"] = execRes.DeepClone();
            _receipts[idempotencyKey] = committedRec;
            return Ok(execRes, committedRec);
        }
    }

    private JsonObject Execute(string op, JsonObject args)
    {
        if (op == "model.create_level")
        {
            var name = (string)args["name"]!;
            if (_levels.ContainsKey(name))
                throw new RefusedException(ErrorCodes.NameConflict, $"Level '{name}' already exists");

            var elevNode = args["elevation_mm"]!;
            var elev = elevNode.GetValue<double>();
            _levels[name] = elev;
            var lid = 1000 + _levels.Count;
            _elements[lid] = new FakeElement(
                Name: name,
                Category: "levels",
                Owned: true,
                Edited: false,
                Params: new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["Комментарии"] = JsonValue.Create("") });

            return new JsonObject
            {
                ["level_id"] = lid,
                ["name"] = name,
                ["elevation_mm"] = elevNode.DeepClone(),
            };
        }

        // model.set_instance_params
        var eid = args["element_id"]!.GetValue<int>();
        if (!_elements.TryGetValue(eid, out var el))
            throw new RefusedException(ErrorCodes.NotFound, $"Element {eid} not found");

        var throughArea = false;
        if (!el.Owned || el.Edited)
        {
            var (code, why) = !el.Owned
                ? (ErrorCodes.NotOwned, "not created by the host")
                : (ErrorCodes.ManualEditDetected, "edited since the host wrote it");
            if (!TaskArea.Contains(eid))
            {
                var area = TaskArea.Count == 0 ? "none" : "outside";
                var hint = area == "none"
                    ? " The write scope has no task area; include the element in a task area to change it."
                    : " It is outside the task area of the write scope.";
                throw new RefusedException(
                    code,
                    $"Element {eid} is {why}." + hint,
                    new JsonObject { ["element_id"] = eid, ["task_area"] = area });
            }
            throughArea = true;
        }

        var paramObj = (JsonObject)args["params"]!;
        var unknown = paramObj.Select(kv => kv.Key).Where(k => !el.Params.ContainsKey(k)).Order(StringComparer.Ordinal).ToList();
        if (unknown.Count > 0)
            throw new RefusedException(ErrorCodes.NotFound, $"Parameters not found on element {eid}: {string.Join(", ", unknown)}");

        foreach (var (k, v) in paramObj)
        {
            if (v is JsonObject vo)
                el.Params[k] = (vo.TryGetPropertyValue("value", out var vv) ? vv : vo["key"])?.DeepClone();
            else
                el.Params[k] = v?.DeepClone();
        }

        var paramsJson = new JsonObject();
        foreach (var (k, v) in el.Params)
            paramsJson[k] = v?.DeepClone();

        return new JsonObject
        {
            ["element_id"] = eid,
            ["params"] = paramsJson,
            ["changed_through_area"] = throughArea,
        };
    }

    private static string ComputeIntentHash(string op, JsonObject args)
    {
        // Reuse Host.Core CanonicalJson for deterministic key ordering and numeric normalization.
        var envelope = JsonNode.Parse(new JsonObject
        {
            ["op"] = op,
            ["args"] = args.DeepClone(),
        }.ToJsonString(PipeHostClient.WireJsonOptions));
        var canonical = CanonicalJson.Serialize(envelope);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    public void Dispose() { }

    public sealed record RecordedCall(string Op, JsonObject Args, string? Key, string? Doc);

    private sealed class FakeElement(
        string Name,
        string Category,
        bool Owned,
        bool Edited,
        Dictionary<string, JsonNode?> Params)
    {
        public string Name { get; } = Name;
        public string Category { get; } = Category;
        public bool Owned { get; } = Owned;
        public bool Edited { get; set; } = Edited;
        public Dictionary<string, JsonNode?> Params { get; } = Params;

        public JsonObject ToJson(int id)
        {
            var p = new JsonObject();
            foreach (var (k, v) in Params)
                p[k] = v?.DeepClone();
            return new JsonObject
            {
                ["id"] = id,
                ["name"] = Name,
                ["category"] = Category,
                ["owned"] = Owned,
                ["edited"] = Edited,
                ["params"] = p,
            };
        }
    }

    private sealed class RefusedException(string code, string message, JsonObject? details = null) : Exception(message)
    {
        public string Code { get; } = code;
        public JsonObject? Details { get; } = details;
    }
}
