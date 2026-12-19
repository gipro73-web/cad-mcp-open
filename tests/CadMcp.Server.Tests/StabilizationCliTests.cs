using System.Text.Json.Nodes;
using Xunit;

namespace CadMcp.Server.Tests;

public sealed class StabilizationCliTests
{
    [Fact]
    public void RegressionCompareCli_RejectsOrphanPdfFlagAndMissingLabelInJsonl()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "cadmcp-rc-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var aPath = Path.Combine(tmp, "a.jsonl");
            var bPath = Path.Combine(tmp, "b.jsonl");
            var outPath = Path.Combine(tmp, "out.json");
            File.WriteAllText(aPath, "{\"label\":\"x\",\"tool\":\"t\",\"pass\":true,\"envelope\":{\"ok\":true,\"result\":{}}}\n");
            File.WriteAllText(bPath, "{\"label\":\"x\",\"tool\":\"t\",\"pass\":true,\"envelope\":{\"ok\":true,\"result\":{}}}\n");

            // Orphan --pdf-a without --pdf-b MUST fail closed with exit code 2
            var rcOrphanA = RegressionCompareCli.Run([
                "--a", "r1", "--b", "r2",
                "--pair", "p", aPath, bPath,
                "--pdf-a", Path.Combine(tmp, "only_a.pdf"),
                "--out", outPath,
            ]);
            Assert.Equal(2, rcOrphanA);

            // Orphan --pdf-b without --pdf-a MUST fail closed with exit code 2
            var rcOrphanB = RegressionCompareCli.Run([
                "--a", "r1", "--b", "r2",
                "--pair", "p", aPath, bPath,
                "--pdf-b", Path.Combine(tmp, "only_b.pdf"),
                "--out", outPath,
            ]);
            Assert.Equal(2, rcOrphanB);

            // Missing label field in JSONL MUST return exit code 2 cleanly (no unhandled KeyNotFoundException)
            var badPath = Path.Combine(tmp, "bad.jsonl");
            File.WriteAllText(badPath, "{\"tool\":\"t\",\"pass\":true}\n");
            var rcMissingLabel = RegressionCompareCli.Run([
                "--a", "r1", "--b", "r2",
                "--pair", "p", badPath, bPath,
                "--out", outPath,
            ]);
            Assert.Equal(2, rcMissingLabel);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public async Task McpRunCli_RejectsNonPositiveTimeoutAndPrintLimits()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "cadmcp-mcprun-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var calls = Path.Combine(tmp, "calls.json");
            var log = Path.Combine(tmp, "log.jsonl");
            File.WriteAllText(calls, "[]");

            Assert.Equal(2, await McpRunCli.RunAsync(["--fake", "--calls", calls, "--log", log, "--timeout-sec", "0"]));
            Assert.Equal(2, await McpRunCli.RunAsync(["--fake", "--calls", calls, "--log", log, "--timeout-sec", "-5"]));
            Assert.Equal(2, await McpRunCli.RunAsync(["--fake", "--calls", calls, "--log", log, "--print", "0"]));
            Assert.Equal(2, await McpRunCli.RunAsync(["--fake", "--calls", calls, "--log", log, "--print", "-1"]));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void VerifySessionCli_EvaluatesAcceptanceAndCleanupFailClosed()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "cadmcp-vs-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var sha = new string('a', 64);
            var guid = "f64c890b-c269-429c-a2e8-44ef501caa5a";

            var shutJson = new JsonObject
            {
                ["request_id"] = "req-1",
                ["session_id"] = "sess-1",
                ["pid"] = 1234,
                ["ok"] = true,
                ["guard_verdict"] = "ALLOW_EXIT",
                ["code"] = "ALLOW_EXIT",
                ["exit_command_posted"] = true,
                ["documents_before"] = new JsonArray
                {
                    new JsonObject { ["path"] = "QA-01.rvt", ["full_path"] = Path.Combine(tmp, "fixtures", "QA-01.rvt"), ["creation_guid"] = guid },
                },
            }.ToJsonString();

