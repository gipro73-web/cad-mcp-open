using System.Text;
using System.Text.Json.Nodes;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using CadMcp.Host.Core.Collector;

namespace CadMcp.RevitCollector;

/// <summary>
/// Independent, strictly read-only Revit 2027 <see cref="IExternalApplication"/> collector (DM-04 Part B, hardened in DM-05 Part A).
/// Activated ONLY when <c>CADMCP_COLLECTOR_REQUEST</c> points to a validated canonical JSON request targeting a disposable copy.
/// Safety guarantees (DM04-OBS-01..03):
/// <list type="bullet">
///   <item>Never opens a write transaction, never saves or modifies any model, never references <c>CadMcp.RevitHost</c>.</item>
///   <item>Never writes to an unvalidated fallback path from malformed requests (no <c>TryExtractFallbackOutPath</c>).</item>
///   <item>Uses <see cref="CollectorDialogPolicy.Default"/> (zero automatic dialog overrides by default; any unexpected dialog fails closed).</item>
///   <item>Checks <c>doc.Close(false)</c> return value and exceptions (never swallows close failure).</item>
///   <item>Verifies model SHA-256 before open and after close, verifies expected document identity when supplied.</item>
///   <item>Posts <see cref="PostableCommand.ExitRevit"/> on first idle tick; records explicit exit failure sentinel if unavailable/throws.</item>
/// </list>
/// </summary>
public sealed class CollectorApp : IExternalApplication
{
    public const string RequestEnvVar = "CADMCP_COLLECTOR_REQUEST";
    public const string CollectorEngine = "CadMcp.RevitCollector/0.1.0";

    private UIControlledApplication? _uiControlled;
    private string? _requestPath;
    private string? _validatedOutputPath;
    private bool _exitPosted;
    private readonly List<CollectorDialogRecord> _dialogs = [];
    private readonly CollectorDialogPolicy _dialogPolicy = CollectorDialogPolicy.Default;

    public Result OnStartup(UIControlledApplication application)
    {
        _requestPath = Environment.GetEnvironmentVariable(RequestEnvVar);
        if (string.IsNullOrWhiteSpace(_requestPath))
            return Result.Succeeded;

        _uiControlled = application;
        application.DialogBoxShowing += OnDialogBoxShowing;
        application.ControlledApplication.ApplicationInitialized += OnApplicationInitialized;
        return Result.Succeeded;
    }

    public Result OnShutdown(UIControlledApplication application)
    {
        if (_uiControlled is not null)
        {
            _uiControlled.DialogBoxShowing -= OnDialogBoxShowing;
            _uiControlled.ControlledApplication.ApplicationInitialized -= OnApplicationInitialized;
            _uiControlled.Idling -= OnIdlingExit;
        }
        return Result.Succeeded;
    }

    private void OnDialogBoxShowing(object? sender, DialogBoxShowingEventArgs e)
    {
        try
        {
            var dialogId = e.DialogId ?? "";
            var dialogType = e.GetType().Name;
            string? message = e is TaskDialogShowingEventArgs tde ? tde.Message : null;
            var decision = _dialogPolicy.Evaluate(dialogId, dialogType, message);

            var overridden = false;
            if (decision.ShouldOverride && decision.OverrideResult.HasValue)
            {
                overridden = e.OverrideResult(decision.OverrideResult.Value);
            }

            _dialogs.Add(new CollectorDialogRecord(
                DialogId: dialogId,
                DialogType: dialogType,
                Message: message,
                Overridden: overridden,
                OverrideResult: overridden ? decision.OverrideResult : null,
                Blocking: decision.IsBlocking || !overridden,
                Action: decision.Action,
                Reason: decision.Reason));
        }
        catch (Exception ex)
        {
            _dialogs.Add(new CollectorDialogRecord(
                DialogId: e.DialogId ?? "",
                DialogType: e.GetType().Name,
                Message: ex.Message,
                Overridden: false,
                OverrideResult: null,
                Blocking: true,
                Action: "dialog_handler_exception",
                Reason: ex.ToString()));
        }
    }

