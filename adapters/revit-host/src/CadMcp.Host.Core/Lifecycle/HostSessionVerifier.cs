using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CadMcp.Host.Core.Collector;

namespace CadMcp.Host.Core.Lifecycle;

/// <summary>
/// Process identity snapshot captured immediately at process launch and re-queried before any
/// explicitly authorized test-only disposal (DM05-OBS-01). Protects against PID reuse and unrelated processes.
/// </summary>
public sealed record ProcessIdentitySnapshot(
    int Pid,
    DateTimeOffset StartTimeUtc,
    string ExecutablePath);

/// <summary>
/// Explicit request for test-only emergency disposal of a disposable Revit test session (DM05-OBS-01).
/// Never runs automatically on ordinary failure/timeout/refusal.
/// </summary>
public sealed record ProcessCleanupRequest(
    bool AllowTestDisposableCleanup,
    string? CleanupReason,
    ProcessIdentitySnapshot ExpectedProcess,
    ProcessIdentitySnapshot? ObservedProcess,
    string DisposableRoot,
    string TargetDocumentPath,
    string? SourceModelPath,
    bool HasDisposableProvenance,
    bool EntireProcessTreeRequested = false);

public sealed record ProcessCleanupDecision(
    bool Allowed,
    string Code,
    string Reason);

/// <summary>
/// Pure fail-closed gate authorizing test-only single-process disposal (DM05-OBS-01).
/// Refuses without explicit opt-in, reason, exact PID + start-time + executable match,
/// authorized disposable provenance inside disposable root, or indiscriminate process-tree kill.
/// </summary>
public static class ProcessCleanupPolicy
{
    public static ProcessCleanupDecision Evaluate(ProcessCleanupRequest req)
    {
        if (!req.AllowTestDisposableCleanup)
            return new(false, "CLEANUP_NOT_OPTED_IN", "Destructive test cleanup was not explicitly opted in; leaving process alive to preserve unsaved work.");

        if (string.IsNullOrWhiteSpace(req.CleanupReason))
            return new(false, "CLEANUP_REASON_REQUIRED", "Explicit non-empty cleanup reason is required for test-only disposable termination.");

        if (req.EntireProcessTreeRequested)
            return new(false, "PROCESS_TREE_KILL_FORBIDDEN", "Indiscriminate process-tree termination (Kill(true)) is forbidden; only the verified exact process instance may be terminated.");

        if (!req.HasDisposableProvenance)
            return new(false, "UNMANAGED_DOCUMENT_REFUSED", "Target document lacks verified managed disposable fixture provenance; refusing termination.");

        string canonicalDisposableRoot;
        string canonicalDoc;
        try
        {
            canonicalDisposableRoot = CollectorRequestValidator.ValidateCanonicalLocalPath(req.DisposableRoot, "disposable_root");
            canonicalDoc = CollectorRequestValidator.ValidateCanonicalLocalPath(req.TargetDocumentPath, "target_document_path");
        }
        catch (Exception ex)
        {
            return new(false, "NON_CANONICAL_DISPOSABLE_PATH", "Invalid disposable path: " + ex.Message);
        }

        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var rootWithSep = canonicalDisposableRoot.EndsWith(Path.DirectorySeparatorChar) || canonicalDisposableRoot.EndsWith(Path.AltDirectorySeparatorChar)
            ? canonicalDisposableRoot
            : canonicalDisposableRoot + Path.DirectorySeparatorChar;
        if (!canonicalDoc.StartsWith(rootWithSep, cmp) || string.Equals(canonicalDoc.TrimEnd('\\', '/'), canonicalDisposableRoot.TrimEnd('\\', '/'), cmp))
            return new(false, "DOCUMENT_OUTSIDE_DISPOSABLE_ROOT", "Target document is outside authorized disposable root; refusing termination.");

        if (!string.IsNullOrWhiteSpace(req.SourceModelPath))
        {
            try
            {
                var canonicalSrc = CollectorRequestValidator.ValidateCanonicalLocalPath(req.SourceModelPath, "source_model_path");
                if (string.Equals(canonicalSrc, canonicalDoc, cmp))
                    return new(false, "SOURCE_MODEL_COLLISION", "Target document equals source model path; refusing termination.");
            }
            catch (Exception ex)
            {
                return new(false, "INVALID_SOURCE_MODEL_PATH", ex.Message);
            }
        }

        if (req.ExpectedProcess.Pid <= 0 || string.IsNullOrWhiteSpace(req.ExpectedProcess.ExecutablePath))
            return new(false, "INVALID_EXPECTED_PROCESS", "Expected process identity (PID + executable path) is incomplete.");

        if (req.ObservedProcess is null)
            return new(false, "PROCESS_ALREADY_EXITED", "Expected process is no longer running.");

        if (req.ObservedProcess.Pid != req.ExpectedProcess.Pid)
            return new(false, "PID_MISMATCH", $"Observed PID {req.ObservedProcess.Pid} != expected PID {req.ExpectedProcess.Pid}.");

        // Reject PID reuse: StartTimeUtc must match within 2 seconds (OS clock/tick granularity)
        var startDelta = Math.Abs((req.ObservedProcess.StartTimeUtc - req.ExpectedProcess.StartTimeUtc).TotalSeconds);
        if (startDelta > 2.0)
            return new(false, "PID_REUSE_DETECTED",
                $"Process start time drifted by {startDelta.ToString("F2", CultureInfo.InvariantCulture)}s (expected {req.ExpectedProcess.StartTimeUtc:O}, actual {req.ObservedProcess.StartTimeUtc:O}); refusing to kill reused PID.");

        if (!string.Equals(
                Path.GetFullPath(req.ObservedProcess.ExecutablePath),
                Path.GetFullPath(req.ExpectedProcess.ExecutablePath),
                cmp))
        {
            return new(false, "UNRELATED_PROCESS_DETECTED",
                $"Observed executable '{req.ObservedProcess.ExecutablePath}' does not match launched executable '{req.ExpectedProcess.ExecutablePath}'.");
        }

        return new(true, "ALLOW_SINGLE_PROCESS_DISPOSABLE_CLEANUP",
            $"Verified exact disposable test process PID {req.ExpectedProcess.Pid} (single-process termination only).");
    }
}