            var evObj = new JsonObject
            {
                ["expected_mode"] = "read_only",
                ["expected_session_id"] = "sess-1",
                ["expected_request_id"] = "req-1",
                ["launched_pid"] = 1234,
                ["launched_process_start_utc"] = now.AddMinutes(-1).ToString("O"),
                ["expected_document_path"] = Path.Combine(tmp, "fixtures", "QA-01.rvt"),
                ["expected_creation_guid"] = guid,
                ["expected_scope_state"] = "revoked",
                ["actual_scope_state"] = "revoked",
                ["host_handshake_ok"] = true,
                ["all_batches_passed"] = true,
                ["request_published_utc"] = now.ToString("O"),
                ["shutdown_result_exists"] = true,
                ["shutdown_result_last_write_utc"] = now.AddSeconds(1).ToString("O"),
                ["shutdown_result_json"] = shutJson,
                ["graceful_exited"] = true,
                ["emergency_killed"] = false,
                ["exit_code"] = 0,
                ["process_still_running_at_end"] = false,
                ["pipe_disappeared"] = true,
                ["file_handle_released"] = true,
                ["manifests_restored_identically"] = true,
                ["live_session_preserved"] = false,
                ["source_sha256_before"] = sha,
                ["source_sha256_after"] = sha,
                ["doc_sha256_before"] = sha,
                ["doc_sha256_after"] = sha,
            };

            var goodEvPath = Path.Combine(tmp, "ev_good.json");
            File.WriteAllText(goodEvPath, evObj.ToJsonString());
            Assert.Equal(0, VerifySessionCli.Run(["--evidence", goodEvPath]));

            // Killed ordinary session MUST fail with exit code 1
            evObj["emergency_killed"] = true;
            var badEvPath = Path.Combine(tmp, "ev_bad.json");
            File.WriteAllText(badEvPath, evObj.ToJsonString());
            Assert.Equal(1, VerifySessionCli.Run(["--evidence", badEvPath]));

            // Cleanup policy without opt-in MUST return 1
            var cleanObj = new JsonObject
            {
                ["allow_test_disposable_cleanup"] = false,
                ["cleanup_reason"] = "test",
                ["expected_process"] = new JsonObject
                {
                    ["pid"] = 1234,
                    ["start_time_utc"] = now.AddMinutes(-1).ToString("O"),
                    ["executable_path"] = Path.Combine(tmp, "Revit.exe"),
                },
                ["observed_process"] = new JsonObject
                {
                    ["pid"] = 1234,
                    ["start_time_utc"] = now.AddMinutes(-1).ToString("O"),
                    ["executable_path"] = Path.Combine(tmp, "Revit.exe"),
                },
                ["disposable_root"] = Path.Combine(tmp, "fixtures"),
                ["target_document_path"] = Path.Combine(tmp, "fixtures", "QA-01.rvt"),
                ["has_disposable_provenance"] = true,
            };
            var cleanPath = Path.Combine(tmp, "cleanup.json");
            File.WriteAllText(cleanPath, cleanObj.ToJsonString());
            Assert.Equal(1, VerifySessionCli.Run(["--cleanup-request", cleanPath]));

