using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CadMcp.Host.Core.Lifecycle;

namespace CadMcp.Server;

/// <summary>
/// Thin CLI bridge to <see cref="HostSessionAcceptance"/> and <see cref="ProcessCleanupPolicy"/> (DM-05.1 OBS-01 &amp; OBS-04)
/// and to <see cref="IndependentWriteProof"/> (DM-06, DM051-OBS-03).
/// Exposes zero MCP tools; lets PowerShell launchers reuse the single authoritative fail-closed C# evaluators.
/// Exit codes: 0 = passed/allowed, 1 = failed/refused, 2 = invalid usage or malformed JSON.
/// </summary>
internal static class VerifySessionCli
{
    private const string Usage =
        "Usage:\n" +
        "  CadMcp.Server verify-session --evidence <json>\n" +
        "  CadMcp.Server verify-session --cleanup-request <json>\n" +
        "  CadMcp.Server verify-session --write-proof <json>   (DM-06: independent write-persistence proof)";

    private static readonly JsonSerializerOptions WriteCompact = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static int Run(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.Error.WriteLine(Usage);
            return 0;
        }

        string? evidencePath = null;
        string? cleanupPath = null;
        string? proofPath = null;
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                var a = args[i];
                switch (a)
                {
                    case "--evidence":
                        if (i + 1 >= args.Length) throw new ArgumentException("missing value for --evidence");
                        evidencePath = args[++i];
                        break;
                    case "--cleanup-request":
                        if (i + 1 >= args.Length) throw new ArgumentException("missing value for --cleanup-request");
                        cleanupPath = args[++i];
                        break;
                    case "--write-proof":
                        if (i + 1 >= args.Length) throw new ArgumentException("missing value for --write-proof");
                        proofPath = args[++i];
                        break;
                    default:
                        throw new ArgumentException($"unrecognized option: {a}");
                }
            }

            var modes = new[] { evidencePath, cleanupPath, proofPath }.Count(p => !string.IsNullOrWhiteSpace(p));
            if (modes != 1)
                throw new ArgumentException("specify exactly one of --evidence <json>, --cleanup-request <json> or --write-proof <json>");
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            Console.Error.WriteLine(Usage);
            return 2;
        }

        try
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            if (!string.IsNullOrWhiteSpace(evidencePath))
                return RunAcceptance(evidencePath);
            if (!string.IsNullOrWhiteSpace(proofPath))
                return RunWriteProof(proofPath);
            return RunCleanup(cleanupPath!);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or ArgumentException or FormatException)
        {
            Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}");
            return 2;
        }
    }

    private static int RunAcceptance(string path)
    {
        var raw = File.ReadAllText(path, Encoding.UTF8);
        var obj = JsonNode.Parse(raw) as JsonObject
            ?? throw new InvalidDataException("Acceptance evidence root must be a JSON object.");

        string? shutJson = null;
        if (obj.TryGetPropertyValue("shutdown_result_json", out var srj) && srj is JsonValue srjv && srjv.GetValueKind() == JsonValueKind.String)
            shutJson = srjv.GetValue<string>();
        else if (obj.TryGetPropertyValue("shutdown_result_path", out var srp) && srp is JsonValue srpv && srpv.GetValueKind() == JsonValueKind.String)
        {
            var rp = srpv.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(rp) && File.Exists(rp))
                shutJson = File.ReadAllText(rp, Encoding.UTF8);
        }

        var ev = new HostSessionAcceptanceEvidence(
            ExpectedMode: ReqStr(obj, "expected_mode"),
            ExpectedSessionId: ReqStr(obj, "expected_session_id"),
            ExpectedRequestId: ReqStr(obj, "expected_request_id"),
            LaunchedPid: OptInt(obj, "launched_pid"),
            LaunchedProcessStartUtc: OptDate(obj, "launched_process_start_utc"),
            ExpectedDocumentPath: OptStr(obj, "expected_document_path") ?? "",
            ExpectedCreationGuid: OptStr(obj, "expected_creation_guid") ?? "",
            ExpectedScopeState: ReqStr(obj, "expected_scope_state"),
            ActualScopeState: ReqStr(obj, "actual_scope_state"),
            ExpectedRefusalCode: OptStr(obj, "expected_refusal_code"),
            HostHandshakeOk: ReqBool(obj, "host_handshake_ok"),
            AllBatchesPassed: ReqBool(obj, "all_batches_passed"),
            RequestPublishedUtc: ReqDate(obj, "request_published_utc"),
            ShutdownResultExists: ReqBool(obj, "shutdown_result_exists"),
            ShutdownResultLastWriteUtc: OptDate(obj, "shutdown_result_last_write_utc"),
            ShutdownResultJson: shutJson,
            ProcessStayedAliveAfterRefusal: OptBool(obj, "process_stayed_alive_after_refusal"),
            GracefulExited: ReqBool(obj, "graceful_exited"),
            EmergencyKilled: ReqBool(obj, "emergency_killed"),
            ExitCode: OptInt(obj, "exit_code"),
            ProcessStillRunningAtEnd: ReqBool(obj, "process_still_running_at_end"),
            PipeDisappeared: ReqBool(obj, "pipe_disappeared"),
            FileHandleReleased: ReqBool(obj, "file_handle_released"),
            ManifestsRestoredIdentically: ReqBool(obj, "manifests_restored_identically"),
            LiveSessionPreserved: ReqBool(obj, "live_session_preserved"),
            SourceSha256Before: OptStr(obj, "source_sha256_before") ?? "",
            SourceSha256After: OptStr(obj, "source_sha256_after") ?? "",
            DocSha256Before: OptStr(obj, "doc_sha256_before") ?? "",
            DocSha256After: OptStr(obj, "doc_sha256_after") ?? "",
            RequireIndependentWriteVerification: OptBool(obj, "require_independent_write_verification"),
            IndependentWriteVerified: OptBool(obj, "independent_write_verified"),
            CleanupRequested: OptBool(obj, "cleanup_requested"),
            CleanupSucceeded: OptBool(obj, "cleanup_succeeded"),
            CleanupCode: OptStr(obj, "cleanup_code"));

        var verdict = HostSessionAcceptance.Evaluate(ev);
        var fails = new JsonArray();
        foreach (var f in verdict.Failures) fails.Add(f);

        var outObj = new JsonObject
        {
            ["passed"] = verdict.Passed,
            ["refusal_passed"] = verdict.RefusalPassed,
            ["disposable_cleanup_verdict"] = verdict.DisposableCleanupVerdict,
            ["failures"] = fails,
        };
        Console.Out.WriteLine(outObj.ToJsonString(WriteCompact));
        return verdict.Passed ? 0 : 1;
    }

    private static int RunCleanup(string path)
    {
        var raw = File.ReadAllText(path, Encoding.UTF8);
        var obj = JsonNode.Parse(raw) as JsonObject
            ?? throw new InvalidDataException("Cleanup request root must be a JSON object.");

        var expObj = obj["expected_process"] as JsonObject
            ?? throw new ArgumentException("Missing object 'expected_process'.");
        var expProc = new ProcessIdentitySnapshot(
            ReqInt(expObj, "pid"),
            ReqDate(expObj, "start_time_utc"),
            ReqStr(expObj, "executable_path"));

        ProcessIdentitySnapshot? obsProc = null;
        if (obj.TryGetPropertyValue("observed_process", out var obsNode) && obsNode is JsonObject obsObj)
        {
            obsProc = new ProcessIdentitySnapshot(
                ReqInt(obsObj, "pid"),
                ReqDate(obsObj, "start_time_utc"),
                ReqStr(obsObj, "executable_path"));
        }

        var req = new ProcessCleanupRequest(
            AllowTestDisposableCleanup: ReqBool(obj, "allow_test_disposable_cleanup"),
            CleanupReason: OptStr(obj, "cleanup_reason"),
            ExpectedProcess: expProc,
            ObservedProcess: obsProc,
            DisposableRoot: ReqStr(obj, "disposable_root"),
            TargetDocumentPath: ReqStr(obj, "target_document_path"),
            SourceModelPath: OptStr(obj, "source_model_path"),
            HasDisposableProvenance: ReqBool(obj, "has_disposable_provenance"),
            EntireProcessTreeRequested: OptBool(obj, "entire_process_tree_requested"));

        var dec = ProcessCleanupPolicy.Evaluate(req);
        var outObj = new JsonObject
        {
            ["allowed"] = dec.Allowed,
            ["code"] = dec.Code,
            ["reason"] = dec.Reason,
        };
        Console.Out.WriteLine(outObj.ToJsonString(WriteCompact));
        return dec.Allowed ? 0 : 1;
    }

    /// <summary>
    /// DM051-OBS-03 (DM-06): independent write-persistence proof. The request names the write-session summary, the
    /// collector summary (its <c>output_path</c> is the snapshot unless <c>snapshot_path</c> is given), the expected
    /// level and the pre-write level catalog with the SHA-256 of the bytes it was read on.
    /// </summary>
    private static int RunWriteProof(string path)
    {
        var req = ReadObject(path, "Write-proof request");
        var session = ReadObject(ReqStr(req, "session_summary_path"), "Session summary");
        var collector = ReadObject(ReqStr(req, "collector_summary_path"), "Collector summary");
        var snapshotPath = OptStr(req, "snapshot_path") ?? OptStr(collector, "output_path")
            ?? throw new ArgumentException("Missing 'snapshot_path' and collector 'output_path'.");
        var snapshot = ReadObject(snapshotPath, "Collector snapshot");
        if (req["pre_write_level_names"] is not JsonArray preArr)
            throw new ArgumentException("Missing array 'pre_write_level_names'.");
        var preNames = new List<string>();
        foreach (var n in preArr)
        {
            if (n is JsonValue v && v.GetValueKind() == JsonValueKind.String)
                preNames.Add(v.GetValue<string>());
            else
                throw new ArgumentException("'pre_write_level_names' must contain only strings.");
        }

        var verdict = IndependentWriteProof.Evaluate(session, collector, snapshot, new IndependentWriteProofRequest(
            ExpectedCreationGuid: ReqStr(req, "expected_creation_guid"),
            ExpectedLevelName: ReqStr(req, "expected_level_name"),
            ExpectedElevationMm: ReqDouble(req, "expected_elevation_mm"),
            ToleranceMm: ReqDouble(req, "tolerance_mm"),
            PreWriteDocSha256: ReqStr(req, "pre_write_doc_sha256"),
            PreWriteLevelNames: preNames));
        var fails = new JsonArray();
        foreach (var f in verdict.Failures) fails.Add(f);
        var outObj = new JsonObject
        {
            ["schema"] = "cadmcp-independent-write-proof-v1",
            ["passed"] = verdict.Passed,
            ["read_document_sha256"] = verdict.ReadDocumentSha256,
            ["matching_levels"] = verdict.MatchingLevels,
            ["failures"] = fails,
        };
        Console.Out.WriteLine(outObj.ToJsonString(WriteCompact));
        return verdict.Passed ? 0 : 1;
    }

    private static JsonObject ReadObject(string path, string what) =>
        JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject
            ?? throw new InvalidDataException($"{what} root must be a JSON object.");

    private static double ReqDouble(JsonObject o, string k)
    {
        if (o.TryGetPropertyValue(k, out var n) && n is JsonValue v && v.GetValueKind() == JsonValueKind.Number &&
            v.TryGetValue<double>(out var d) && double.IsFinite(d))
            return d;
        throw new ArgumentException($"Field '{k}' must be a finite number.");
    }

    private static string ReqStr(JsonObject o, string k)
    {
        if (o.TryGetPropertyValue(k, out var n) && n is JsonValue v && v.GetValueKind() == JsonValueKind.String)
            return v.GetValue<string>();
        throw new ArgumentException($"Missing required string '{k}'.");
    }

    private static string? OptStr(JsonObject o, string k)
    {
        if (!o.TryGetPropertyValue(k, out var n) || n is null) return null;
        if (n is JsonValue v && v.GetValueKind() == JsonValueKind.Null) return null;
        if (n is JsonValue sv && sv.GetValueKind() == JsonValueKind.String) return sv.GetValue<string>();
        throw new ArgumentException($"Field '{k}' must be a string or null.");
    }

    private static bool ReqBool(JsonObject o, string k)
    {
        if (o.TryGetPropertyValue(k, out var n) && n is JsonValue v &&
            (v.GetValueKind() == JsonValueKind.True || v.GetValueKind() == JsonValueKind.False))
            return v.GetValueKind() == JsonValueKind.True;
        throw new ArgumentException($"Field '{k}' must be a strict boolean.");
    }

    private static bool OptBool(JsonObject o, string k)
    {
        if (!o.TryGetPropertyValue(k, out var n) || n is null) return false;
        if (n is JsonValue v && (v.GetValueKind() == JsonValueKind.True || v.GetValueKind() == JsonValueKind.False))
            return v.GetValueKind() == JsonValueKind.True;
        throw new ArgumentException($"Field '{k}' must be a strict boolean.");
    }

    private static int ReqInt(JsonObject o, string k)
    {
        if (o.TryGetPropertyValue(k, out var n) && n is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<int>(out var val))
            return val;
        throw new ArgumentException($"Field '{k}' must be an integer.");
    }

    private static int? OptInt(JsonObject o, string k)
    {
        if (!o.TryGetPropertyValue(k, out var n) || n is null) return null;
        if (n is JsonValue nv && nv.GetValueKind() == JsonValueKind.Null) return null;
        if (n is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<int>(out var val)) return val;
        throw new ArgumentException($"Field '{k}' must be an integer or null.");
    }

    private static DateTimeOffset ReqDate(JsonObject o, string k)
    {
        var s = ReqStr(o, k);
        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            return dto;
        throw new ArgumentException($"Field '{k}' is not a valid ISO-8601 timestamp.");
    }

    private static DateTimeOffset? OptDate(JsonObject o, string k)
    {
        var s = OptStr(o, k);
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
            return dto;
        throw new ArgumentException($"Field '{k}' is not a valid ISO-8601 timestamp.");
    }
}
