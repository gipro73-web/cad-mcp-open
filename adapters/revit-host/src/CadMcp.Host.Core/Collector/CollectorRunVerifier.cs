using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CadMcp.Host.Core.Collector;

/// <summary>
/// Observed end-of-run evidence for a native collector invocation, evaluated fail-closed (DM04-OBS-03).
/// </summary>
public sealed record CollectorRunEvidence(
    string ExpectedRequestId,
    string ExpectedMode,
    string ExpectedSourceSha256,
    string SourceSha256After,
    string ExpectedCopySha256,
    string CopySha256After,
    int? LaunchedPid,
    bool ProcessExited,
    bool TimedOut,
    int? ExitCode,
    bool ProcessStillRunning,
    string? ExitCommandError,
    bool OutputExists,
    DateTimeOffset? OutputLastWriteUtc,
    DateTimeOffset RunStartedUtc,
    string? OutputJsonText,
    bool ManifestsRestoredIdentically,
    IReadOnlyList<string>? PreexistingConflicts = null,
    IReadOnlyList<string>? SystemAddinConflicts = null,
    string? ExpectedCreationGuid = null,
    string? ExpectedDocumentTitle = null);

public sealed record CollectorRunVerdict(bool Passed, IReadOnlyList<string> Failures);

/// <summary>
/// Strict fail-closed evaluator for collector launcher outcomes (DM04-OBS-03).
/// Never accepts non-zero exit code, timeout/force-kill, stale output, wrong request_id/mode,
/// failed document close, blocking dialogs, hash mismatch, or failed manifest restoration.
/// </summary>
public static class CollectorRunVerifier
{
    public static CollectorRunVerdict Evaluate(CollectorRunEvidence ev)
    {
        var failures = new List<string>();

        if (ev.PreexistingConflicts is { Count: > 0 })
            failures.Add("PREEXISTING_MANIFEST_CONFLICT: " + string.Join(", ", ev.PreexistingConflicts));
        if (ev.SystemAddinConflicts is { Count: > 0 })
            failures.Add("SYSTEM_ADDIN_CONFLICT: " + string.Join(", ", ev.SystemAddinConflicts));
        if (ev.LaunchedPid is null or <= 0)
            failures.Add("INVALID_PID: no launched Revit PID recorded.");
        if (ev.TimedOut)
            failures.Add("TIMEOUT_OR_FORCE_KILL: collector run timed out; force kill never counts as PASS.");
        if (!ev.ProcessExited)
            failures.Add("PROCESS_NOT_EXITED: launched Revit process did not exit cleanly.");
        if (ev.ProcessStillRunning)
            failures.Add("PROCESS_STILL_RUNNING: launched Revit PID is still alive after exit wait.");
        if (ev.ExitCode != 0)
            failures.Add($"NONZERO_EXIT_CODE: expected 0, actual {ev.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "null"}.");
        if (!string.IsNullOrWhiteSpace(ev.ExitCommandError))
            failures.Add("EXIT_COMMAND_FAILED: " + ev.ExitCommandError);
        if (!ev.ManifestsRestoredIdentically)
            failures.Add("MANIFEST_RESTORATION_FAILED: manifests were not verified byte-identically restored.");
        if (!string.Equals(ev.ExpectedSourceSha256, ev.SourceSha256After, StringComparison.OrdinalIgnoreCase))
            failures.Add("SOURCE_HASH_CHANGED: source .rvt SHA-256 changed.");
        if (!string.Equals(ev.ExpectedCopySha256, ev.CopySha256After, StringComparison.OrdinalIgnoreCase))
            failures.Add("COPY_HASH_CHANGED: disposable copy .rvt SHA-256 changed.");

        if (!ev.OutputExists)
        {
            failures.Add("OUTPUT_MISSING: collector output JSON file does not exist.");
            return new CollectorRunVerdict(false, failures);
        }

        if (ev.OutputLastWriteUtc is null || ev.OutputLastWriteUtc.Value < ev.RunStartedUtc)
            failures.Add("STALE_OUTPUT: output JSON timestamp precedes run start.");

        if (string.IsNullOrWhiteSpace(ev.OutputJsonText))
        {
            failures.Add("OUTPUT_EMPTY: output JSON is empty.");
            return new CollectorRunVerdict(false, failures);
        }

        JsonObject? obj;
        try
        {
            obj = JsonNode.Parse(ev.OutputJsonText) as JsonObject;
        }
        catch (JsonException ex)
        {
            failures.Add("OUTPUT_MALFORMED_JSON: " + ex.Message);
            return new CollectorRunVerdict(false, failures);
        }

        if (obj is null)
        {
            failures.Add("OUTPUT_NOT_OBJECT: output JSON root is not an object.");
            return new CollectorRunVerdict(false, failures);
        }

        if (!TryGetStrictBool(obj, "ok", out var okVal) || !okVal)
            failures.Add("OUTPUT_OK_NOT_TRUE: output JSON 'ok' must be strict boolean true.");

        if (!TryGetStrictBool(obj, "document_closed", out var closedVal) || !closedVal)
            failures.Add("DOCUMENT_CLOSE_NOT_CONFIRMED: output JSON 'document_closed' must be strict boolean true.");

        var actualReqId = TryGetString(obj, "request_id");
        if (!string.Equals(actualReqId, ev.ExpectedRequestId, StringComparison.Ordinal))
            failures.Add($"REQUEST_ID_MISMATCH: expected '{ev.ExpectedRequestId}', actual '{actualReqId ?? "null"}'.");

        var actualMode = TryGetString(obj, "mode");
        if (!string.Equals(actualMode, ev.ExpectedMode, StringComparison.Ordinal))
            failures.Add($"MODE_MISMATCH: expected '{ev.ExpectedMode}', actual '{actualMode ?? "null"}'.");

        var shaBefore = TryGetString(obj, "model_sha256_before");
        var shaAfter = TryGetString(obj, "model_sha256_after");
        if (!string.Equals(shaBefore, ev.ExpectedCopySha256, StringComparison.OrdinalIgnoreCase))
            failures.Add("OUTPUT_SHA_BEFORE_MISMATCH: output 'model_sha256_before' does not match disposable copy.");
        if (!string.Equals(shaAfter, ev.CopySha256After, StringComparison.OrdinalIgnoreCase))
            failures.Add("OUTPUT_SHA_AFTER_MISMATCH: output 'model_sha256_after' does not match post-run disposable copy.");

        if (obj["blocking_dialogs"] is JsonValue bdv && bdv.TryGetValue<int>(out var bdCount) && bdCount > 0)
            failures.Add($"BLOCKING_DIALOGS_OBSERVED: {bdCount} unexpected/blocking dialog(s) occurred.");

        if (obj["dialogs"] is JsonArray dArr)
        {
            foreach (var dNode in dArr)
            {
                if (dNode is JsonObject dObj && TryGetStrictBool(dObj, "blocking", out var isBlocking) && isBlocking)
                {
                    failures.Add($"BLOCKING_DIALOG: '{TryGetString(dObj, "dialog_id") ?? "unknown"}'.");
                }
            }
        }

        if (ev.ExpectedCreationGuid is not null)
        {
            var actualGuid = TryGetString(obj, "creation_guid");
            if (!string.Equals(actualGuid, ev.ExpectedCreationGuid, StringComparison.OrdinalIgnoreCase))
                failures.Add($"CREATION_GUID_MISMATCH: expected '{ev.ExpectedCreationGuid}', actual '{actualGuid ?? "null"}'.");
        }

        if (ev.ExpectedDocumentTitle is not null)
        {
            var actualTitle = TryGetString(obj, "document_title");
            if (!string.Equals(actualTitle, ev.ExpectedDocumentTitle, StringComparison.Ordinal))
                failures.Add($"DOCUMENT_TITLE_MISMATCH: expected '{ev.ExpectedDocumentTitle}', actual '{actualTitle ?? "null"}'.");
        }

        return new CollectorRunVerdict(failures.Count == 0, failures);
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

    private static string? TryGetString(JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out var node) && node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String
            ? jv.GetValue<string>()
            : null;
}
