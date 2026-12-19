using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using CadMcp.Host.Core;
using CadMcp.Host.Core.Collector;
using CadMcp.Host.Core.Lifecycle;

namespace CadMcp.RevitHost;

/// <summary>
/// Operator-launched, launch-bound graceful document close and Revit exit controller (Issue #9 / DM-05.1).
/// Activated ONLY when ALL THREE environment variables (<c>CADMCP_HOST_SHUTDOWN_FILE</c>,
/// <c>CADMCP_HOST_SESSION_ID</c>, and <c>CADMCP_HOST_SESSION_BINDING</c>) are set at Revit process launch time
/// and validate against canonical local disposable paths and starting fixture hashes.
/// Exposes ZERO MCP tools, never alters interactive Revit sessions, unconditionally refuses unexpected modal
/// dialogs (DM05-OBS-02), never silently discards dirty work, prevents pipe writes racing with shutdown
/// via <see cref="HostRuntime"/>'s atomic lifecycle latch, re-verifies dialogs/identity/cleanliness after
/// save/close before posting <see cref="PostableCommand.ExitRevit"/>, and wakes unfocused desktop pumps with
/// bounded Win32 <c>WM_NULL</c> no-op messages.
/// </summary>
internal sealed class HostLifecycleController
{
    public const string ShutdownFileEnvVar = "CADMCP_HOST_SHUTDOWN_FILE";
    public const string SessionIdEnvVar = "CADMCP_HOST_SESSION_ID";
    public const string SessionBindingEnvVar = "CADMCP_HOST_SESSION_BINDING";

    private readonly UIControlledApplication _uic;
    private readonly HostRuntime _runtime;
    private readonly string _shutdownFile;
    private readonly string _workRoot;
    private readonly string _sessionId;
    private readonly HostSessionBinding _sessionBinding;
    private readonly object _dialogGate = new();
    private readonly List<CollectorDialogRecord> _observedDialogs = [];
    private readonly HashSet<string> _handledRequestIds = new(StringComparer.Ordinal);
    private volatile bool _running;
    private Thread? _watcher;

    private HostLifecycleController(
        UIControlledApplication uic,
        HostRuntime runtime,
        string shutdownFile,
        string workRoot,
        string sessionId,
        HostSessionBinding sessionBinding)
    {
        _uic = uic;
        _runtime = runtime;
        _shutdownFile = shutdownFile;
        _workRoot = workRoot;
        _sessionId = sessionId;
        _sessionBinding = sessionBinding;
    }

