using System.Text.Json.Nodes;
using CadMcp.Host.Core.Lifecycle;
using Xunit;

namespace CadMcp.Host.Core.Tests;

/// <summary>DM051-OBS-03 (DM-06): fail-closed independent write-persistence proof (session + collector reopen).</summary>
public sealed class IndependentWriteProofTests
{
    private const string Guid1 = "72872da7-8f94-4c14-8571-3c1f449d1986";
    private const string OtherGuid = "11111111-2222-3333-4444-555555555555";
    private const string Level = "QA_DM051_LC_PERSIST_t1";
    private const string DocPath = @"C:\Temp\lc\fixtures\QA-LC-RW-01.rvt";
    private static readonly string ShaPre = new('a', 64);
    private static readonly string ShaSaved = new('b', 64);

    private static JsonObject Session() => new()
    {
        ["passed"] = true,
        ["expected_mode"] = "authorized_write",
        ["request_id"] = "sess-req-1",
        ["revit_start_time_utc"] = "2026-12-10T10:00:00.0000000Z",
        ["document_path"] = DocPath,
        ["creation_guid"] = Guid1,
        ["doc_sha256_before"] = ShaPre,
        ["doc_sha256_after"] = ShaSaved,
        ["independent_write_verification"] = "DELEGATED_TO_SUITE",
    };

    private static JsonObject Collector() => new()
    {
        ["passed"] = true,
        ["mode"] = "model-snapshot",
        ["request_id"] = "col-req-1",
        ["revit_start_time_utc"] = "2026-12-10T10:05:00.0000000Z",
        ["identity_matches"] = true,
        ["output_fresh"] = true,
        ["source_path"] = DocPath,
        ["source_sha256_before"] = ShaSaved,
        ["source_sha256_after"] = ShaSaved,
        ["copy_sha256_before"] = ShaSaved,
    };

    private static JsonObject Snapshot(params (string Name, double Mm)[] levels) => new()
    {
        ["ok"] = true,
        ["mode"] = "model-snapshot",
        ["request_id"] = "col-req-1",
        ["creation_guid"] = Guid1,
        ["model_sha256_before"] = ShaSaved,
        ["model_sha256_after"] = ShaSaved,
        ["document_closed"] = true,
        ["blocking_dialogs"] = 0,
        ["data"] = new JsonObject
        {
            ["levels"] = new JsonArray(levels
                .Select((l, i) => (JsonNode)new JsonObject { ["id"] = 100 + i, ["name"] = l.Name, ["elevation_mm"] = l.Mm })
                .ToArray()),
        },
    };

    private static JsonObject GoodSnapshot() => Snapshot(("Level 1", 0.0), (Level, 1234.0));

    private static IndependentWriteProofRequest Req(IReadOnlyList<string>? pre = null, string? preSha = null, double tol = 0.01, string guid = Guid1) =>
        new(guid, Level, 1234.0, tol, preSha ?? ShaPre, pre ?? ["Level 1", "Level 2"]);

    [Fact]
    public void Passes_OnlyWithCompleteIndependentEvidence()
    {
        var v = IndependentWriteProof.Evaluate(Session(), Collector(), GoodSnapshot(), Req());
        Assert.True(v.Passed, string.Join("; ", v.Failures));
        Assert.Empty(v.Failures);
        Assert.Equal(1, v.MatchingLevels);
        Assert.Equal(ShaSaved, v.ReadDocumentSha256);

        // Same path with other separators / drive-letter case still binds; elevation inside the tolerance passes.
        var c = Collector();
        c["source_path"] = "c:/temp/LC/fixtures/qa-lc-rw-01.rvt";
        Assert.True(IndependentWriteProof.Evaluate(Session(), c, Snapshot((Level, 1234.005)), Req()).Passed);
        // Upper-case hex hashes are the same hashes.
        var s = Session();
        s["doc_sha256_after"] = ShaSaved.ToUpperInvariant();
        Assert.True(IndependentWriteProof.Evaluate(s, Collector(), GoodSnapshot(), Req()).Passed);
    }

