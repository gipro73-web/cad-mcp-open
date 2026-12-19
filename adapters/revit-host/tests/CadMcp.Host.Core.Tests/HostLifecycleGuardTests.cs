using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CadMcp.Host.Core.Collector;
using CadMcp.Host.Core.Lifecycle;
using Xunit;

namespace CadMcp.Host.Core.Tests;

public sealed class HostLifecycleGuardTests
{
    private sealed class StubPathIdentity(Func<string, string?> fn) : IPathIdentity
    {
        public string? Refusal(string path) => fn(path);
    }

    private static IPathIdentity ValidIdentity => new StubPathIdentity(_ => null);

    private static string Sha256Of(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    private static WritePolicy MakePolicy(string tempDir, string docPath, string guid, bool writeEnabled = true, bool includeSave = true, DateTimeOffset? expires = null)
    {
        var polPath = Path.Combine(tempDir, "policy.json");
        var ops = new JsonArray { "model.*" };
        if (includeSave) ops.Add("doc.save");
        var obj = new JsonObject
        {
            ["schema"] = WritePolicy.Schema,
            ["write_enabled"] = writeEnabled,
            ["allowed_roots"] = new JsonArray { tempDir },
            ["scopes"] = new JsonArray
            {
                new JsonObject
                {
                    ["document_path"] = docPath,
                    ["creation_guid"] = guid,
                    ["operations"] = ops,
                    ["expires_utc"] = (expires ?? DateTimeOffset.UtcNow.AddHours(1)).ToString("O"),
                    ["approved_by"] = "operator",
                },
            },
        };
        File.WriteAllText(polPath, obj.ToJsonString());
        return WritePolicy.Load(polPath, ValidIdentity);
    }

    private static HostSessionBinding MakeBinding(string workRoot, string disposableRoot, string docPath, string docSha, string? srcPath = null, string? guid = null, string sessionId = "sess-01")
    {
        var docObj = new JsonObject
        {
            ["path"] = docPath,
            ["expected_sha256_at_start"] = docSha,
        };
        if (srcPath is not null) docObj["source_model_path"] = srcPath;
        if (guid is not null) docObj["expected_creation_guid"] = guid;

        var json = new JsonObject
        {
            ["schema"] = HostLifecycleGuard.SessionBindingSchema,
            ["session_id"] = sessionId,
            ["authorized_work_root"] = workRoot,
            ["disposable_root"] = disposableRoot,
            ["issued_utc"] = DateTimeOffset.UtcNow.ToString("O"),
            ["allowed_documents"] = new JsonArray { docObj },
        }.ToJsonString();

        return HostLifecycleGuard.ParseAndValidateSessionBinding(json, sessionId, workRoot, ValidIdentity, verifyDiskHash: false);
    }

    [Fact]
    public void Guard_AllowsCleanReadOnlyDocumentExit_And_AuthorizesExplicitDirtySave()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "cadmcp-lc-ok-" + Guid.NewGuid().ToString("N"));
        var fixtures = Path.Combine(tmp, "fixtures");
        Directory.CreateDirectory(fixtures);
        try
        {
            var docPath = Path.Combine(fixtures, "QA-LC-01.rvt");
            var resPath = Path.Combine(tmp, "result.json");
            var guid = "f64c890b-c269-429c-a2e8-44ef501caa5a";
            var docSha = Sha256Of("dummy-fixture");
            var now = DateTimeOffset.UtcNow;
            var binding = MakeBinding(tmp, fixtures, docPath, docSha, Path.Combine(Path.GetTempPath(), "orig.rvt"), guid);

            var reqJson = new JsonObject
            {
                ["request_id"] = "lc-req-1",
                ["session_id"] = "sess-01",
                ["pid"] = 4242,
                ["action"] = HostLifecycleGuard.ActionCloseAndExit,
                ["result_path"] = resPath,
                ["refuse_if_unexpected_dialogs"] = true,
                ["expected_documents"] = new JsonArray
                {
                    new JsonObject { ["path"] = docPath, ["creation_guid"] = guid, ["allow_save"] = false },
                },
            }.ToJsonString();

            var req = HostLifecycleGuard.ParseAndValidateRequest(reqJson, "sess-01", 4242, tmp, binding);
            var cleanDoc = new OpenDocumentSnapshot(docPath, "QA-LC-01", guid, IsActive: true, IsModified: false, IsWorkshared: false, IsFamilyDocument: false);

            var roPolicy = MakePolicy(tmp, docPath, guid, writeEnabled: false);
            var planRo = HostLifecycleGuard.Evaluate(req, "sess-01", 4242, [cleanDoc], [], roPolicy, ValidIdentity, now, binding);
            Assert.True(planRo.AllowExit);
            Assert.Equal("ALLOW_EXIT", planRo.Code);
            Assert.Empty(planRo.DocumentsToSave);
            Assert.Empty(planRo.NonActiveDocumentsToClose);

            // Dirty document with allow_save=true + valid doc.save policy -> approved save + exit
            var reqSave = req with { ExpectedDocuments = [new ExpectedDocumentSpec(docPath, guid, AllowSave: true)] };
            var dirtyDoc = cleanDoc with { IsModified = true };
            var rwPolicy = MakePolicy(tmp, docPath, guid, writeEnabled: true, includeSave: true);
            var planRw = HostLifecycleGuard.Evaluate(reqSave, "sess-01", 4242, [dirtyDoc], [], rwPolicy, ValidIdentity, now, binding);
            Assert.True(planRw.AllowExit);
            Assert.Equal([WritePolicy.NormalizePath(docPath)], planRw.DocumentsToSave);

            // Post-prep recheck passes when clean and zero dialogs
            var postOk = HostLifecycleGuard.EvaluatePostPrep(reqSave, [cleanDoc], [], ValidIdentity, binding);
            Assert.True(postOk.AllowExit);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void Guard_OBS02_RejectsFalseOrMalformedDialogFlag_And_RechecksPostPrepDialogsAndCleanliness()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "cadmcp-lc-obs02-" + Guid.NewGuid().ToString("N"));
        var fixtures = Path.Combine(tmp, "fixtures");
        Directory.CreateDirectory(fixtures);
        try
        {
            var docPath = Path.Combine(fixtures, "QA-LC-01.rvt");
            var resPath = Path.Combine(tmp, "result.json");
            var guid = "f64c890b-c269-429c-a2e8-44ef501caa5a";
            var binding = MakeBinding(tmp, fixtures, docPath, Sha256Of("x"), null, guid);

            string MakeReq(JsonNode? flagVal) => new JsonObject
            {
                ["request_id"] = "lc-obs02",
                ["session_id"] = "sess-01",
                ["pid"] = 4242,
                ["action"] = HostLifecycleGuard.ActionCloseAndExit,
                ["result_path"] = resPath,
                ["refuse_if_unexpected_dialogs"] = flagVal,
                ["expected_documents"] = new JsonArray
                {
                    new JsonObject { ["path"] = docPath, ["creation_guid"] = guid, ["allow_save"] = false },
                },
            }.ToJsonString();

            // false opt-out MUST fail closed
            Assert.Throws<UnauthorizedAccessException>(() =>
                HostLifecycleGuard.ParseAndValidateRequest(MakeReq(JsonValue.Create(false)), "sess-01", 4242, tmp, binding));

            // malformed non-boolean values MUST fail closed
            Assert.Throws<ArgumentException>(() =>
                HostLifecycleGuard.ParseAndValidateRequest(MakeReq(JsonValue.Create("false")), "sess-01", 4242, tmp, binding));
            Assert.Throws<ArgumentException>(() =>
                HostLifecycleGuard.ParseAndValidateRequest(MakeReq(JsonValue.Create(0)), "sess-01", 4242, tmp, binding));
            Assert.Throws<ArgumentException>(() =>
                HostLifecycleGuard.ParseAndValidateRequest(MakeReq(null), "sess-01", 4242, tmp, binding));

            // Omitting refuse_if_unexpected_dialogs remains backward-compatible and still unconditionally refuses dialogs
            var omittedJson = new JsonObject
            {
                ["request_id"] = "lc-obs02-omit",
                ["session_id"] = "sess-01",
                ["pid"] = 4242,
                ["action"] = HostLifecycleGuard.ActionCloseAndExit,
                ["result_path"] = resPath,
                ["expected_documents"] = new JsonArray
                {
                    new JsonObject { ["path"] = docPath, ["creation_guid"] = guid, ["allow_save"] = false },
                },
            }.ToJsonString();
            var req = HostLifecycleGuard.ParseAndValidateRequest(omittedJson, "sess-01", 4242, tmp, binding);
            var cleanDoc = new OpenDocumentSnapshot(docPath, "QA-LC-01", guid, IsActive: true, IsModified: false, IsWorkshared: false, IsFamilyDocument: false);
            var dlg = new CollectorDialogRecord("TaskDialog_Save", "TaskDialogShowingEventArgs", "Save?", false, null, true, "observed_no_override", "test");

            // Dialog during session -> UNEXPECTED_DIALOG
            var evalRef = HostLifecycleGuard.Evaluate(req, "sess-01", 4242, [cleanDoc], [dlg], MakePolicy(tmp, docPath, guid), ValidIdentity, DateTimeOffset.UtcNow, binding);
            Assert.False(evalRef.AllowExit);
            Assert.Equal("UNEXPECTED_DIALOG", evalRef.Code);

            // Dialog popping up DURING Save/Close -> EvaluatePostPrep MUST refuse!
            var postDlg = HostLifecycleGuard.EvaluatePostPrep(req, [cleanDoc], [dlg], ValidIdentity, binding);
            Assert.False(postDlg.AllowExit);
            Assert.Equal("UNEXPECTED_DIALOG_AFTER_PREP", postDlg.Code);

            // Document remaining dirty or untitled right before ExitRevit -> EvaluatePostPrep MUST refuse!
            var postDirty = HostLifecycleGuard.EvaluatePostPrep(req, [cleanDoc with { IsModified = true }], [], ValidIdentity, binding);
            Assert.False(postDirty.AllowExit);
            Assert.Equal("DIRTY_DOCUMENT_AFTER_PREP", postDirty.Code);

            var postUntitled = HostLifecycleGuard.EvaluatePostPrep(req, [cleanDoc with { Path = "" }], [], ValidIdentity, binding);
            Assert.False(postUntitled.AllowExit);
            Assert.Equal("UNRELATED_DOCUMENT_AFTER_PREP", postUntitled.Code);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void Guard_OBS03_EnforcesLaunchBoundDisposableRoot_RejectsOutsideSourceCollisionAndQueueRace()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "cadmcp-lc-obs03-" + Guid.NewGuid().ToString("N"));
        var fixtures = Path.Combine(tmp, "fixtures");
        Directory.CreateDirectory(fixtures);
        try
        {
            var docPath = Path.Combine(fixtures, "QA-LC-01.rvt");
            var customerPath = Path.Combine(tmp, "CustomerOutsideFixtures.rvt");
            var otherDisposable = Path.Combine(fixtures, "OtherNotBound.rvt");
            var resPath = Path.Combine(tmp, "result.json");
            var guid = "f64c890b-c269-429c-a2e8-44ef501caa5a";
            var content = "disposable-bytes";
            File.WriteAllText(docPath, content);
            var docSha = Sha256Of(content);

            // Session binding refuses disposable_root == work_root (no blanket work-root-as-disposable!)
            Assert.Throws<UnauthorizedAccessException>(() =>
                MakeBinding(tmp, tmp, Path.Combine(tmp, "a.rvt"), docSha));

            // Session binding refuses source_model_path == allowed doc path
            Assert.Throws<UnauthorizedAccessException>(() =>
                MakeBinding(tmp, fixtures, docPath, docSha, srcPath: docPath));

            // Session binding refuses source_model_path inside disposable_root
            Assert.Throws<UnauthorizedAccessException>(() =>
                MakeBinding(tmp, fixtures, docPath, docSha, srcPath: otherDisposable));

            // Session binding disk hash mismatch at startup fails closed
            var badHashJson = new JsonObject
            {
                ["schema"] = HostLifecycleGuard.SessionBindingSchema,
                ["session_id"] = "sess-01",
                ["authorized_work_root"] = tmp,
                ["disposable_root"] = fixtures,
                ["issued_utc"] = DateTimeOffset.UtcNow.ToString("O"),
                ["allowed_documents"] = new JsonArray
                {
                    new JsonObject { ["path"] = docPath, ["expected_sha256_at_start"] = new string('0', 64) },
                },
            }.ToJsonString();
            Assert.Throws<InvalidDataException>(() =>
                HostLifecycleGuard.ParseAndValidateSessionBinding(badHashJson, "sess-01", tmp, ValidIdentity, verifyDiskHash: true));

            var binding = MakeBinding(tmp, fixtures, docPath, docSha, Path.Combine(Path.GetTempPath(), "orig.rvt"), guid);

            // Shutdown request naming a document outside disposable_root MUST be rejected
            var outsideDocReq = new JsonObject
            {
                ["request_id"] = "lc-outside-doc",
                ["session_id"] = "sess-01",
                ["pid"] = 4242,
                ["action"] = HostLifecycleGuard.ActionCloseAndExit,
                ["result_path"] = resPath,
                ["expected_documents"] = new JsonArray
                {
                    new JsonObject { ["path"] = customerPath, ["creation_guid"] = guid, ["allow_save"] = false },
                },
            }.ToJsonString();
            Assert.Throws<UnauthorizedAccessException>(() =>
                HostLifecycleGuard.ParseAndValidateRequest(outsideDocReq, "sess-01", 4242, tmp, binding));

            // Shutdown request naming an unbound document inside disposable_root MUST be rejected
            var unboundDocReq = new JsonObject
            {
                ["request_id"] = "lc-unbound-doc",
                ["session_id"] = "sess-01",
                ["pid"] = 4242,
                ["action"] = HostLifecycleGuard.ActionCloseAndExit,
                ["result_path"] = resPath,
                ["expected_documents"] = new JsonArray
                {
                    new JsonObject { ["path"] = otherDisposable, ["creation_guid"] = guid, ["allow_save"] = false },
                },
            }.ToJsonString();
            Assert.Throws<UnauthorizedAccessException>(() =>
                HostLifecycleGuard.ParseAndValidateRequest(unboundDocReq, "sess-01", 4242, tmp, binding));

            // Empty expected_documents rejected
            var emptyDocsReq = new JsonObject
            {
                ["request_id"] = "lc-empty-docs",
                ["session_id"] = "sess-01",
                ["pid"] = 4242,
                ["action"] = HostLifecycleGuard.ActionCloseAndExit,
                ["result_path"] = resPath,
                ["expected_documents"] = new JsonArray(),
            }.ToJsonString();
            Assert.Throws<ArgumentException>(() =>
                HostLifecycleGuard.ParseAndValidateRequest(emptyDocsReq, "sess-01", 4242, tmp, binding));

            // LifecycleQueueLatch state machine prevents concurrent writes during evaluation & permanently after exit
            var latch = new LifecycleQueueLatch();
            Assert.False(latch.IsBlockingNewWork);
            Assert.True(latch.TryBeginEvaluation());
            Assert.True(latch.IsBlockingNewWork);
            Assert.False(latch.TryBeginEvaluation()); // second concurrent evaluation rejected
            Assert.True(latch.CancelEvaluation()); // refused shutdown releases latch
            Assert.False(latch.IsBlockingNewWork);
            Assert.True(latch.TryBeginEvaluation());
            Assert.True(latch.MarkExitPosted()); // posted ExitRevit permanently locks queue
            Assert.True(latch.IsBlockingNewWork);
            Assert.True(latch.IsExitPosted);
            Assert.False(latch.CancelEvaluation()); // cannot reopen after exit posted
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void Guard_RefusesDirtyUnapprovedUnrelatedDialogPidSessionAndNonCanonicalPaths()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "cadmcp-lc-neg-" + Guid.NewGuid().ToString("N"));
        var fixtures = Path.Combine(tmp, "fixtures");
        Directory.CreateDirectory(fixtures);
        try
        {
            var docPath = Path.Combine(fixtures, "QA-LC-01.rvt");
            var otherPath = Path.Combine(fixtures, "CustomerModel.rvt");
            var resPath = Path.Combine(tmp, "result.json");
            var guid = "f64c890b-c269-429c-a2e8-44ef501caa5a";
            var otherGuid = "11111111-2222-3333-4444-555555555555";
            var now = DateTimeOffset.UtcNow;

            var req = new HostShutdownRequest(
                "lc-neg-1", "sess-01", 4242, HostLifecycleGuard.ActionCloseAndExit,
                [new ExpectedDocumentSpec(docPath, guid, AllowSave: false)],
                resPath);

            var cleanDoc = new OpenDocumentSnapshot(docPath, "QA-LC-01", guid, IsActive: true, IsModified: false, IsWorkshared: false, IsFamilyDocument: false);
            var rwPolicy = MakePolicy(tmp, docPath, guid, writeEnabled: true, includeSave: true);

            Assert.Equal("DIRTY_DOCUMENT_REFUSED", HostLifecycleGuard.Evaluate(req, "sess-01", 4242, [cleanDoc with { IsModified = true }], [], rwPolicy, ValidIdentity, now).Code);

            var reqAllowSave = req with { ExpectedDocuments = [new ExpectedDocumentSpec(docPath, guid, AllowSave: true)] };
            Assert.Equal(ErrorCodes.WriteNotApproved, HostLifecycleGuard.Evaluate(reqAllowSave, "sess-01", 4242, [cleanDoc with { IsModified = true }], [], MakePolicy(tmp, docPath, guid, writeEnabled: false), ValidIdentity, now).Code);
            Assert.Equal(ErrorCodes.WriteNotApproved, HostLifecycleGuard.Evaluate(reqAllowSave, "sess-01", 4242, [cleanDoc with { IsModified = true }], [], MakePolicy(tmp, docPath, guid, writeEnabled: true, expires: now.AddMinutes(-5)), ValidIdentity, now).Code);

            var extraDoc = new OpenDocumentSnapshot(otherPath, "CustomerModel", otherGuid, IsActive: false, IsModified: false, IsWorkshared: false, IsFamilyDocument: false);
            Assert.Equal("UNRELATED_DOCUMENT_OPEN", HostLifecycleGuard.Evaluate(req, "sess-01", 4242, [cleanDoc, extraDoc], [], rwPolicy, ValidIdentity, now).Code);

            var untitled = new OpenDocumentSnapshot("", "Project1", otherGuid, IsActive: false, IsModified: true, IsWorkshared: false, IsFamilyDocument: false);
            Assert.Equal("UNRELATED_DOCUMENT_OPEN", HostLifecycleGuard.Evaluate(req, "sess-01", 4242, [cleanDoc, untitled], [], rwPolicy, ValidIdentity, now).Code);

            Assert.Equal("DOCUMENT_IDENTITY_MISMATCH", HostLifecycleGuard.Evaluate(req, "sess-01", 4242, [cleanDoc with { CreationGuid = otherGuid }], [], rwPolicy, ValidIdentity, now).Code);

            var dlg = new CollectorDialogRecord("TaskDialog_Save", "TaskDialogShowingEventArgs", "Save?", false, null, true, "observed_no_override", "test");
            Assert.Equal("UNEXPECTED_DIALOG", HostLifecycleGuard.Evaluate(req, "sess-01", 4242, [cleanDoc], [dlg], rwPolicy, ValidIdentity, now).Code);

            Assert.Equal("PID_MISMATCH", HostLifecycleGuard.Evaluate(req, "sess-01", 9999, [cleanDoc], [], rwPolicy, ValidIdentity, now).Code);
            Assert.Equal("SESSION_MISMATCH", HostLifecycleGuard.Evaluate(req, "other-sess", 4242, [cleanDoc], [], rwPolicy, ValidIdentity, now).Code);
            Assert.Equal("WORKSHARED_UNSUPPORTED", HostLifecycleGuard.Evaluate(req, "sess-01", 4242, [cleanDoc with { IsWorkshared = true }], [], rwPolicy, ValidIdentity, now).Code);
            Assert.Equal("NON_CANONICAL_DOCUMENT_PATH", HostLifecycleGuard.Evaluate(req, "sess-01", 4242, [cleanDoc], [], rwPolicy, new StubPathIdentity(_ => "hard link detected"), now).Code);

            var outsideReq = new JsonObject
            {
                ["request_id"] = "lc-bad-out",
                ["session_id"] = "sess-01",
                ["pid"] = 4242,
                ["action"] = HostLifecycleGuard.ActionCloseAndExit,
                ["result_path"] = Path.Combine(Path.GetTempPath(), "outside.json"),
                ["expected_documents"] = new JsonArray
                {
                    new JsonObject { ["path"] = docPath, ["creation_guid"] = guid },
                },
            }.ToJsonString();
            Assert.Throws<UnauthorizedAccessException>(() =>
                HostLifecycleGuard.ParseAndValidateRequest(outsideReq, "sess-01", 4242, tmp));
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void ProcessCleanupPolicy_OBS01_EnforcesOptInExactIdentityDisposableRootAndNoTreeKill()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "cadmcp-obs01-" + Guid.NewGuid().ToString("N"));
        var dispRoot = Path.Combine(tmp, "fixtures");
        var docPath = Path.Combine(dispRoot, "QA-LC-NEG-01.rvt");
        var srcPath = Path.Combine(tmp, "QA-TPL-ADSK-01.rvt");
        var startUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
        var revitExe = Path.Combine(tmp, "Revit.exe");
        var otherExe = Path.Combine(tmp, "notepad.exe");
        var expectedProc = new ProcessIdentitySnapshot(4242, startUtc, revitExe);