    public static HostLifecycleController? TryCreate(UIControlledApplication uic, HostRuntime runtime)
    {
        var rawFile = Environment.GetEnvironmentVariable(ShutdownFileEnvVar);
        var sessionId = Environment.GetEnvironmentVariable(SessionIdEnvVar);
        var rawBinding = Environment.GetEnvironmentVariable(SessionBindingEnvVar);
        if (string.IsNullOrWhiteSpace(rawFile) || string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(rawBinding))
            return null;

        try
        {
            var trimmedSession = sessionId.Trim();
            CollectorRequestValidator.ValidateRequestId(trimmedSession);

            var canonicalFile = CollectorRequestValidator.ValidateCanonicalLocalPath(rawFile, ShutdownFileEnvVar);
            if (!string.Equals(Path.GetExtension(canonicalFile), ".json", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"{ShutdownFileEnvVar} must end with .json.");
            CollectorRequestValidator.CheckNoReparseOrSymlinkInChain(canonicalFile, ShutdownFileEnvVar);

            var workRoot = Path.GetDirectoryName(canonicalFile)
                ?? throw new ArgumentException($"{ShutdownFileEnvVar} has no parent directory.");
            CollectorRequestValidator.CheckNoReparseOrSymlinkInChain(workRoot, "lifecycle_work_root");

            var canonicalBinding = CollectorRequestValidator.ValidateCanonicalLocalPath(rawBinding, SessionBindingEnvVar);
            if (!string.Equals(Path.GetExtension(canonicalBinding), ".json", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"{SessionBindingEnvVar} must end with .json.");
            CollectorRequestValidator.CheckNoReparseOrSymlinkInChain(canonicalBinding, SessionBindingEnvVar);
            if (!File.Exists(canonicalBinding))
                throw new FileNotFoundException($"Lifecycle session binding file not found: {canonicalBinding}", canonicalBinding);

            var bindingJson = File.ReadAllText(canonicalBinding, Encoding.UTF8);
            var binding = HostLifecycleGuard.ParseAndValidateSessionBinding(
                bindingJson,
                trimmedSession,
                workRoot,
                PathIdentity.Default,
                verifyDiskHash: true);

            return new HostLifecycleController(uic, runtime, canonicalFile, workRoot, trimmedSession, binding);
        }
        catch (Exception ex)
        {
            HostLog.Write($"lifecycle controller disabled (invalid config/binding): {ex.Message}");
            return null;
        }
    }

    public void Start()
    {
        _running = true;
        _uic.DialogBoxShowing += OnDialogBoxShowing;
        _watcher = new Thread(WatchLoop) { IsBackground = true, Name = "CadMcp.LifecycleWatch" };
        _watcher.Start();
        HostLog.Write($"lifecycle controller active session={_sessionId} bound_docs={_sessionBinding.AllowedDocuments.Count}");
    }

    public void Stop()
    {
        _running = false;
        try { _uic.DialogBoxShowing -= OnDialogBoxShowing; } catch { }
    }

    private void OnDialogBoxShowing(object? sender, DialogBoxShowingEventArgs e)
    {
        // Pure read-only observer: NEVER calls e.OverrideResult(...)!
        try
        {
            var id = e.DialogId ?? "";
            var type = e.GetType().Name;
            string? msg = e is TaskDialogShowingEventArgs tde ? tde.Message : null;
            var rec = new CollectorDialogRecord(
                DialogId: id,
                DialogType: type,
                Message: msg,
                Overridden: false,
                OverrideResult: null,
                Blocking: true,
                Action: "observed_no_override",
                Reason: "Managed host session never auto-overrides modal dialogs.");
            lock (_dialogGate) _observedDialogs.Add(rec);
            HostLog.Write($"lifecycle observed dialog id={id} type={type}");
        }
        catch { }
    }

    private void WatchLoop()
    {
        while (_running)
        {
            try
            {
                if (File.Exists(_shutdownFile))
                {
                    CollectorRequestValidator.CheckNoReparseOrSymlinkInChain(_shutdownFile, ShutdownFileEnvVar);
                    var raw = File.ReadAllText(_shutdownFile, Encoding.UTF8);

                    // DM05-OBS-03: validate request against launch-bound session contract BEFORE consuming trigger or writing any result!
                    HostShutdownRequest req;
                    try
                    {
                        req = HostLifecycleGuard.ParseAndValidateRequest(
                            raw,
                            _sessionId,
                            Environment.ProcessId,
                            _workRoot,
                            _sessionBinding);
                    }
                    catch (Exception ex)
                    {
                        HostLog.Write("lifecycle request rejected (no result written): " + ex.Message);
                        QuarantineTriggerSafely(_shutdownFile, "rejected");
                        continue;
                    }

                    // Stale/wrong-session trigger cannot touch caller result path or unrelated files
                    if (!string.Equals(req.SessionId, _sessionId, StringComparison.Ordinal))
                    {
                        HostLog.Write($"lifecycle trigger ignored (session mismatch: got={req.SessionId}, active={_sessionId})");
                        QuarantineTriggerSafely(_shutdownFile, "stale");
                        continue;
                    }

                    QuarantineTriggerSafely(_shutdownFile, "consumed-" + req.RequestId);

                    if (!_handledRequestIds.Add(req.RequestId))
                    {
                        HostLog.Write($"lifecycle duplicate request_id ignored: {req.RequestId}");
                        continue;
                    }

                    HostLog.Write($"lifecycle shutdown queued request_id={req.RequestId} pid={req.Pid}");
                    _runtime.EnqueueLifecycleAction(uiApp => ExecuteOnRevitUiThread(uiApp, req));
                }
            }
            catch (Exception ex)
            {
                HostLog.Write("lifecycle watch error: " + ex.Message);
            }

            Thread.Sleep(200);
        }
    }

    private void QuarantineTriggerSafely(string triggerPath, string suffix)
    {
        try
        {
            var safeSuffix = new string(suffix.Where(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-').ToArray());
            if (safeSuffix.Length > 64) safeSuffix = safeSuffix[..64];
            var dst = triggerPath + "." + safeSuffix + "." + Guid.NewGuid().ToString("N")[..6];
            CollectorRequestValidator.CheckNoReparseOrSymlinkInChain(triggerPath, ShutdownFileEnvVar);
            if (File.Exists(triggerPath))
                File.Move(triggerPath, dst, overwrite: true);
        }
        catch (Exception ex)
        {
            HostLog.Write("lifecycle trigger quarantine warning: " + ex.Message);
        }
    }

    private static List<OpenDocumentSnapshot> CaptureOpenDocuments(UIApplication app, out List<Document> openDocs)
    {
        var activeDoc = app.ActiveUIDocument?.Document;
        openDocs = [];
        var snapshots = new List<OpenDocumentSnapshot>();

        foreach (Document d in app.Application.Documents)
        {
            if (d.IsLinked) continue;
            openDocs.Add(d);
            snapshots.Add(new OpenDocumentSnapshot(
                Path: d.PathName ?? "",
                Title: d.Title,
                CreationGuid: d.CreationGUID.ToString("D"),
                IsActive: activeDoc is not null && d.Equals(activeDoc),
                IsModified: d.IsModified,
                IsWorkshared: d.IsWorkshared,
                IsFamilyDocument: d.IsFamilyDocument));
        }
        return snapshots;
    }

    private List<CollectorDialogRecord> SnapshotDialogs()
    {
        lock (_dialogGate) return new List<CollectorDialogRecord>(_observedDialogs);
    }

    private void ExecuteOnRevitUiThread(UIApplication app, HostShutdownRequest req)
    {
        var started = DateTimeOffset.UtcNow;

        // DM05-OBS-03: Atomically latch the host runtime queue so zero MCP writes can sneak in between
        // final clean-state check and PostableCommand.ExitRevit.
        if (!_runtime.TryBeginLifecycleEvaluation())
        {
            var busyResult = new JsonObject
            {
                ["request_id"] = req.RequestId,
                ["session_id"] = _sessionId,
                ["pid"] = Environment.ProcessId,
                ["started_utc"] = started.ToString("O"),
                ["guard_verdict"] = "REFUSED",
                ["code"] = "LIFECYCLE_ALREADY_IN_PROGRESS",
                ["reason"] = "Another lifecycle shutdown evaluation or exit is already active.",
                ["ok"] = false,
                ["exit_command_posted"] = false,
                ["finished_utc"] = DateTimeOffset.UtcNow.ToString("O"),
            };
            WriteResultSafely(req.ResultPath, busyResult);
            return;
        }

        var exitPosted = false;
        try
        {
            var snapshots = CaptureOpenDocuments(app, out var openDocs);
            var dialogsCopy = SnapshotDialogs();

            var docsJson = new JsonArray();
            foreach (var s in snapshots)
            {
                docsJson.Add(new JsonObject
                {
                    ["title"] = s.Title,
                    ["path"] = Path.GetFileName(s.Path),
                    // DM051-OBS-02 (DM-06): full path lets the independent verifier bind identity beyond the file name.
                    ["full_path"] = s.Path,
                    ["creation_guid"] = s.CreationGuid,
                    ["is_active"] = s.IsActive,
                    ["is_modified"] = s.IsModified,
                    ["is_workshared"] = s.IsWorkshared,
                });
            }

            var result = new JsonObject
            {
                ["request_id"] = req.RequestId,
                ["session_id"] = _sessionId,
                ["pid"] = Environment.ProcessId,
                ["started_utc"] = started.ToString("O"),
                ["ok"] = false,
                ["exit_command_posted"] = false,
                ["documents_before"] = docsJson,
                ["observed_dialogs"] = dialogsCopy.Count,
            };

            if (_runtime.HasQueuedRequests)
            {
                FailAndWrite(req.ResultPath, result, "PENDING_MCP_REQUESTS_IN_QUEUE",
                    "Refusing exit: concurrent MCP request(s) were queued at shutdown entry.");
                return;
            }

            var policy = WritePolicy.Load();
            var plan = HostLifecycleGuard.Evaluate(
                req,
                _sessionId,
                Environment.ProcessId,
                snapshots,
                dialogsCopy,
                policy,
                PathIdentity.Default,
                DateTimeOffset.UtcNow,
                _sessionBinding);

            result["guard_verdict"] = plan.AllowExit ? "ALLOW_EXIT" : "REFUSED";
            result["code"] = plan.Code;
            result["reason"] = plan.Reason;

            if (!plan.AllowExit)
            {
                result["finished_utc"] = DateTimeOffset.UtcNow.ToString("O");
                WriteResultSafely(req.ResultPath, result);
                HostLog.Write($"lifecycle REFUSED request_id={req.RequestId} code={plan.Code}: {plan.Reason}");
                return;
            }

            var savedList = new JsonArray();
            var closedNonActiveList = new JsonArray();

            try
            {
                // 1. Save explicitly authorized dirty disposable document(s) ONLY, re-checking live WritePolicy at save moment
                foreach (var savePath in plan.DocumentsToSave)
                {
                    var doc = openDocs.First(d => string.Equals(WritePolicy.NormalizePath(d.PathName), savePath, StringComparison.OrdinalIgnoreCase));
                    var livePolicy = WritePolicy.Load();
                    livePolicy.Authorize("doc.save", WritePolicy.NormalizePath(doc.PathName), doc.CreationGUID.ToString("D"), DateTimeOffset.UtcNow);
                    doc.Save();
                    if (doc.IsModified)
                    {
                        FailAndWrite(req.ResultPath, result, "SAVE_INCOMPLETE", $"Document '{doc.Title}' remained IsModified=true after Save().");
                        return;
                    }
                    savedList.Add(doc.Title);
                }

                // 2. Close non-active expected document(s) cleanly with verified return value
                foreach (var closePath in plan.NonActiveDocumentsToClose)
                {
                    var doc = openDocs.First(d => string.Equals(WritePolicy.NormalizePath(d.PathName), closePath, StringComparison.OrdinalIgnoreCase));
                    var closed = doc.Close(false);
                    if (!closed)
                    {
                        FailAndWrite(req.ResultPath, result, "DOCUMENT_CLOSE_FAILED", $"Non-active Document.Close(false) returned false for '{doc.Title}'.");
                        return;
                    }
                    closedNonActiveList.Add(doc.Title);
                }

                // 3. DM05-OBS-02 & OBS-03: Mandatory post-save/post-close recheck of dialogs, document identity,
                //    cleanliness, and queue emptiness immediately BEFORE posting ExitRevit!
                var remainingSnapshots = CaptureOpenDocuments(app, out _);
                var dialogsAfterPrep = SnapshotDialogs();
                result["observed_dialogs"] = dialogsAfterPrep.Count;

                var postPrepPlan = HostLifecycleGuard.EvaluatePostPrep(
                    req,
                    remainingSnapshots,
                    dialogsAfterPrep,
                    PathIdentity.Default,
                    _sessionBinding);

                if (!postPrepPlan.AllowExit)
                {
                    FailAndWrite(req.ResultPath, result, postPrepPlan.Code, postPrepPlan.Reason);
                    return;
                }
            }
            catch (HostError he)
            {
                FailAndWrite(req.ResultPath, result, he.Code, he.Message);
                return;
            }
            catch (Exception ex)
            {
                FailAndWrite(req.ResultPath, result, "LIFECYCLE_EXECUTION_ERROR", ex.GetType().Name + ": " + ex.Message);
                return;
            }

            result["saved_documents"] = savedList;
            result["closed_non_active_documents"] = closedNonActiveList;

            // 4. Post native PostableCommand.ExitRevit directly from ExternalEvent.Execute and wake unfocused UI pump
            //    with standard Win32 WM_NULL (0x0000) no-op message (never WM_CLOSE, never UI automation).
            try
            {
                var exitCmd = RevitCommandId.LookupPostableCommandId(PostableCommand.ExitRevit);
                if (exitCmd is null)
                {
                    FailAndWrite(req.ResultPath, result, "EXIT_COMMAND_FAILED", "PostableCommand.ExitRevit lookup returned null.");
                    return;
                }
                if (!app.CanPostCommand(exitCmd))
                {
                    FailAndWrite(req.ResultPath, result, "EXIT_COMMAND_FAILED", "UIApplication.CanPostCommand(PostableCommand.ExitRevit) returned false.");
                    return;
                }

                app.PostCommand(exitCmd);
                exitPosted = true;
                _runtime.MarkLifecycleExitPosted();
                WakeRevitMessageLoop(app.MainWindowHandle);
                result["ok"] = true;
                result["exit_command_posted"] = true;
                result["finished_utc"] = DateTimeOffset.UtcNow.ToString("O");
                WriteResultSafely(req.ResultPath, result);
                HostLog.Write($"lifecycle PostCommand(ExitRevit) succeeded pid={Environment.ProcessId}");
            }
            catch (Exception ex)
            {
                FailAndWrite(req.ResultPath, result, "EXIT_COMMAND_FAILED", "PostCommand(ExitRevit) threw: " + ex.Message);
            }
        }
        finally
        {
            if (!exitPosted)
                _runtime.CancelLifecycleEvaluation();
        }
    }

    private const uint WmNull = 0x0000;

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private void WakeRevitMessageLoop(IntPtr mainWindowHandle)
    {
        if (mainWindowHandle == IntPtr.Zero) return;
        PostMessage(mainWindowHandle, WmNull, IntPtr.Zero, IntPtr.Zero);
        var h = mainWindowHandle;
        new Thread(() =>
        {
            for (var i = 0; i < 15 && _running; i++)
            {
                Thread.Sleep(250);
                if (!_running) break;
                try { PostMessage(h, WmNull, IntPtr.Zero, IntPtr.Zero); } catch { break; }
            }
        }) { IsBackground = true, Name = "CadMcp.LifecycleWake" }.Start();
    }

    private static void FailAndWrite(string resultPath, JsonObject result, string code, string reason)
    {
        result["ok"] = false;
        result["guard_verdict"] = "REFUSED";
        result["code"] = code;
        result["reason"] = reason;
        result["exit_command_posted"] = false;
        result["finished_utc"] = DateTimeOffset.UtcNow.ToString("O");
        WriteResultSafely(resultPath, result);
        HostLog.Write($"lifecycle failed code={code}: {reason}");
    }

    private static void WriteResultSafely(string resultPath, JsonObject payload)
    {
        try
        {
            CollectorRequestValidator.WriteJsonAtomically(resultPath, payload);
        }
        catch (Exception ex)
        {
            HostLog.Write($"lifecycle result write failed ({resultPath}): {ex.Message}");
        }
    }
}