    [Theory]
    [InlineData("session_not_passed", "WRITE_SESSION_NOT_PASSED")]
    [InlineData("session_passed_as_string", "WRITE_SESSION_NOT_PASSED")]
    [InlineData("session_read_only", "WRITE_SESSION_WRONG_MODE")]
    [InlineData("session_no_change", "WRITE_SESSION_NO_CHANGE")]
    [InlineData("session_bad_hash", "WRITE_SESSION_HASH_MISSING")]
    [InlineData("session_other_guid", "WRITE_SESSION_GUID_MISMATCH")]
    [InlineData("pre_write_missing", "PRE_WRITE_STATE_MISSING")]
    [InlineData("level_existed_before", "LEVEL_EXISTED_BEFORE_WRITE")]
    [InlineData("pre_write_other_bytes", "PRE_WRITE_STATE_NOT_BOUND")]
    [InlineData("collector_not_passed", "COLLECTOR_NOT_PASSED")]
    [InlineData("collector_identity_false", "COLLECTOR_IDENTITY_NOT_CHECKED")]
    [InlineData("collector_output_stale", "COLLECTOR_OUTPUT_NOT_FRESH")]
    [InlineData("collector_wrong_mode", "COLLECTOR_WRONG_MODE")]
    [InlineData("collector_other_path", "COLLECTOR_PATH_MISMATCH")]
    [InlineData("collector_no_path", "COLLECTOR_PATH_MISMATCH")]
    [InlineData("collector_read_unsaved_bytes", "COLLECTOR_INPUT_NOT_SAVED_DOCUMENT")]
    [InlineData("collector_source_changed", "COLLECTOR_SOURCE_CHANGED")]
    [InlineData("collector_copy_mismatch", "COLLECTOR_COPY_MISMATCH")]
    [InlineData("collector_started_before_session", "COLLECTOR_NOT_FRESH")]
    [InlineData("collector_reused_session_request", "COLLECTOR_REQUEST_NOT_FRESH")]
    [InlineData("snapshot_other_request", "SNAPSHOT_REQUEST_MISMATCH")]
    [InlineData("snapshot_wrong_mode", "SNAPSHOT_WRONG_MODE")]
    [InlineData("snapshot_not_ok", "SNAPSHOT_NOT_OK")]
    [InlineData("snapshot_other_guid", "SNAPSHOT_GUID_MISMATCH")]
    [InlineData("snapshot_hash_changed", "SNAPSHOT_HASH_MISMATCH")]
    [InlineData("snapshot_not_closed", "SNAPSHOT_DOCUMENT_NOT_CLOSED")]
    [InlineData("snapshot_dialog", "SNAPSHOT_BLOCKING_DIALOGS")]
    [InlineData("snapshot_dialogs_as_string", "SNAPSHOT_BLOCKING_DIALOGS")]
    [InlineData("snapshot_no_levels", "SNAPSHOT_LEVELS_MISSING")]
    [InlineData("level_missing", "LEVEL_NOT_PERSISTED")]
    [InlineData("level_wrong_elevation", "LEVEL_NOT_PERSISTED")]
    [InlineData("level_duplicated", "LEVEL_NOT_PERSISTED")]
    [InlineData("level_name_case_differs", "LEVEL_NOT_PERSISTED")]
    [InlineData("request_tolerance_too_wide", "INVALID_REQUEST")]
    [InlineData("request_empty_guid", "INVALID_REQUEST")]
    public void FailsClosed(string scenario, string expectedPrefix)
    {
        var s = Session();
        var c = Collector();
        var snap = GoodSnapshot();
        var r = Req();
        switch (scenario)
        {
            case "session_not_passed": s["passed"] = false; break;
            case "session_passed_as_string": s["passed"] = "true"; break;
            case "session_read_only": s["expected_mode"] = "read_only"; break;
            case "session_no_change": s["doc_sha256_after"] = ShaPre; break;
            case "session_bad_hash": s["doc_sha256_after"] = "not-a-hash"; break;
            case "session_other_guid": s["creation_guid"] = OtherGuid; break;
            case "pre_write_missing": r = Req(pre: []); break;
            case "level_existed_before": r = Req(pre: ["Level 1", Level]); break;
            case "pre_write_other_bytes": r = Req(preSha: new string('c', 64)); break;
            case "collector_not_passed": c["passed"] = false; break;
            case "collector_identity_false": c["identity_matches"] = false; break;
            case "collector_output_stale": c["output_fresh"] = false; break;
            case "collector_wrong_mode": c["mode"] = "inventory"; break;
            case "collector_other_path": c["source_path"] = @"C:\Temp\lc\source\QA-LC-RW-01.rvt"; break;
            case "collector_no_path": c.Remove("source_path"); break;
            case "collector_read_unsaved_bytes":
                // Reopened bytes are the pre-write bytes (e.g. an unsaved copy), internally consistent otherwise.
                c["source_sha256_before"] = ShaPre;
                c["source_sha256_after"] = ShaPre;
                c["copy_sha256_before"] = ShaPre;
                snap["model_sha256_before"] = ShaPre;
                snap["model_sha256_after"] = ShaPre;
                break;
            case "collector_source_changed": c["source_sha256_after"] = new string('d', 64); break;
            case "collector_copy_mismatch": c["copy_sha256_before"] = new string('d', 64); break;
            case "collector_started_before_session": c["revit_start_time_utc"] = "2026-12-10T09:59:00.0000000Z"; break;
            case "collector_reused_session_request":
                c["request_id"] = "sess-req-1";
                snap["request_id"] = "sess-req-1";
                break;
            case "snapshot_other_request": snap["request_id"] = "col-req-old"; break;
            case "snapshot_wrong_mode": snap["mode"] = "inventory"; break;
            case "snapshot_not_ok": snap["ok"] = false; break;
            case "snapshot_other_guid": snap["creation_guid"] = OtherGuid; break;
            case "snapshot_hash_changed": snap["model_sha256_after"] = new string('d', 64); break;
            case "snapshot_not_closed": snap["document_closed"] = false; break;
            case "snapshot_dialog": snap["blocking_dialogs"] = 1; break;
            case "snapshot_dialogs_as_string": snap["blocking_dialogs"] = "0"; break;
            case "snapshot_no_levels": snap["data"] = new JsonObject(); break;
            case "level_missing": snap = Snapshot(("Level 1", 0.0)); break;
            case "level_wrong_elevation": snap = Snapshot((Level, 1234.02)); break;
            case "level_duplicated": snap = Snapshot((Level, 1234.0), (Level, 1234.0)); break;
            case "level_name_case_differs": snap = Snapshot((Level.ToLowerInvariant(), 1234.0)); break;
            case "request_tolerance_too_wide": r = Req(tol: 5.0); break;
            case "request_empty_guid": r = Req(guid: Guid.Empty.ToString()); break;
            default: throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }

        var v = IndependentWriteProof.Evaluate(s, c, snap, r);
        Assert.False(v.Passed);
        Assert.Contains(v.Failures, f => f.StartsWith(expectedPrefix, StringComparison.Ordinal));
    }
}
