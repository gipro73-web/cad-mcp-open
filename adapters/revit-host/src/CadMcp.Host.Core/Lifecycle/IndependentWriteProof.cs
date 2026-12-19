using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CadMcp.Host.Core.Lifecycle;

/// <summary>Expected persisted change for an independent write-persistence proof (DM051-OBS-03, DM-06).</summary>
/// <param name="PreWriteDocSha256">SHA-256 of the document bytes on which <paramref name="PreWriteLevelNames"/> was read;
/// must equal the write session's <c>doc_sha256_before</c> (same bytes as the pre-write document).</param>
/// <param name="PreWriteLevelNames">Level names read before the write (e.g. a read-only catalog of identical bytes).</param>
public sealed record IndependentWriteProofRequest(
    string ExpectedCreationGuid,
    string ExpectedLevelName,
    double ExpectedElevationMm,
    double ToleranceMm,
    string PreWriteDocSha256,
    IReadOnlyList<string>? PreWriteLevelNames);

public sealed record IndependentWriteProofVerdict(
    bool Passed,
    IReadOnlyList<string> Failures,
    string? ReadDocumentSha256,
    int MatchingLevels);

/// <summary>
/// Fail-closed evaluator that links an <c>authorized_write</c> host session to an independent read-only C# collector
/// reopen of the saved disposable document (DM051-OBS-03). A per-session PASS only proves a graceful, authorized,
/// hash-changing session; persistence is proven only when, in addition:
/// the expected level was absent on the pre-write bytes; the collector reopened the same document path and read
/// exactly the bytes the session saved, without changing them; the collector process and request are fresh (started
/// after the session, request id different from the session's and equal in the snapshot); the snapshot has the
/// expected CreationGUID, unchanged model hashes equal to the collector copy, a closed document and zero blocking
/// dialogs; and exactly one level with the expected name exists at the expected elevation (± tolerance).
/// Inputs are the JSON summaries written by <c>run_signed_host_session.ps1</c> and <c>run_native_collector.ps1</c>
/// and the collector's model-snapshot output.
/// </summary>
public static class IndependentWriteProof
{
    public static IndependentWriteProofVerdict Evaluate(
        JsonObject session,
        JsonObject collector,
        JsonObject snapshot,
        IndependentWriteProofRequest req)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(collector);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(req);
        var f = new List<string>();

        if (!Guid.TryParse(req.ExpectedCreationGuid, out var expGuid) || expGuid == Guid.Empty)
            f.Add("INVALID_REQUEST: expected_creation_guid is not a non-empty GUID.");
        if (string.IsNullOrWhiteSpace(req.ExpectedLevelName))
            f.Add("INVALID_REQUEST: expected_level_name is empty.");
        if (!double.IsFinite(req.ExpectedElevationMm) || !double.IsFinite(req.ToleranceMm) || req.ToleranceMm < 0 || req.ToleranceMm > 1.0)
            f.Add("INVALID_REQUEST: elevation/tolerance must be finite; tolerance in [0, 1] mm.");

        // 1. The host session itself: authorized write that passed and changed the saved file.
        if (!IsTrue(session, "passed"))
            f.Add("WRITE_SESSION_NOT_PASSED: host session verdict is not passed=true.");
        if (Str(session, "expected_mode") != HostSessionAcceptance.ModeAuthorizedWrite)
            f.Add($"WRITE_SESSION_WRONG_MODE: expected 'authorized_write', got '{Str(session, "expected_mode") ?? "null"}'.");
        var docBefore = Sha(session, "doc_sha256_before");
        var docAfter = Sha(session, "doc_sha256_after");
        if (docBefore is null || docAfter is null)
            f.Add("WRITE_SESSION_HASH_MISSING: doc_sha256_before/after must be 64-hex strings.");
        else if (docBefore == docAfter)
            f.Add("WRITE_SESSION_NO_CHANGE: saved document hash did not change.");
        if (!GuidEquals(Str(session, "creation_guid"), expGuid))
            f.Add("WRITE_SESSION_GUID_MISMATCH: session document CreationGUID differs from the expected GUID.");

        // 2. Pre-write state: the level did not exist on the bytes the session started from.
        if (req.PreWriteLevelNames is not { Count: > 0 } pre)
            f.Add("PRE_WRITE_STATE_MISSING: no pre-write level catalog was supplied.");
        else if (pre.Any(n => string.Equals(n, req.ExpectedLevelName, StringComparison.Ordinal)))
            f.Add($"LEVEL_EXISTED_BEFORE_WRITE: level '{req.ExpectedLevelName}' was already present before the write.");
        if (NormSha(req.PreWriteDocSha256) is not { } preSha || preSha != docBefore)
            f.Add("PRE_WRITE_STATE_NOT_BOUND: the pre-write catalog was not read on the bytes of the pre-write document.");