    private void OnApplicationInitialized(object? sender, ApplicationInitializedEventArgs e)
    {
        var dbApp = sender as Application;
        if (dbApp is null || string.IsNullOrWhiteSpace(_requestPath))
            return;

        try
        {
            ExecuteRequest(dbApp, _requestPath);
        }
        finally
        {
            if (_uiControlled is not null)
                _uiControlled.Idling += OnIdlingExit;
        }
    }

    private void OnIdlingExit(object? sender, IdlingEventArgs e)
    {
        if (_exitPosted) return;
        _exitPosted = true;
        if (_uiControlled is not null)
            _uiControlled.Idling -= OnIdlingExit;

        if (sender is not UIApplication uiApp)
        {
            RecordExitFailure("Idling sender was not UIApplication; cannot post ExitRevit.");
            return;
        }

        try
        {
            var exitCmd = RevitCommandId.LookupPostableCommandId(PostableCommand.ExitRevit);
            if (exitCmd is null)
            {
                RecordExitFailure("PostableCommand.ExitRevit lookup returned null.");
                return;
            }
            if (!uiApp.CanPostCommand(exitCmd))
            {
                RecordExitFailure("UIApplication.CanPostCommand(PostableCommand.ExitRevit) returned false.");
                return;
            }
            uiApp.PostCommand(exitCmd);
        }
        catch (Exception ex)
        {
            RecordExitFailure("UIApplication.PostCommand(PostableCommand.ExitRevit) threw: " + ex);
        }
    }