        var validReq = new ProcessCleanupRequest(
            AllowTestDisposableCleanup: true,
            CleanupReason: "Negative dirty-document test completed refusal verification",
            ExpectedProcess: expectedProc,
            ObservedProcess: new ProcessIdentitySnapshot(4242, startUtc.AddMilliseconds(500), revitExe),
            DisposableRoot: dispRoot,
            TargetDocumentPath: docPath,
            SourceModelPath: srcPath,
            HasDisposableProvenance: true,
            EntireProcessTreeRequested: false);

        Assert.True(ProcessCleanupPolicy.Evaluate(validReq).Allowed);

        // 1. Not opted in -> refused (default safe preservation)
        Assert.Equal("CLEANUP_NOT_OPTED_IN", ProcessCleanupPolicy.Evaluate(validReq with { AllowTestDisposableCleanup = false }).Code);
        // 2. Empty reason -> refused
        Assert.Equal("CLEANUP_REASON_REQUIRED", ProcessCleanupPolicy.Evaluate(validReq with { CleanupReason = " " }).Code);
        // 3. Process-tree kill -> forbidden
        Assert.Equal("PROCESS_TREE_KILL_FORBIDDEN", ProcessCleanupPolicy.Evaluate(validReq with { EntireProcessTreeRequested = true }).Code);
        // 4. Unmanaged document -> refused
        Assert.Equal("UNMANAGED_DOCUMENT_REFUSED", ProcessCleanupPolicy.Evaluate(validReq with { HasDisposableProvenance = false }).Code);
        // 5. Outside disposable root -> refused
        Assert.Equal("DOCUMENT_OUTSIDE_DISPOSABLE_ROOT", ProcessCleanupPolicy.Evaluate(validReq with { TargetDocumentPath = srcPath }).Code);
        // 6. PID reuse (StartTime drifted) -> refused!
        Assert.Equal("PID_REUSE_DETECTED", ProcessCleanupPolicy.Evaluate(validReq with { ObservedProcess = expectedProc with { StartTimeUtc = startUtc.AddSeconds(10) } }).Code);
        // 7. Unrelated process (executable mismatch) -> refused!
        Assert.Equal("UNRELATED_PROCESS_DETECTED", ProcessCleanupPolicy.Evaluate(validReq with { ObservedProcess = expectedProc with { ExecutablePath = otherExe } }).Code);
        // 8. Different PID -> refused!
        Assert.Equal("PID_MISMATCH", ProcessCleanupPolicy.Evaluate(validReq with { ObservedProcess = expectedProc with { Pid = 9999 } }).Code);
    }

    [Fact]
    public void HostSessionAcceptance_OBS04_FailsClosedOnBadIdsStaleTruthyStringsHashesExitAndSeparatesNegativeCleanup()
    {
        var now = DateTimeOffset.UtcNow;
        var guid = "f64c890b-c269-429c-a2e8-44ef501caa5a";
        var docPath = @"C:\Temp\work\fixtures\QA-LC-RO-01.rvt";
        var shaA = new string('a', 64);
        var shaB = new string('b', 64);

        string GoodResultJson(bool ok = true, string verdict = "ALLOW_EXIT", string code = "ALLOW_EXIT", bool exitPosted = true, string reqId = "req-1", string sessId = "sess-1", int pid = 4242, string docGuid = "f64c890b-c269-429c-a2e8-44ef501caa5a") =>
            new JsonObject
            {
                ["request_id"] = reqId,
                ["session_id"] = sessId,
                ["pid"] = pid,
                ["ok"] = ok,
                ["guard_verdict"] = verdict,
                ["code"] = code,
                ["exit_command_posted"] = exitPosted,
                ["documents_before"] = new JsonArray
                {
                    new JsonObject { ["path"] = "QA-LC-RO-01.rvt", ["full_path"] = docPath, ["creation_guid"] = docGuid },
                },
            }.ToJsonString();

        var goodRo = new HostSessionAcceptanceEvidence(
            ExpectedMode: HostSessionAcceptance.ModeReadOnly,
            ExpectedSessionId: "sess-1",
            ExpectedRequestId: "req-1",
            LaunchedPid: 4242,
            LaunchedProcessStartUtc: now.AddMinutes(-1),
            ExpectedDocumentPath: docPath,
            ExpectedCreationGuid: guid,
            ExpectedScopeState: "revoked",
            ActualScopeState: "revoked",
            ExpectedRefusalCode: null,
            HostHandshakeOk: true,
            AllBatchesPassed: true,
            RequestPublishedUtc: now,
            ShutdownResultExists: true,
            ShutdownResultLastWriteUtc: now.AddSeconds(1),
            ShutdownResultJson: GoodResultJson(),
            ProcessStayedAliveAfterRefusal: false,
            GracefulExited: true,
            EmergencyKilled: false,
            ExitCode: 0,
            ProcessStillRunningAtEnd: false,
            PipeDisappeared: true,
            FileHandleReleased: true,
            ManifestsRestoredIdentically: true,
            LiveSessionPreserved: false,
            SourceSha256Before: shaA,
            SourceSha256After: shaA,
            DocSha256Before: shaA,
            DocSha256After: shaA);

        Assert.True(HostSessionAcceptance.Evaluate(goodRo).Passed);

        // Wrong request_id / session_id / pid / creation_guid
        Assert.Contains(HostSessionAcceptance.Evaluate(goodRo with { ShutdownResultJson = GoodResultJson(reqId: "wrong") }).Failures, f => f.StartsWith("REQUEST_ID_MISMATCH"));
        Assert.Contains(HostSessionAcceptance.Evaluate(goodRo with { ShutdownResultJson = GoodResultJson(sessId: "wrong") }).Failures, f => f.StartsWith("SESSION_ID_MISMATCH"));
        Assert.Contains(HostSessionAcceptance.Evaluate(goodRo with { ShutdownResultJson = GoodResultJson(pid: 9999) }).Failures, f => f.StartsWith("RESULT_PID_MISMATCH"));
        Assert.Contains(HostSessionAcceptance.Evaluate(goodRo with { ShutdownResultJson = GoodResultJson(docGuid: "11111111-2222-3333-4444-555555555555") }).Failures, f => f.StartsWith("RESULT_DOCUMENT_IDENTITY_MISMATCH"));

        // Truthy string "true" instead of strict JSON bool -> MUST fail!
        var truthyStringJson = GoodResultJson().Replace("\"ok\":true", "\"ok\":\"true\"");
        Assert.Contains(HostSessionAcceptance.Evaluate(goodRo with { ShutdownResultJson = truthyStringJson }).Failures, f => f.StartsWith("RESULT_OK_NOT_BOOL"));

        // Stale timestamp, wrong hash, nonzero exit, killed ordinary run, manifest restore failure
        Assert.Contains(HostSessionAcceptance.Evaluate(goodRo with { ShutdownResultLastWriteUtc = now.AddSeconds(-30) }).Failures, f => f.StartsWith("STALE_SHUTDOWN_RESULT"));
        Assert.Contains(HostSessionAcceptance.Evaluate(goodRo with { DocSha256After = shaB }).Failures, f => f.StartsWith("READ_ONLY_DOC_HASH_CHANGED"));
        Assert.Contains(HostSessionAcceptance.Evaluate(goodRo with { SourceSha256After = shaB }).Failures, f => f.StartsWith("SOURCE_HASH_CHANGED_OR_MISSING"));
        Assert.Contains(HostSessionAcceptance.Evaluate(goodRo with { ExitCode = 1 }).Failures, f => f.StartsWith("NONZERO_EXIT_CODE"));
        Assert.Contains(HostSessionAcceptance.Evaluate(goodRo with { EmergencyKilled = true }).Failures, f => f.StartsWith("FORCED_TERMINATION_NEVER_PASS"));
        Assert.Contains(HostSessionAcceptance.Evaluate(goodRo with { ManifestsRestoredIdentically = false }).Failures, f => f.StartsWith("MANIFEST_RESTORATION_FAILED"));

        // Authorized write requiring independent verification must fail if not independently verified
        var writeEv = goodRo with
        {
            ExpectedMode = HostSessionAcceptance.ModeAuthorizedWrite,
            ExpectedScopeState = "approved",
            ActualScopeState = "approved",
            DocSha256After = shaB,
            RequireIndependentWriteVerification = true,
            IndependentWriteVerified = false,
        };
        Assert.Contains(HostSessionAcceptance.Evaluate(writeEv).Failures, f => f.StartsWith("INDEPENDENT_WRITE_NOT_VERIFIED"));
        Assert.True(HostSessionAcceptance.Evaluate(writeEv with { IndependentWriteVerified = true }).Passed);

        // Negative refusal separates RefusalPassed from DisposableCleanupVerdict
        var negResJson = GoodResultJson(ok: false, verdict: "REFUSED", code: "DIRTY_DOCUMENT_REFUSED", exitPosted: false);
        var negNoCleanup = goodRo with
        {
            ExpectedMode = HostSessionAcceptance.ModeNegativeRefusal,
            ExpectedScopeState = "approved",
            ActualScopeState = "approved",
            ExpectedRefusalCode = "DIRTY_DOCUMENT_REFUSED",
            ShutdownResultJson = negResJson,
            ProcessStayedAliveAfterRefusal = true,
            GracefulExited = false,
            EmergencyKilled = false,
            ExitCode = null,
            ProcessStillRunningAtEnd = true,
            PipeDisappeared = false,
            FileHandleReleased = false,
            ManifestsRestoredIdentically = false,
            LiveSessionPreserved = true,
            CleanupRequested = false,
        };
        var vNoCleanup = HostSessionAcceptance.Evaluate(negNoCleanup);
        Assert.True(vNoCleanup.Passed);
        Assert.True(vNoCleanup.RefusalPassed);
        Assert.Equal("NOT_REQUESTED", vNoCleanup.DisposableCleanupVerdict);

        // Negative refusal WITH separately authorized cleanup succeeding
        var negWithCleanup = negNoCleanup with
        {
            EmergencyKilled = true,
            ProcessStillRunningAtEnd = false,
            PipeDisappeared = true,
            FileHandleReleased = true,
            ManifestsRestoredIdentically = true,
            LiveSessionPreserved = false,
            CleanupRequested = true,
            CleanupSucceeded = true,
            CleanupCode = "ALLOW_SINGLE_PROCESS_DISPOSABLE_CLEANUP",
        };
        var vWithCleanup = HostSessionAcceptance.Evaluate(negWithCleanup);
        Assert.True(vWithCleanup.Passed);
        Assert.True(vWithCleanup.RefusalPassed);
        Assert.Equal("CLEANED_UP_DISPOSABLE", vWithCleanup.DisposableCleanupVerdict);

        // Negative refusal where cleanup failed -> RefusalPassed is STILL true, but overall Passed is false & CleanupVerdict fails!
        var vCleanupFail = HostSessionAcceptance.Evaluate(negWithCleanup with { CleanupSucceeded = false, CleanupCode = "PID_REUSE_DETECTED" });
        Assert.False(vCleanupFail.Passed);
        Assert.True(vCleanupFail.RefusalPassed);
        Assert.Equal("CLEANUP_DENIED_OR_FAILED", vCleanupFail.DisposableCleanupVerdict);

        // Negative refusal where Revit exited anyway -> RefusalPassed MUST be false!
        var vBadRefusal = HostSessionAcceptance.Evaluate(negWithCleanup with { ProcessStayedAliveAfterRefusal = false });
        Assert.False(vBadRefusal.RefusalPassed);
        Assert.False(vBadRefusal.Passed);
    }

    [Fact]
    public void HostSessionAcceptance_DM06_OBS02_DocumentIdentityIsFullPathPlusGuidNotFileName()
    {
        // DM051-OBS-02 (DM-06): the shutdown result must name the expected document by its full path (separators
        // normalized, drive-letter paths case-insensitive) AND CreationGUID; a file-name match alone is not identity.
        var now = DateTimeOffset.UtcNow;
        const string guid = "f64c890b-c269-429c-a2e8-44ef501caa5a";
        const string otherGuid = "11111111-2222-3333-4444-555555555555";
        const string docPath = @"C:\Temp\work\fixtures\QA-LC-RO-01.rvt";
        var sha = new string('a', 64);

        static JsonObject Doc(string? fullPath, string name = "QA-LC-RO-01.rvt", string g = guid)
        {
            var o = new JsonObject { ["path"] = name, ["creation_guid"] = g };
            if (fullPath is not null)
                o["full_path"] = fullPath;
            return o;
        }

        static string Result(params JsonObject[] docs) => new JsonObject
        {
            ["request_id"] = "req-1",
            ["session_id"] = "sess-1",
            ["pid"] = 4242,
            ["ok"] = true,
            ["guard_verdict"] = "ALLOW_EXIT",
            ["code"] = "ALLOW_EXIT",
            ["exit_command_posted"] = true,
            ["documents_before"] = new JsonArray(docs.Select(d => (JsonNode)d).ToArray()),
        }.ToJsonString();

        var ev = new HostSessionAcceptanceEvidence(
            ExpectedMode: HostSessionAcceptance.ModeReadOnly,
            ExpectedSessionId: "sess-1",
            ExpectedRequestId: "req-1",
            LaunchedPid: 4242,
            LaunchedProcessStartUtc: now.AddMinutes(-1),
            ExpectedDocumentPath: docPath,
            ExpectedCreationGuid: guid,
            ExpectedScopeState: "revoked",
            ActualScopeState: "revoked",
            ExpectedRefusalCode: null,
            HostHandshakeOk: true,
            AllBatchesPassed: true,
            RequestPublishedUtc: now,
            ShutdownResultExists: true,
            ShutdownResultLastWriteUtc: now.AddSeconds(1),
            ShutdownResultJson: Result(Doc(docPath)),
            ProcessStayedAliveAfterRefusal: false,
            GracefulExited: true,
            EmergencyKilled: false,
            ExitCode: 0,
            ProcessStillRunningAtEnd: false,
            PipeDisappeared: true,
            FileHandleReleased: true,
            ManifestsRestoredIdentically: true,
            LiveSessionPreserved: false,
            SourceSha256Before: sha,
            SourceSha256After: sha,
            DocSha256Before: sha,
            DocSha256After: sha);

        bool Passes(string json) => HostSessionAcceptance.Evaluate(ev with { ShutdownResultJson = json }).Passed;
        bool IdentityFails(string json) => HostSessionAcceptance.Evaluate(ev with { ShutdownResultJson = json }).Failures
            .Any(f => f.StartsWith("RESULT_DOCUMENT_IDENTITY_MISMATCH", StringComparison.Ordinal));

        // Positive: exact full path; separator / case variant of the same drive-letter path; unrelated extra document.
        Assert.True(Passes(Result(Doc(docPath))));
        Assert.True(Passes(Result(Doc("c:/temp/WORK/fixtures/qa-lc-ro-01.rvt"))));
        Assert.True(Passes(Result(Doc(@"C:\Other\Unrelated.rvt", "Unrelated.rvt", otherGuid), Doc(docPath))));

        // Negative: same file name and GUID in another directory (e.g. the source model or another copy).
        Assert.True(IdentityFails(Result(Doc(@"C:\Temp\source\QA-LC-RO-01.rvt"))));
        // Negative: result without full_path (pre-DM-06 host, file name only).
        Assert.True(IdentityFails(Result(Doc(null))));
        // Negative: the expected document plus a same-name/same-GUID copy elsewhere is ambiguous.
        Assert.True(IdentityFails(Result(Doc(docPath), Doc(@"D:\copy\QA-LC-RO-01.rvt"))));
        // Negative: right full path but another GUID, or an inconsistent file-name field.
        Assert.True(IdentityFails(Result(Doc(docPath, g: otherGuid))));
        Assert.True(IdentityFails(Result(Doc(docPath, name: "Other.rvt"))));
        // Negative: malformed (non-object) entry.
        Assert.True(IdentityFails(Result(Doc(docPath)).Replace("\"documents_before\":[", "\"documents_before\":[\"x\",")));

        Assert.Equal(@"C:\TEMP\A\B.RVT", HostSessionAcceptance.NormalizeDocumentPathKey("c:/temp/a/b.rvt/"));
        Assert.Equal("/srv/fixtures/B.rvt", HostSessionAcceptance.NormalizeDocumentPathKey("/srv/fixtures/B.rvt").Replace('\\', '/'));
    }
}
