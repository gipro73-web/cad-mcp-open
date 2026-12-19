using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using CadMcp.Host.Core.Collector;
using Xunit;

namespace CadMcp.Host.Core.Tests;

public sealed class CollectorContractTests
{
    private sealed class StubPathIdentity(Func<string, string?> check) : IPathIdentity
    {
        public string? Refusal(string path) => check(path);
    }

    private static IPathIdentity AlwaysValidIdentity => new StubPathIdentity(_ => null);

    [Fact]
    public void RequestValidator_ValidatesCanonicalDisposableRequest_And_VerifiesSha256()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "cadmcp-col-test-" + Guid.NewGuid().ToString("N"));
        var sourceDir = Path.Combine(tmpDir, "source");
        var copyDir = Path.Combine(tmpDir, "work", "copies");
        var workDir = Path.Combine(tmpDir, "work");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(copyDir);
        try
        {
            var srcRvt = Path.Combine(sourceDir, "original.rvt");
            var rvt = Path.Combine(copyDir, "copy.rvt");
            File.WriteAllBytes(srcRvt, "fake-rvt-content"u8.ToArray());
            File.Copy(srcRvt, rvt);
            var sha = CollectorRequestValidator.ComputeSha256Hex(rvt);
            var outPath = Path.Combine(workDir, "out.json");
            File.WriteAllText(outPath, "{\"stale\":true}");

            var expectedGuid = "f64c890b-c269-429c-a2e8-44ef501caa5a";
            var reqJson = new JsonObject
            {
                ["mode"] = CollectorModes.TagParams,
                ["model"] = rvt,
                ["out"] = outPath,
                ["disposable_root"] = copyDir,
                ["output_root"] = workDir,
                ["source_model_path"] = srcRvt,
                ["expected_model_sha256"] = sha.ToUpperInvariant(),
                ["request_id"] = "dm05-valid-001",
                ["expected_creation_guid"] = expectedGuid.ToUpperInvariant(),
                ["expected_document_title"] = "copy",
                ["extra_guids"] = new JsonArray { "2053632E-A3A5-4649-8385-53E568C74A49" },
                ["shape_param_guids"] = new JsonArray { "b3f529d1-8d2e-4f16-a03d-98a4a6a7b111" },
            }.ToJsonString();

            var req = CollectorRequestValidator.ParseAndValidate(reqJson);
            Assert.Equal(CollectorModes.TagParams, req.Mode);
            Assert.Equal(sha, req.ExpectedModelSha256);
            Assert.Equal("dm05-valid-001", req.RequestId);
            Assert.Equal(expectedGuid, req.ExpectedCreationGuid);
            Assert.Equal("copy", req.ExpectedDocumentTitle);
            Assert.Equal(["2053632e-a3a5-4649-8385-53e568c74a49"], req.ExtraGuids);

            var actualSha = CollectorRequestValidator.VerifyModelBeforeOpen(req, AlwaysValidIdentity);
            Assert.Equal(sha, actualSha);

            CollectorRequestValidator.VerifyOpenedDocumentIdentity(req, "copy", expectedGuid);
            Assert.Throws<InvalidDataException>(() =>
                CollectorRequestValidator.VerifyOpenedDocumentIdentity(req, "copy", "00000000-0000-0000-0000-000000000001"));
            Assert.Throws<InvalidDataException>(() =>
                CollectorRequestValidator.VerifyOpenedDocumentIdentity(req, "wrong-title", expectedGuid));

            // Stale output must be deleted before collection, then written atomically; original stays untouched
            CollectorRequestValidator.RemoveStaleOutput(outPath);
            Assert.False(File.Exists(outPath));
            CollectorRequestValidator.WriteJsonAtomically(outPath, new JsonObject { ["ok"] = true });
            Assert.True(File.Exists(outPath));
            Assert.Contains("\"ok\": true", File.ReadAllText(outPath), StringComparison.Ordinal);
            Assert.Equal(sha, CollectorRequestValidator.ComputeSha256Hex(srcRvt));
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void RequestValidator_DM04_OBS_01_RejectsMissingMandatoryFieldsPathOverlapsAliasesAndLeavesOriginalsUntouched()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "cadmcp-col-obs01-" + Guid.NewGuid().ToString("N"));
        var origDir = Path.Combine(tmpDir, "originals");
        var workDir = Path.Combine(tmpDir, "work");
        var copyDir = Path.Combine(workDir, "copies");
        Directory.CreateDirectory(origDir);
        Directory.CreateDirectory(copyDir);
        try
        {
            var originalRvt = Path.Combine(origDir, "customer_like_dummy.rvt");
            var unrelatedFile = Path.Combine(origDir, "unrelated.json");
            var copyRvt = Path.Combine(copyDir, "copy.rvt");
            var outJson = Path.Combine(workDir, "out.json");
            var reqPath = Path.Combine(workDir, "req.json");

            File.WriteAllBytes(originalRvt, "original-bytes-must-not-change"u8.ToArray());
            File.WriteAllText(unrelatedFile, "{\"untouched\":true}");
            File.WriteAllBytes(copyRvt, "copy-bytes"u8.ToArray());
            var origSha = CollectorRequestValidator.ComputeSha256Hex(originalRvt);
            var unrelatedSha = CollectorRequestValidator.ComputeSha256Hex(unrelatedFile);
            var copySha = CollectorRequestValidator.ComputeSha256Hex(copyRvt);

            JsonObject MakeValid() => new()
            {
                ["mode"] = CollectorModes.TagParams,
                ["model"] = copyRvt,
                ["out"] = outJson,
                ["disposable_root"] = copyDir,
                ["output_root"] = workDir,
                ["source_model_path"] = originalRvt,
                ["expected_model_sha256"] = copySha,
                ["request_id"] = "dm05-neg-1",
            };

            // 1. Malformed JSON & unknown mode
            Assert.Throws<InvalidDataException>(() => CollectorRequestValidator.ParseAndValidate("{broken"));
            var badMode = MakeValid(); badMode["mode"] = "edit-family";
            Assert.Throws<ArgumentException>(() => CollectorRequestValidator.ParseAndValidate(badMode.ToJsonString()));

            // 2. Missing mandatory fields: disposable_root, expected_model_sha256, request_id
            foreach (var required in new[] { "disposable_root", "expected_model_sha256", "request_id", "model", "out" })
            {
                var missing = MakeValid();
                missing.Remove(required);
                Assert.Throws<ArgumentException>(() => CollectorRequestValidator.ParseAndValidate(missing.ToJsonString()));
            }

            // 3. Invalid labels / request IDs
            foreach (var bad in new[] { "", " ", "../escape", "a/b", @"a\b", "x:y", "has space" })
            {
                Assert.Throws<ArgumentException>(() => CollectorRequestValidator.ValidateLabel(bad));
                Assert.Throws<ArgumentException>(() => CollectorRequestValidator.ValidateRequestId(bad));
            }

            // 4. Relative path, UNC path, traversal
            var relModel = MakeValid(); relModel["model"] = "rel.rvt";
            Assert.Throws<ArgumentException>(() => CollectorRequestValidator.ParseAndValidate(relModel.ToJsonString()));

            var uncModel = MakeValid(); uncModel["model"] = @"\\server\share\copy.rvt";
            Assert.Throws<UnauthorizedAccessException>(() => CollectorRequestValidator.ParseAndValidate(uncModel.ToJsonString()));

            var travModel = MakeValid(); travModel["model"] = Path.Combine(copyDir, "..", "..", "originals", "customer_like_dummy.rvt");
            Assert.Throws<UnauthorizedAccessException>(() => CollectorRequestValidator.ParseAndValidate(travModel.ToJsonString()));

            // 5. output == model, output non-.json, output outside work root, output == request file
            var outEqModel = MakeValid(); outEqModel["out"] = copyRvt;
            Assert.Throws<ArgumentException>(() => CollectorRequestValidator.ParseAndValidate(outEqModel.ToJsonString()));

            var outOutside = MakeValid(); outOutside["out"] = unrelatedFile;
            Assert.Throws<UnauthorizedAccessException>(() => CollectorRequestValidator.ParseAndValidate(outOutside.ToJsonString()));

            var outEqReq = MakeValid(); outEqReq["out"] = reqPath;
            Assert.Throws<UnauthorizedAccessException>(() => CollectorRequestValidator.ParseAndValidate(outEqReq.ToJsonString(), reqPath));

            // 6. source == copy and source inside disposable_root
            var srcEqCopy = MakeValid(); srcEqCopy["source_model_path"] = copyRvt;
            Assert.Throws<UnauthorizedAccessException>(() => CollectorRequestValidator.ParseAndValidate(srcEqCopy.ToJsonString()));

            var srcInDisp = MakeValid(); srcInDisp["source_model_path"] = Path.Combine(copyDir, "other.rvt");
            Assert.Throws<UnauthorizedAccessException>(() => CollectorRequestValidator.ParseAndValidate(srcInDisp.ToJsonString()));

            // 7. Bad GUID & wrong SHA
            var badGuid = MakeValid(); badGuid["extra_guids"] = new JsonArray { "not-a-guid" };
            Assert.Throws<ArgumentException>(() => CollectorRequestValidator.ParseAndValidate(badGuid.ToJsonString()));

            var badHash = MakeValid(); badHash["expected_model_sha256"] = new string('0', 64);
            var badHashReq = CollectorRequestValidator.ParseAndValidate(badHash.ToJsonString());
            Assert.Throws<InvalidDataException>(() => CollectorRequestValidator.VerifyModelBeforeOpen(badHashReq, AlwaysValidIdentity));

            // 8. Aliased / hardlink / junction refusal via IPathIdentity (works on both Windows and Linux)
            var validReq = CollectorRequestValidator.ParseAndValidate(MakeValid().ToJsonString());
            var aliasIdentity = new StubPathIdentity(_ => "the file has 2 hard links (another name reaches the same data)");
            Assert.Throws<UnauthorizedAccessException>(() => CollectorRequestValidator.VerifyModelBeforeOpen(validReq, aliasIdentity));

            // 9. Real hardlink refusal on Windows (Win32 PathIdentity.Default detects NumberOfLinks > 1)
            if (OperatingSystem.IsWindows())
            {
                var hardlinkRvt = Path.Combine(copyDir, "hardlinked.rvt");
                if (TryCreateHardLinkWindows(hardlinkRvt, originalRvt))
                {
                    var hlObj = MakeValid();
                    hlObj["model"] = hardlinkRvt;
                    hlObj["expected_model_sha256"] = origSha;
                    var hlReq = CollectorRequestValidator.ParseAndValidate(hlObj.ToJsonString());
                    Assert.Throws<UnauthorizedAccessException>(() => CollectorRequestValidator.VerifyModelBeforeOpen(hlReq));
                }
            }
            else
            {
                // Real symlink refusal on Linux/macOS
                var symRvt = Path.Combine(copyDir, "symlinked.rvt");
                File.CreateSymbolicLink(symRvt, originalRvt);
                var symObj = MakeValid();
                symObj["model"] = symRvt;
                symObj["expected_model_sha256"] = origSha;
                var symReq = CollectorRequestValidator.ParseAndValidate(symObj.ToJsonString());
                Assert.Throws<UnauthorizedAccessException>(() => CollectorRequestValidator.VerifyModelBeforeOpen(symReq));
            }

            // Prove original and unrelated files are completely untouched
            Assert.Equal(origSha, CollectorRequestValidator.ComputeSha256Hex(originalRvt));
            Assert.Equal(unrelatedSha, CollectorRequestValidator.ComputeSha256Hex(unrelatedFile));
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void DialogPolicy_DM04_OBS_02_DefaultsToZeroOverridesAndRefusesSecurityOrSaveDialogs()
    {
        var def = CollectorDialogPolicy.Default;
        Assert.Empty(def.Allowlist);

        foreach (var (id, msg) in new[]
        {
            ("", (string?)null),
            ("TaskDialog_Some_Unknown_Prompt", null),
            ("TaskDialog_AddIn_Security_Unsigned", "Always Load / Load Once"),
            ("TaskDialog_Save_File", "Do you want to save changes?"),
            ("TaskDialog_Info_ReadOnly", "Read-only informational notice"),
        })
        {
            var d = def.Evaluate(id, "TaskDialogShowingEventArgs", msg);
            Assert.False(d.ShouldOverride);
            Assert.Null(d.OverrideResult);
            Assert.True(d.IsBlocking);
        }

        // Security / save / load dialogs cannot even be added to a custom allowlist
        Assert.Throws<ArgumentException>(() =>
            new CollectorDialogPolicy(new Dictionary<string, int> { ["TaskDialog_AddIn_Security"] = 1 }));
        Assert.Throws<ArgumentException>(() =>
            new CollectorDialogPolicy(new Dictionary<string, int> { ["TaskDialog_Save_Changes"] = 1 }));

        // Only exact narrow safe informational dialog ID may be allowlisted, and unknown ones still fail closed
        var narrow = new CollectorDialogPolicy(new Dictionary<string, int> { ["TaskDialog_Benign_Info_01"] = 1 });
        var okDecision = narrow.Evaluate("TaskDialog_Benign_Info_01", "TaskDialogShowingEventArgs", "Informational only");
        Assert.True(okDecision.ShouldOverride);
        Assert.Equal(1, okDecision.OverrideResult);
        Assert.False(okDecision.IsBlocking);

        // Even with allowlisted ID, if message contains security/save prompt wording, fail closed
        var poisonedMsg = narrow.Evaluate("TaskDialog_Benign_Info_01", "TaskDialogShowingEventArgs", "Do you want to save changes?");
        Assert.False(poisonedMsg.ShouldOverride);
        Assert.True(poisonedMsg.IsBlocking);

        var other = narrow.Evaluate("TaskDialog_Other_Unknown", "TaskDialogShowingEventArgs");
        Assert.False(other.ShouldOverride);
        Assert.True(other.IsBlocking);
    }

    [Fact]
    public void RunVerifier_DM04_OBS_03_RejectsNonZeroExitTimeoutStaleOutputWrongRequestCloseFailAndRestoreFail()
    {
        var t0 = DateTimeOffset.UtcNow;
        var sha = new string('a', 64);
        var guid = "f64c890b-c269-429c-a2e8-44ef501caa5a";

        string MakeOutJson(
            JsonNode? ok = null,
            JsonNode? docClosed = null,
            string reqId = "req-1",
            string mode = CollectorModes.TagParams,
            string? shaBefore = null,
            string? shaAfter = null,
            int blockingDialogs = 0) => new JsonObject
        {
            ["ok"] = ok ?? JsonValue.Create(true),
            ["document_closed"] = docClosed ?? JsonValue.Create(true),
            ["request_id"] = reqId,
            ["mode"] = mode,
            ["model_sha256_before"] = shaBefore ?? sha,
            ["model_sha256_after"] = shaAfter ?? sha,
            ["blocking_dialogs"] = blockingDialogs,
            ["creation_guid"] = guid,
            ["document_title"] = "copy",
        }.ToJsonString();

        CollectorRunEvidence MakePass() => new(
            ExpectedRequestId: "req-1",
            ExpectedMode: CollectorModes.TagParams,
            ExpectedSourceSha256: sha,
            SourceSha256After: sha,
            ExpectedCopySha256: sha,
            CopySha256After: sha,
            LaunchedPid: 12345,
            ProcessExited: true,
            TimedOut: false,
            ExitCode: 0,
            ProcessStillRunning: false,
            ExitCommandError: null,
            OutputExists: true,
            OutputLastWriteUtc: t0.AddSeconds(5),
            RunStartedUtc: t0,
            OutputJsonText: MakeOutJson(),
            ManifestsRestoredIdentically: true,
            PreexistingConflicts: null,
            SystemAddinConflicts: null,
            ExpectedCreationGuid: guid,
            ExpectedDocumentTitle: "copy");

        // Happy path PASS
        var passVerdict = CollectorRunVerifier.Evaluate(MakePass());
        Assert.True(passVerdict.Passed, string.Join("; ", passVerdict.Failures));

        // 1. Non-zero process exit WITH valid-looking ok=true JSON -> MUST FAIL
        var nonZero = CollectorRunVerifier.Evaluate(MakePass() with { ExitCode = 1 });
        Assert.False(nonZero.Passed);
        Assert.Contains(nonZero.Failures, f => f.Contains("NONZERO_EXIT_CODE", StringComparison.Ordinal));

        // 2. Timeout / force kill WITH valid-looking ok=true JSON -> MUST FAIL
        var timeout = CollectorRunVerifier.Evaluate(MakePass() with { TimedOut = true, ProcessExited = false, ExitCode = null });
        Assert.False(timeout.Passed);
        Assert.Contains(timeout.Failures, f => f.Contains("TIMEOUT_OR_FORCE_KILL", StringComparison.Ordinal));

        // 3. Wrong request_id -> MUST FAIL
        var wrongReq = CollectorRunVerifier.Evaluate(MakePass() with { OutputJsonText = MakeOutJson(reqId: "req-STALE") });
        Assert.False(wrongReq.Passed);
        Assert.Contains(wrongReq.Failures, f => f.Contains("REQUEST_ID_MISMATCH", StringComparison.Ordinal));

        // 4. Stale output timestamp -> MUST FAIL
        var stale = CollectorRunVerifier.Evaluate(MakePass() with { OutputLastWriteUtc = t0.AddSeconds(-10) });
        Assert.False(stale.Passed);
        Assert.Contains(stale.Failures, f => f.Contains("STALE_OUTPUT", StringComparison.Ordinal));

        // 5. Non-boolean truthy "true" in ok -> MUST FAIL
        var stringOk = CollectorRunVerifier.Evaluate(MakePass() with { OutputJsonText = MakeOutJson(ok: JsonValue.Create("true")) });
        Assert.False(stringOk.Passed);
        Assert.Contains(stringOk.Failures, f => f.Contains("OUTPUT_OK_NOT_TRUE", StringComparison.Ordinal));

        // 6. Document close failure -> MUST FAIL
        var closeFail = CollectorRunVerifier.Evaluate(MakePass() with { OutputJsonText = MakeOutJson(docClosed: JsonValue.Create(false)) });
        Assert.False(closeFail.Passed);
        Assert.Contains(closeFail.Failures, f => f.Contains("DOCUMENT_CLOSE_NOT_CONFIRMED", StringComparison.Ordinal));

        // 7. PostCommand(ExitRevit) failure -> MUST FAIL
        var exitCmdFail = CollectorRunVerifier.Evaluate(MakePass() with { ExitCommandError = "CanPostCommand returned false" });
        Assert.False(exitCmdFail.Passed);
        Assert.Contains(exitCmdFail.Failures, f => f.Contains("EXIT_COMMAND_FAILED", StringComparison.Ordinal));

        // 8. Manifest restoration failure -> MUST FAIL
        var restoreFail = CollectorRunVerifier.Evaluate(MakePass() with { ManifestsRestoredIdentically = false });
        Assert.False(restoreFail.Passed);
        Assert.Contains(restoreFail.Failures, f => f.Contains("MANIFEST_RESTORATION_FAILED", StringComparison.Ordinal));

        // 9. Blocking dialog -> MUST FAIL
        var dlgFail = CollectorRunVerifier.Evaluate(MakePass() with { OutputJsonText = MakeOutJson(blockingDialogs: 1) });
        Assert.False(dlgFail.Passed);
        Assert.Contains(dlgFail.Failures, f => f.Contains("BLOCKING_DIALOGS_OBSERVED", StringComparison.Ordinal));

        // 10. Pre-existing conflicts / system add-in conflicts -> MUST FAIL
        var conflictFail = CollectorRunVerifier.Evaluate(MakePass() with { PreexistingConflicts = ["CadMcp.RevitHost.addin.collector-off"] });
        Assert.False(conflictFail.Passed);
        Assert.Contains(conflictFail.Failures, f => f.Contains("PREEXISTING_MANIFEST_CONFLICT", StringComparison.Ordinal));
    }

    [Fact]
    public void InventoryTrimmer_MatchesTrimInventoryContract()
    {
        var input = new JsonObject
        {
            ["ok"] = true,
            ["inventory"] = "cadmcp-adsk-kzh-inventory-v1",
            ["data"] = new JsonObject
            {
                ["title"] = "QA-Fm1",
                ["rebar_bar_types"] = new JsonArray
                {
                    new JsonObject { ["id"] = 1, ["name"] = "А500С Ø10", ["material_id"] = 100 },
                    new JsonObject { ["id"] = 2, ["name"] = "А240 Ø8", ["material_id"] = 101 },
                    new JsonObject { ["id"] = 3, ["name"] = "В500С Ø6", ["material_id"] = 102 },
                },
                ["materials"] = new JsonArray
                {
                    new JsonObject { ["id"] = 100, ["name"] = "ADSK_Арматура_А500С" },
                    new JsonObject { ["id"] = 101, ["name"] = "ADSK_Арматура_А240" },
                    new JsonObject { ["id"] = 102, ["name"] = "Steel" },
                    new JsonObject { ["id"] = 103, ["name"] = "Unused_А500_Extra" },
                },
                ["rebar_instances"] = new JsonArray { new JsonObject { ["id"] = 500 } },
                ["schedules"] = new JsonArray
                {
                    new JsonObject { ["name"] = "Ключ_Арматура", ["is_key_schedule"] = true },
                    new JsonObject { ["name"] = "QA КЖ ВРС Фм1", ["is_key_schedule"] = false },
                    new JsonObject { ["name"] = "Some Other Schedule", ["is_key_schedule"] = false },
                },
                ["rebar_category_bindings"] = new JsonArray(),
                ["shared_parameters_subset"] = new JsonArray(),
                ["schedule_names_all"] = new JsonArray { "QA КЖ ВРС Фм1", "Ключ_Арматура", "Some Other Schedule" },
            },
        };

        var trimmed = InventoryTrimmer.Trim(input);
        var data = (trimmed["data"] as JsonObject)!;
        Assert.Equal(2, (data["rebar_bar_types"] as JsonArray)!.Count);
        Assert.Equal(3, (data["materials"] as JsonArray)!.Count); // 100 (used), 102 (used), 103 (name contains А500)
        Assert.Equal(2, (data["schedules"] as JsonArray)!.Count); // key schedule + QA schedule
        var meta = (data["trimmed"] as JsonObject)!;
        Assert.Equal(3, meta["bar_types_total"]!.GetValue<int>());
        Assert.Equal(4, meta["materials_total"]!.GetValue<int>());
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    private static bool TryCreateHardLinkWindows(string linkPath, string existingPath)
    {
        try { return CreateHardLinkW(linkPath, existingPath, IntPtr.Zero); }
        catch { return false; }
    }
}