        // 3. The independent collector run: passed, fresh, same path, read exactly the saved bytes unchanged.
        if (!IsTrue(collector, "passed"))
            f.Add("COLLECTOR_NOT_PASSED: collector verdict is not passed=true.");
        if (!IsTrue(collector, "identity_matches"))
            f.Add("COLLECTOR_IDENTITY_NOT_CHECKED: identity_matches is not true.");
        if (!IsTrue(collector, "output_fresh"))
            f.Add("COLLECTOR_OUTPUT_NOT_FRESH: output_fresh is not true.");
        if (Str(collector, "mode") != "model-snapshot")
            f.Add("COLLECTOR_WRONG_MODE: expected 'model-snapshot'.");
        var sessDoc = Str(session, "document_path");
        var colSrc = Str(collector, "source_path");
        if (string.IsNullOrWhiteSpace(sessDoc) || string.IsNullOrWhiteSpace(colSrc) ||
            HostSessionAcceptance.NormalizeDocumentPathKey(sessDoc) != HostSessionAcceptance.NormalizeDocumentPathKey(colSrc))
        {
            f.Add("COLLECTOR_PATH_MISMATCH: collector source_path differs from the write session's document_path.");
        }
        var srcBefore = Sha(collector, "source_sha256_before");
        var srcAfter = Sha(collector, "source_sha256_after");
        var copyBefore = Sha(collector, "copy_sha256_before");
        if (srcBefore is null || docAfter is null || srcBefore != docAfter)
            f.Add("COLLECTOR_INPUT_NOT_SAVED_DOCUMENT: collector source bytes differ from the session's saved document.");
        if (srcAfter is null || srcAfter != srcBefore)
            f.Add("COLLECTOR_SOURCE_CHANGED: collector source hash changed during the read-only reopen.");
        if (copyBefore is null || copyBefore != srcBefore)
            f.Add("COLLECTOR_COPY_MISMATCH: collector disposable copy differs from its source.");
        var sessStart = Time(session, "revit_start_time_utc");
        var colStart = Time(collector, "revit_start_time_utc");
        if (sessStart is null || colStart is null || colStart <= sessStart)
            f.Add("COLLECTOR_NOT_FRESH: collector Revit process did not start after the write session.");
        var colReq = Str(collector, "request_id");
        if (string.IsNullOrWhiteSpace(colReq) || colReq == Str(session, "request_id"))
            f.Add("COLLECTOR_REQUEST_NOT_FRESH: collector request_id is empty or reuses the write session's request_id.");

        // 4. The snapshot produced by that collector request.
        if (Str(snapshot, "request_id") is not { } snapReq || snapReq != colReq)
            f.Add("SNAPSHOT_REQUEST_MISMATCH: snapshot request_id differs from the collector request.");
        if (Str(snapshot, "mode") != "model-snapshot")
            f.Add("SNAPSHOT_WRONG_MODE: expected 'model-snapshot'.");
        if (!IsTrue(snapshot, "ok"))
            f.Add("SNAPSHOT_NOT_OK: snapshot ok is not true.");
        if (!GuidEquals(Str(snapshot, "creation_guid"), expGuid))
            f.Add("SNAPSHOT_GUID_MISMATCH: reopened document CreationGUID differs from the expected GUID.");
        var mBefore = Sha(snapshot, "model_sha256_before");
        var mAfter = Sha(snapshot, "model_sha256_after");
        if (mBefore is null || mBefore != copyBefore || mAfter != mBefore)
            f.Add("SNAPSHOT_HASH_MISMATCH: snapshot model hashes differ from the collector copy or changed.");
        if (!IsTrue(snapshot, "document_closed"))
            f.Add("SNAPSHOT_DOCUMENT_NOT_CLOSED: document_closed is not true.");
        if (!(snapshot["blocking_dialogs"] is JsonValue bd && bd.GetValueKind() == JsonValueKind.Number && bd.TryGetValue<int>(out var nbd) && nbd == 0))
            f.Add("SNAPSHOT_BLOCKING_DIALOGS: blocking_dialogs is not 0.");

        // 5. The persisted change itself.
        var matching = 0;
        if ((snapshot["data"] as JsonObject)?["levels"] is not JsonArray levels)
        {
            f.Add("SNAPSHOT_LEVELS_MISSING: data.levels is not an array.");
        }
        else
        {
            var sameName = levels.OfType<JsonObject>().Where(l => Str(l, "name") == req.ExpectedLevelName).ToList();
            foreach (var l in sameName)
            {
                if (l["elevation_mm"] is JsonValue ev && ev.GetValueKind() == JsonValueKind.Number &&
                    ev.TryGetValue<double>(out var mm) && Math.Abs(mm - req.ExpectedElevationMm) <= req.ToleranceMm)
                {
                    matching++;
                }
            }
            if (sameName.Count != 1 || matching != 1)
                f.Add($"LEVEL_NOT_PERSISTED: expected exactly one level '{req.ExpectedLevelName}' at {req.ExpectedElevationMm.ToString(CultureInfo.InvariantCulture)} mm, found {sameName.Count} by name and {matching} within tolerance.");
        }

        return new IndependentWriteProofVerdict(f.Count == 0, f, srcBefore, matching);
    }

    private static string? Str(JsonObject o, string key) =>
        o.TryGetPropertyValue(key, out var n) && n is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static bool IsTrue(JsonObject o, string key) =>
        o.TryGetPropertyValue(key, out var n) && n is JsonValue v && v.GetValueKind() == JsonValueKind.True;

    private static string? Sha(JsonObject o, string key) => NormSha(Str(o, key));

    private static string? NormSha(string? s) =>
        s is { Length: 64 } && s.All(Uri.IsHexDigit) ? s.ToLowerInvariant() : null;

    private static DateTimeOffset? Time(JsonObject o, string key) =>
        Str(o, key) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : null;

    private static bool GuidEquals(string? actual, Guid expected) =>
        expected != Guid.Empty && actual is not null && Guid.TryParse(actual, out var g) && g == expected;
}