/// <summary>
/// Full structured evidence submitted to <see cref="HostSessionAcceptance.Evaluate"/> (DM05-OBS-04).
/// </summary>
public sealed record HostSessionAcceptanceEvidence(
    string ExpectedMode, // "read_only" | "authorized_write" | "negative_refusal"
    string ExpectedSessionId,
    string ExpectedRequestId,
    int? LaunchedPid,
    DateTimeOffset? LaunchedProcessStartUtc,
    string ExpectedDocumentPath,
    string ExpectedCreationGuid,
    string ExpectedScopeState, // "revoked" | "approved"
    string ActualScopeState,
    string? ExpectedRefusalCode,
    bool HostHandshakeOk,
    bool AllBatchesPassed,
    DateTimeOffset RequestPublishedUtc,
    bool ShutdownResultExists,
    DateTimeOffset? ShutdownResultLastWriteUtc,
    string? ShutdownResultJson,
    bool ProcessStayedAliveAfterRefusal,
    bool GracefulExited,
    bool EmergencyKilled,
    int? ExitCode,
    bool ProcessStillRunningAtEnd,
    bool PipeDisappeared,
    bool FileHandleReleased,
    bool ManifestsRestoredIdentically,
    bool LiveSessionPreserved,
    string SourceSha256Before,
    string SourceSha256After,
    string DocSha256Before,
    string DocSha256After,
    bool RequireIndependentWriteVerification = false,
    bool IndependentWriteVerified = false,
    bool CleanupRequested = false,
    bool CleanupSucceeded = false,
    string? CleanupCode = null);

public sealed record HostSessionAcceptanceVerdict(
    bool Passed,
    bool RefusalPassed,
    string DisposableCleanupVerdict, // "NOT_REQUESTED" | "CLEANED_UP_DISPOSABLE" | "CLEANUP_DENIED_OR_FAILED"
    IReadOnlyList<string> Failures);