    private void RecordExitFailure(string message)
    {
        WriteDiagnosticLog("EXIT_COMMAND_FAILED: " + message);
        if (!string.IsNullOrWhiteSpace(_validatedOutputPath))
        {
            try
            {
                var sentinelPath = _validatedOutputPath + ".exit-error.txt";
                CollectorRequestValidator.CheckNoReparseOrSymlinkInChain(sentinelPath, "exit_error");
                File.WriteAllText(sentinelPath, message + Environment.NewLine, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                WriteDiagnosticLog("Failed to write exit-error sentinel: " + ex.Message);
            }
        }
    }

    private void ExecuteRequest(Application app, string requestPath)
    {
        var started = DateTime.UtcNow.ToString("O");
        CollectorRequest req;
        try
        {
            req = CollectorRequestValidator.LoadAndValidate(requestPath);
            _validatedOutputPath = req.OutputPath;
            CollectorRequestValidator.RemoveStaleOutput(req.OutputPath);
        }
        catch (Exception ex)
        {
            // DM04-OBS-01: NEVER extract or write to an unvalidated fallback path from a malformed/invalid request.
            WriteDiagnosticLog($"REQUEST_VALIDATION_FAILED ({requestPath}): {ex}");
            return;
        }

        var outObj = new JsonObject
        {
            ["started"] = started,
            ["revit_build"] = app.VersionBuild,
            ["revit_version"] = app.VersionNumber,
            ["model"] = Path.GetFileName(req.ModelPath),
            ["collector"] = CollectorEngine,
            ["mode"] = req.Mode,
            ["request_id"] = req.RequestId,
            ["write_transactions"] = 0,
            ["document_closed"] = false,
            ["ok"] = false,
        };

        var errors = new List<string>();
        string? shaBefore = null;
        Document? doc = null;
        var docOpened = false;
        var docClosed = false;

        try
        {
            shaBefore = CollectorRequestValidator.VerifyModelBeforeOpen(req);
            outObj["model_sha256_before"] = shaBefore;

            var invVersion = req.Mode switch
            {
                CollectorModes.TagParams => TagParamsSnapshotCollector.SnapshotVersion,
                CollectorModes.AdskInventory => AdskKzhInventoryCollector.InventoryVersion,
                CollectorModes.DraftingInventory => KzhDraftingInventoryCollector.InventoryVersion,
                CollectorModes.ModelSnapshot => ModelSnapshotCollector.SnapshotVersion,
                _ => throw new ArgumentException($"Unsupported mode: {req.Mode}"),
            };
            outObj["inventory"] = invVersion;

            var modelPath = ModelPathUtils.ConvertUserVisiblePathToModelPath(req.ModelPath);
            doc = app.OpenDocumentFile(modelPath, new OpenOptions());
            docOpened = doc is not null;
            if (doc is null)
                throw new InvalidOperationException("OpenDocumentFile returned null.");

            var actualTitle = doc.Title;
            var actualGuid = doc.CreationGUID.ToString("D");
            outObj["document_title"] = actualTitle;
            outObj["creation_guid"] = actualGuid;

            CollectorRequestValidator.VerifyOpenedDocumentIdentity(req, actualTitle, actualGuid);

            JsonObject data = req.Mode switch
            {
                CollectorModes.TagParams => TagParamsSnapshotCollector.Collect(doc, req),
                CollectorModes.AdskInventory => AdskKzhInventoryCollector.Collect(doc, req),
                CollectorModes.DraftingInventory => KzhDraftingInventoryCollector.Collect(doc),
                CollectorModes.ModelSnapshot => ModelSnapshotCollector.Collect(doc, req),
                _ => throw new ArgumentException($"Unsupported mode: {req.Mode}"),
            };

            outObj["data"] = data;
            outObj["ok"] = true;
        }
        catch (Exception ex)
        {
            outObj["ok"] = false;
            errors.Add(ex.ToString());
        }
        finally
        {
            if (doc is not null)
            {
                try
                {
                    // DM04-OBS-03: verify Close(false) return value; never swallow close failure.
                    docClosed = doc.Close(false);
                    if (!docClosed)
                    {
                        outObj["ok"] = false;
                        outObj["document_close_error"] = "Document.Close(false) returned false.";
                        errors.Add("DOCUMENT_CLOSE_FAILED: Document.Close(false) returned false.");
                    }
                }
                catch (Exception closeEx)
                {
                    docClosed = false;
                    outObj["ok"] = false;
                    outObj["document_close_error"] = closeEx.ToString();
                    errors.Add("DOCUMENT_CLOSE_FAILED: " + closeEx);
                }
            }
            else if (!docOpened)
            {
                docClosed = false;
            }
        }

        outObj["document_closed"] = docClosed;

        if (shaBefore is not null && File.Exists(req.ModelPath))
        {
            var shaAfter = CollectorRequestValidator.ComputeSha256Hex(req.ModelPath);
            outObj["model_sha256_after"] = shaAfter;
            if (!string.Equals(shaBefore, shaAfter, StringComparison.Ordinal))
            {
                outObj["ok"] = false;
                errors.Add($"READ_ONLY_VIOLATION: model SHA-256 changed from {shaBefore} to {shaAfter}.");
            }
        }

        var blockingDialogs = _dialogs.Count(d => d.Blocking);
        outObj["blocking_dialogs"] = blockingDialogs;
        if (_dialogs.Count > 0)
        {
            var dArr = new JsonArray();
            foreach (var d in _dialogs)
            {
                dArr.Add(new JsonObject
                {
                    ["dialog_id"] = d.DialogId,
                    ["dialog_type"] = d.DialogType,
                    ["message"] = d.Message,
                    ["overridden"] = d.Overridden,
                    ["override_result"] = d.OverrideResult,
                    ["blocking"] = d.Blocking,
                    ["action"] = d.Action,
                    ["reason"] = d.Reason,
                });
            }
            outObj["dialogs"] = dArr;
        }
        if (blockingDialogs > 0)
        {
            outObj["ok"] = false;
            errors.Add($"UNEXPECTED_DIALOG: {blockingDialogs} non-allowlisted/blocking dialog(s) occurred during read-only collection.");
        }

        if (errors.Count > 0)
        {
            outObj["error"] = string.Join(Environment.NewLine, errors);
        }

        outObj["finished"] = DateTime.UtcNow.ToString("O");
        try
        {
            CollectorRequestValidator.WriteJsonAtomically(req.OutputPath, outObj);
        }
        catch (Exception writeEx)
        {
            WriteDiagnosticLog($"OUTPUT_WRITE_FAILED ({req.OutputPath}): {writeEx}");
        }
    }

    private static void WriteDiagnosticLog(string message)
    {
        try
        {
            var logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CadMcp",
                "collector");
            Directory.CreateDirectory(logDir);
            File.AppendAllText(
                Path.Combine(logDir, "collector.log"),
                DateTime.UtcNow.ToString("O") + " " + message + Environment.NewLine,
                new UTF8Encoding(false));
        }
        catch
        {
            // Diagnostic logging is best-effort only; never throw from Revit event handler.
        }
    }
}