            cleanObj["allow_test_disposable_cleanup"] = true;
            File.WriteAllText(cleanPath, cleanObj.ToJsonString());
            Assert.Equal(0, VerifySessionCli.Run(["--cleanup-request", cleanPath]));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void VerifySessionCli_WriteProof_PassesOnlyOnCompleteEvidenceAndRejectsMalformedRequests()
    {
        // DM051-OBS-03 (DM-06): suite-level independent write-persistence proof over the launcher summaries.
        var tmp = Path.Combine(Path.GetTempPath(), "cadmcp-wp-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            const string guid = "72872da7-8f94-4c14-8571-3c1f449d1986";
            const string level = "QA_DM051_LC_PERSIST_cli";
            var shaPre = new string('a', 64);
            var shaSaved = new string('b', 64);
            var docPath = Path.Combine(tmp, "fixtures", "QA-LC-RW-01.rvt");
            var sessionPath = Path.Combine(tmp, "trial3_rw_session.json");
            var collectorPath = Path.Combine(tmp, "trial3_reopen_collector.json");
            var snapshotPath = Path.Combine(tmp, "model_snapshot.json");
            var reqPath = Path.Combine(tmp, "write_proof_request.json");

            File.WriteAllText(sessionPath, new JsonObject
            {
                ["passed"] = true,
                ["expected_mode"] = "authorized_write",
                ["request_id"] = "sess-req",
                ["revit_start_time_utc"] = "2026-12-10T10:00:00.0000000Z",
                ["document_path"] = docPath,
                ["creation_guid"] = guid,
                ["doc_sha256_before"] = shaPre,
                ["doc_sha256_after"] = shaSaved,
            }.ToJsonString());
            File.WriteAllText(collectorPath, new JsonObject
            {
                ["passed"] = true,
                ["mode"] = "model-snapshot",
                ["request_id"] = "col-req",
                ["revit_start_time_utc"] = "2026-12-10T10:03:00.0000000Z",
                ["identity_matches"] = true,
                ["output_fresh"] = true,
                ["source_path"] = docPath,
                ["source_sha256_before"] = shaSaved,
                ["source_sha256_after"] = shaSaved,
                ["copy_sha256_before"] = shaSaved,
                ["output_path"] = snapshotPath,
            }.ToJsonString());

            void WriteSnapshot(double elevationMm) => File.WriteAllText(snapshotPath, new JsonObject
            {
                ["ok"] = true,
                ["mode"] = "model-snapshot",
                ["request_id"] = "col-req",
                ["creation_guid"] = guid,
                ["model_sha256_before"] = shaSaved,
                ["model_sha256_after"] = shaSaved,
                ["document_closed"] = true,
                ["blocking_dialogs"] = 0,
                ["data"] = new JsonObject
                {
                    ["levels"] = new JsonArray
                    {
                        new JsonObject { ["id"] = 1, ["name"] = "Level 1", ["elevation_mm"] = 0.0 },
                        new JsonObject { ["id"] = 2, ["name"] = level, ["elevation_mm"] = elevationMm },
                    },
                },
            }.ToJsonString());

            var req = new JsonObject
            {
                ["session_summary_path"] = sessionPath,
                ["collector_summary_path"] = collectorPath,
                ["expected_creation_guid"] = guid,
                ["expected_level_name"] = level,
                ["expected_elevation_mm"] = 1234.0,
                ["tolerance_mm"] = 0.01,
                ["pre_write_doc_sha256"] = shaPre,
                ["pre_write_level_names"] = new JsonArray { "Level 1", "Level 2" },
            };
            File.WriteAllText(reqPath, req.ToJsonString());

            WriteSnapshot(1234.0);
            Assert.Equal(0, VerifySessionCli.Run(["--write-proof", reqPath]));

            // Persisted elevation outside the tolerance -> proof fails (exit 1).
            WriteSnapshot(1235.0);
            Assert.Equal(1, VerifySessionCli.Run(["--write-proof", reqPath]));
            WriteSnapshot(1234.0);

            // Level already present before the write -> proof fails (exit 1).
            req["pre_write_level_names"] = new JsonArray { "Level 1", level };
            File.WriteAllText(reqPath, req.ToJsonString());
            Assert.Equal(1, VerifySessionCli.Run(["--write-proof", reqPath]));

            // Malformed requests and ambiguous usage are invalid (exit 2), never a pass.
            req.Remove("pre_write_level_names");
            File.WriteAllText(reqPath, req.ToJsonString());
            Assert.Equal(2, VerifySessionCli.Run(["--write-proof", reqPath]));
            req["pre_write_level_names"] = new JsonArray { "Level 1", 7 };
            File.WriteAllText(reqPath, req.ToJsonString());
            Assert.Equal(2, VerifySessionCli.Run(["--write-proof", reqPath]));
            req["pre_write_level_names"] = new JsonArray { "Level 1" };
            req["session_summary_path"] = Path.Combine(tmp, "missing.json");
            File.WriteAllText(reqPath, req.ToJsonString());
            Assert.Equal(2, VerifySessionCli.Run(["--write-proof", reqPath]));
            Assert.Equal(2, VerifySessionCli.Run(["--write-proof", reqPath, "--evidence", reqPath]));
            Assert.Equal(2, VerifySessionCli.Run(["--write-proof"]));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }
}