/// <summary>
/// Strict fail-closed session acceptance evaluator shared between C# unit tests and
/// <c>tools/revit_host/run_signed_host_session.ps1</c> (DM05-OBS-04).
/// Requires typed fresh response JSON, exact request/session/PID/document identity,
/// matching mode/verdict/scope, exit code 0 without kill for ordinary sessions, pipe/handle/manifest
/// verification, unchanged hashes for read-only and refusal runs, independent write verification when
/// required, and separate refusal vs disposable-cleanup verdicts.
/// </summary>
public static class HostSessionAcceptance
{
    public const string ModeReadOnly = "read_only";
    public const string ModeAuthorizedWrite = "authorized_write";
    public const string ModeNegativeRefusal = "negative_refusal";

    public static HostSessionAcceptanceVerdict Evaluate(HostSessionAcceptanceEvidence ev)
    {
        var failures = new List<string>();
        var refusalFailures = new List<string>();

        if (ev.ExpectedMode is not (ModeReadOnly or ModeAuthorizedWrite or ModeNegativeRefusal))
            failures.Add($"INVALID_MODE: unsupported mode '{ev.ExpectedMode}'.");

        if (!ev.HostHandshakeOk)
            failures.Add("HANDSHAKE_FAILED: MCP initialize + active document identity handshake did not succeed.");

        if (!ev.AllBatchesPassed)
            failures.Add("BATCH_EXECUTION_FAILED: one or more MCP call batches returned non-zero exit code.");

        if (ev.LaunchedPid is null or <= 0)
            failures.Add("INVALID_PID: no launched Revit PID recorded.");

        if (ev.LaunchedProcessStartUtc is null)
            failures.Add("MISSING_PROCESS_START_TIME: exact process start timestamp was not captured at launch.");

        if (!string.Equals(ev.ActualScopeState, ev.ExpectedScopeState, StringComparison.Ordinal))
            failures.Add($"SCOPE_STATE_MISMATCH: expected scope state '{ev.ExpectedScopeState}', actual '{ev.ActualScopeState}'.");

        if (!string.Equals(ev.SourceSha256Before, ev.SourceSha256After, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(ev.SourceSha256Before))
        {
            failures.Add("SOURCE_HASH_CHANGED_OR_MISSING: original source fixture SHA-256 changed or missing.");
        }

        // Shutdown result JSON freshness & typed contract verification
        JsonObject? resObj = null;
        if (!ev.ShutdownResultExists)
        {
            failures.Add("SHUTDOWN_RESULT_MISSING: shutdown result JSON file does not exist.");
        }
        else
        {
            if (ev.ShutdownResultLastWriteUtc is null ||
                ev.ShutdownResultLastWriteUtc.Value < ev.RequestPublishedUtc.AddSeconds(-1))
            {
                failures.Add("STALE_SHUTDOWN_RESULT: shutdown result timestamp precedes request publication.");
            }

            if (string.IsNullOrWhiteSpace(ev.ShutdownResultJson))
            {
                failures.Add("SHUTDOWN_RESULT_EMPTY: shutdown result JSON is empty.");
            }
            else
            {
                try
                {
                    resObj = JsonNode.Parse(ev.ShutdownResultJson) as JsonObject;
                    if (resObj is null)
                        failures.Add("SHUTDOWN_RESULT_NOT_OBJECT: shutdown result JSON root is not an object.");
                }
                catch (JsonException ex)
                {
                    failures.Add("SHUTDOWN_RESULT_MALFORMED_JSON: " + ex.Message);
                }
            }
        }

        if (resObj is not null)
        {
            var gotReqId = TryGetString(resObj, "request_id");
            if (!string.Equals(gotReqId, ev.ExpectedRequestId, StringComparison.Ordinal))
                failures.Add($"REQUEST_ID_MISMATCH: expected '{ev.ExpectedRequestId}', actual '{gotReqId ?? "null"}'.");

            var gotSessionId = TryGetString(resObj, "session_id");
            if (!string.Equals(gotSessionId, ev.ExpectedSessionId, StringComparison.Ordinal))
                failures.Add($"SESSION_ID_MISMATCH: expected '{ev.ExpectedSessionId}', actual '{gotSessionId ?? "null"}'.");

            if (!TryGetStrictInt(resObj, "pid", out var gotPid) || gotPid != ev.LaunchedPid)
                failures.Add($"RESULT_PID_MISMATCH: expected {ev.LaunchedPid?.ToString(CultureInfo.InvariantCulture) ?? "null"}, actual '{resObj["pid"]?.ToJsonString() ?? "null"}'.");

            // Verify reported document identity in documents_before matches expected document file & creation GUID
            if (!VerifyDocumentInResult(resObj, ev.ExpectedDocumentPath, ev.ExpectedCreationGuid))
                failures.Add("RESULT_DOCUMENT_IDENTITY_MISMATCH: shutdown result documents_before does not match expected document path/creation_guid.");

            if (!TryGetStrictBool(resObj, "ok", out var gotOk))
                failures.Add("RESULT_OK_NOT_BOOL: shutdown result 'ok' must be a strict JSON boolean.");
            if (!TryGetStrictBool(resObj, "exit_command_posted", out var gotExitPosted))
                failures.Add("RESULT_EXIT_POSTED_NOT_BOOL: shutdown result 'exit_command_posted' must be a strict JSON boolean.");

            var gotVerdict = TryGetString(resObj, "guard_verdict");
            var gotCode = TryGetString(resObj, "code");

            if (ev.ExpectedMode == ModeNegativeRefusal)
            {
                if (gotOk)
                    failures.Add("NEGATIVE_RESULT_FALSE_POSITIVE: expected ok=false on refusal, got ok=true.");
                if (gotExitPosted)
                    failures.Add("NEGATIVE_EXIT_POSTED: expected exit_command_posted=false on refusal.");
                if (!string.Equals(gotVerdict, "REFUSED", StringComparison.Ordinal))
                    failures.Add($"NEGATIVE_VERDICT_MISMATCH: expected 'REFUSED', actual '{gotVerdict ?? "null"}'.");
                if (!string.IsNullOrWhiteSpace(ev.ExpectedRefusalCode) &&
                    !string.Equals(gotCode, ev.ExpectedRefusalCode, StringComparison.Ordinal))
                {
                    failures.Add($"NEGATIVE_CODE_MISMATCH: expected '{ev.ExpectedRefusalCode}', actual '{gotCode ?? "null"}'.");
                }
            }
            else
            {
                if (!gotOk)
                    failures.Add($"SHUTDOWN_NOT_OK: expected ok=true, got ok=false (code={gotCode ?? "null"}).");
                if (!gotExitPosted)
                    failures.Add("EXIT_COMMAND_NOT_POSTED: expected exit_command_posted=true.");
                if (!string.Equals(gotVerdict, "ALLOW_EXIT", StringComparison.Ordinal))
                    failures.Add($"VERDICT_MISMATCH: expected 'ALLOW_EXIT', actual '{gotVerdict ?? "null"}'.");
                if (!string.Equals(gotCode, "ALLOW_EXIT", StringComparison.Ordinal))
                    failures.Add($"CODE_MISMATCH: expected 'ALLOW_EXIT', actual '{gotCode ?? "null"}'.");
            }
        }

        // Hash & mode-specific invariants
        if (ev.ExpectedMode == ModeReadOnly)
        {
            if (!string.Equals(ev.DocSha256Before, ev.DocSha256After, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(ev.DocSha256Before))
            {
                failures.Add("READ_ONLY_DOC_HASH_CHANGED: disposable fixture hash changed during read-only session.");
            }
        }
        else if (ev.ExpectedMode == ModeAuthorizedWrite)
        {
            if (string.Equals(ev.DocSha256Before, ev.DocSha256After, StringComparison.OrdinalIgnoreCase))
                failures.Add("AUTHORIZED_WRITE_NO_FILE_CHANGE: disposable fixture hash did not change after authorized write/save.");
            if (ev.RequireIndependentWriteVerification && !ev.IndependentWriteVerified)
                failures.Add("INDEPENDENT_WRITE_NOT_VERIFIED: persisted model change was not independently verified after reopen.");
        }
        else if (ev.ExpectedMode == ModeNegativeRefusal)
        {
            if (!ev.ProcessStayedAliveAfterRefusal)
                failures.Add("REFUSAL_PROCESS_EXITED: Revit exited instead of remaining alive after lifecycle refusal.");
            if (!string.Equals(ev.DocSha256Before, ev.DocSha256After, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(ev.DocSha256Before))
            {
                failures.Add("REFUSAL_DOC_MODIFIED: disposable fixture hash changed during negative refusal control.");
            }
        }

        // Snapshot refusal failures BEFORE adding cleanup-phase verdicts
        refusalFailures.AddRange(failures);

        string cleanupVerdict;
        if (ev.ExpectedMode == ModeNegativeRefusal)
        {
            var refusalPassed = refusalFailures.Count == 0;
            if (!ev.CleanupRequested)
            {
                cleanupVerdict = "NOT_REQUESTED";
                // When test cleanup was NOT requested, live session MUST be preserved cleanly (not killed, not falsely marked restored)
                if (ev.EmergencyKilled)
                    failures.Add("UNREQUESTED_FORCE_KILL: process was killed without explicit -AllowTestDisposableCleanup opt-in.");
                if (!ev.LiveSessionPreserved)
                    failures.Add("LIVE_SESSION_NOT_PRESERVED: refused session was left alive without preserving staged resources and active lock.");
            }
            else
            {
                if (ev.CleanupSucceeded && !ev.ProcessStillRunningAtEnd && ev.PipeDisappeared && ev.FileHandleReleased && ev.ManifestsRestoredIdentically)
                {
                    cleanupVerdict = "CLEANED_UP_DISPOSABLE";
                }
                else
                {
                    cleanupVerdict = "CLEANUP_DENIED_OR_FAILED";
                    if (!ev.CleanupSucceeded)
                        failures.Add($"DISPOSABLE_CLEANUP_FAILED: {ev.CleanupCode ?? "cleanup did not succeed"}.");
                    if (ev.ProcessStillRunningAtEnd)
                        failures.Add("CLEANUP_PROCESS_STILL_RUNNING: disposable process still running after authorized cleanup.");
                    if (!ev.PipeDisappeared)
                        failures.Add("PIPE_STILL_PRESENT: named pipe still exists after cleanup.");
                    if (!ev.FileHandleReleased)
                        failures.Add("FILE_HANDLE_STILL_LOCKED: .rvt file handle not released after cleanup.");
                    if (!ev.ManifestsRestoredIdentically)
                        failures.Add("MANIFEST_RESTORATION_FAILED: user add-in manifest was not restored byte-identically.");
                }
            }

            return new HostSessionAcceptanceVerdict(
                Passed: failures.Count == 0,
                RefusalPassed: refusalPassed,
                DisposableCleanupVerdict: cleanupVerdict,
                Failures: failures);
        }

        // Ordinary read_only / authorized_write session: NEVER allows forced kill!
        cleanupVerdict = ev.CleanupRequested
            ? (ev.CleanupSucceeded ? "CLEANED_UP_DISPOSABLE" : "CLEANUP_DENIED_OR_FAILED")
            : "NOT_REQUESTED";

        if (ev.EmergencyKilled)
            failures.Add("FORCED_TERMINATION_NEVER_PASS: ordinary session required emergency kill and cannot count as graceful PASS.");
        if (!ev.GracefulExited)
            failures.Add("NOT_GRACEFULLY_EXITED: Revit did not exit gracefully within timeout.");
        if (ev.ExitCode != 0)
            failures.Add($"NONZERO_EXIT_CODE: expected 0, actual {ev.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "null"}.");
        if (ev.ProcessStillRunningAtEnd)
            failures.Add("PROCESS_STILL_RUNNING: launched Revit process is still running.");
        if (!ev.PipeDisappeared)
            failures.Add("PIPE_STILL_PRESENT: named pipe did not disappear after Revit exit.");
        if (!ev.FileHandleReleased)
            failures.Add("FILE_HANDLE_STILL_LOCKED: exclusive .rvt file handle was not released.");
        if (!ev.ManifestsRestoredIdentically)
            failures.Add("MANIFEST_RESTORATION_FAILED: manifests were not restored byte-identically.");
        if (ev.LiveSessionPreserved)
            failures.Add("LIVE_SESSION_LOCK_STILL_ACTIVE: live session preservation flag is still active.");

        return new HostSessionAcceptanceVerdict(
            Passed: failures.Count == 0,
            RefusalPassed: false,
            DisposableCleanupVerdict: cleanupVerdict,
            Failures: failures);
    }

    /// <summary>
    /// DM051-OBS-02 (DM-06): the expected document is identified by its FULL path (separators normalized; drive-letter
    /// paths compared case-insensitively) AND CreationGUID; the file name alone is not an identity. A result without
    /// <c>full_path</c> (pre-DM-06 host), a malformed entry, or another entry with the same file name and GUID in a
    /// different directory (e.g. the source model or another copy) fails closed. Exactly one entry must match.
    /// </summary>
    private static bool VerifyDocumentInResult(JsonObject resObj, string expectedDocumentPath, string expectedCreationGuid)
    {
        if (string.IsNullOrWhiteSpace(expectedDocumentPath) || string.IsNullOrWhiteSpace(expectedCreationGuid))
            return false;
        if (resObj["documents_before"] is not JsonArray docs || docs.Count == 0)
            return false;

        var expectedKey = NormalizeDocumentPathKey(expectedDocumentPath);
        var expectedName = GetCrossPlatformFileName(expectedDocumentPath);
        var matches = 0;
        foreach (var node in docs)
        {
            if (node is not JsonObject dObj)
                return false;
            var gotGuid = TryGetString(dObj, "creation_guid");
            var gotFull = TryGetString(dObj, "full_path");
            var sameGuid = string.Equals(gotGuid, expectedCreationGuid, StringComparison.OrdinalIgnoreCase);
            var sameName = string.Equals(GetCrossPlatformFileName(TryGetString(dObj, "path")), expectedName, StringComparison.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(gotFull))
            {
                if (sameGuid || sameName)
                    return false;
                continue;
            }
            var samePath = string.Equals(NormalizeDocumentPathKey(gotFull), expectedKey, StringComparison.Ordinal);
            if (samePath && sameGuid && sameName)
                matches++;
            else if (samePath || (sameGuid && sameName))
                return false;
        }
        return matches == 1;
    }

    /// <summary>Comparison key for a document path: '/' and '\' unified, trailing separators removed, drive-letter paths upper-cased.</summary>
    public static string NormalizeDocumentPathKey(string path)
    {
        var p = path.Trim().Replace('/', '\\').TrimEnd('\\');
        var driveLetterPath = p.Length >= 2 && p[1] == ':' && char.IsAsciiLetter(p[0]);
        return driveLetterPath ? p.ToUpperInvariant() : p;
    }

    private static string GetCrossPlatformFileName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;
        var trimmed = path.TrimEnd('\\', '/');
        var sep = trimmed.LastIndexOfAny(['\\', '/']);
        return sep >= 0 ? trimmed[(sep + 1)..] : trimmed;
    }

    private static bool TryGetStrictBool(JsonObject obj, string key, out bool value)
    {
        value = false;
        if (!obj.TryGetPropertyValue(key, out var node) || node is not JsonValue jv)
            return false;
        if (jv.GetValueKind() != JsonValueKind.True && jv.GetValueKind() != JsonValueKind.False)
            return false;
        return jv.TryGetValue(out value);
    }

    private static bool TryGetStrictInt(JsonObject obj, string key, out int value)
    {
        value = 0;
        if (!obj.TryGetPropertyValue(key, out var node) || node is not JsonValue jv)
            return false;
        if (jv.GetValueKind() != JsonValueKind.Number)
            return false;
        return jv.TryGetValue(out value);
    }

    private static string? TryGetString(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out var node) && node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String
            ? jv.GetValue<string>()
            : null;
}
