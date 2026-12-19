using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CadMcp.Host.Core.Collector;

namespace CadMcp.Host.Core.Lifecycle;

/// <summary>
/// Launch-bound immutable authorization for a single disposable document inside an isolated work root
/// (DM05-OBS-03). Written atomically by the launcher before Revit starts and verified at startup by
/// <c>HostLifecycleController</c>.
/// </summary>
public sealed record AllowedDocumentBinding(
    string Path,
    string ExpectedSha256AtStart,
    string? SourceModelPath = null,
    string? ExpectedCreationGuid = null);

/// <summary>
/// Launch-bound immutable session contract read at Revit startup via <c>CADMCP_HOST_SESSION_BINDING</c>
/// (DM05-OBS-03). Prevents caller-supplied shutdown JSON from escaping the disposable root or targeting
/// arbitrary/customer documents.
/// </summary>
public sealed record HostSessionBinding(
    string SessionId,
    string AuthorizedWorkRoot,
    string DisposableRoot,
    IReadOnlyList<AllowedDocumentBinding> AllowedDocuments,
    DateTimeOffset IssuedUtc);

/// <summary>
/// Expected open document descriptor in an operator-launched graceful shutdown request (Issue #9 / DM-05.1).
/// </summary>
public sealed record ExpectedDocumentSpec(string Path, string CreationGuid, bool AllowSave = false);

/// <summary>
/// Validated local shutdown request written atomically by an unattended launcher for the exact launched Revit process.
/// Note (DM05-OBS-02): unexpected modal dialogs are UNCONDITIONALLY refused; there is no opt-out flag.
/// </summary>
public sealed record HostShutdownRequest(
    string RequestId,
    string SessionId,
    int Pid,
    string Action,
    IReadOnlyList<ExpectedDocumentSpec> ExpectedDocuments,
    string ResultPath);

/// <summary>
/// Read-only snapshot of an open non-linked Revit document captured on the Revit UI thread.
/// </summary>
public sealed record OpenDocumentSnapshot(
    string Path,
    string Title,
    string CreationGuid,
    bool IsActive,
    bool IsModified,
    bool IsWorkshared,
    bool IsFamilyDocument);

/// <summary>
/// Fail-closed evaluation outcome from <see cref="HostLifecycleGuard.Evaluate"/> or
/// <see cref="HostLifecycleGuard.EvaluatePostPrep"/>.
/// </summary>
public sealed record HostShutdownPlan(
    bool AllowExit,
    string Code,
    string Reason,
    IReadOnlyList<string> DocumentsToSave,
    IReadOnlyList<string> NonActiveDocumentsToClose,
    IReadOnlyList<string> Diagnostics);

/// <summary>
/// Atomic lifecycle queue drain/exit latch preventing MCP pipe writes from being enqueued or executed
/// between final clean-state evaluation and <c>PostableCommand.ExitRevit</c> (DM05-OBS-03).
/// </summary>
public sealed class LifecycleQueueLatch
{
    public const int StateOpen = 0;
    public const int StateEvaluating = 1;
    public const int StateExitPosted = 2;

    private int _state = StateOpen;

    public int State => Volatile.Read(ref _state);
    public bool IsBlockingNewWork => Volatile.Read(ref _state) != StateOpen;
    public bool IsExitPosted => Volatile.Read(ref _state) == StateExitPosted;

    /// <summary>Transitions Open -> Evaluating atomically so no new MCP requests can enqueue while shutdown checks run.</summary>
    public bool TryBeginEvaluation() =>
        Interlocked.CompareExchange(ref _state, StateEvaluating, StateOpen) == StateOpen;

    /// <summary>Transitions Evaluating -> Open when shutdown is refused or fails prior to posting exit.</summary>
    public bool CancelEvaluation() =>
        Interlocked.CompareExchange(ref _state, StateOpen, StateEvaluating) == StateEvaluating;

    /// <summary>Transitions Evaluating -> ExitPosted permanently once PostCommand(ExitRevit) succeeds.</summary>
    public bool MarkExitPosted() =>
        Interlocked.CompareExchange(ref _state, StateExitPosted, StateEvaluating) == StateEvaluating;
}

/// <summary>
/// Pure, cross-platform, fail-closed safety guard for autonomous Revit host shutdown and document lifecycle
/// (Issue #9 / DM-05.1 OBS-02 &amp; OBS-03).
/// Enforces launch-bound disposable session contracts, exact PID/session identity, canonical local paths
/// (REAUD-008), non-optional unexpected-dialog refusal, live write-policy authorization at save time,
/// post-save/post-close re-verification before posting exit, and strict refusal on dirty/unrelated/ambiguous/
/// workshared documents without ever silently discarding unsaved work.
/// </summary>
public static class HostLifecycleGuard
{
    public const string ActionCloseAndExit = "close_and_exit";
    public const string SessionBindingSchema = "cadmcp-host-session-binding-v1";
    private static readonly Regex Sha256HexRegex = new("^[0-9a-fA-F]{64}$", RegexOptions.Compiled);

    /// <summary>
    /// Parses and validates the immutable launch-bound session binding JSON created by the launcher before
    /// Revit starts (DM05-OBS-03). Enforces canonical local paths, reparse/symlink rejection, strict containment
    /// inside <c>disposable_root</c>, source/copy separation, and optional disk SHA-256 verification.
    /// </summary>
    public static HostSessionBinding ParseAndValidateSessionBinding(
        string json,
        string expectedSessionId,
        string expectedWorkRoot,
        IPathIdentity? pathIdentity = null,
        bool verifyDiskHash = false)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("Lifecycle session binding JSON is empty.");
        if (string.IsNullOrWhiteSpace(expectedSessionId))
            throw new ArgumentException("Expected session ID is empty.", nameof(expectedSessionId));

        CollectorRequestValidator.ValidateRequestId(expectedSessionId.Trim());
        var canonicalExpectedWorkRoot = EnsureTrailingSep(
            CollectorRequestValidator.ValidateCanonicalLocalPath(expectedWorkRoot, "expected_work_root"));

        JsonObject obj;
        try
        {
            obj = JsonNode.Parse(json) as JsonObject
                ?? throw new InvalidDataException("Lifecycle session binding root must be a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Lifecycle session binding JSON is malformed: " + ex.Message, ex);
        }

        var schema = ReadRequiredString(obj, "schema").Trim();
        if (!string.Equals(schema, SessionBindingSchema, StringComparison.Ordinal))
            throw new InvalidDataException($"Unsupported session binding schema '{schema}'. Expected '{SessionBindingSchema}'.");

        var sessionId = ReadRequiredString(obj, "session_id").Trim();
        CollectorRequestValidator.ValidateRequestId(sessionId);
        if (!string.Equals(sessionId, expectedSessionId.Trim(), StringComparison.Ordinal))
            throw new UnauthorizedAccessException($"Session binding session_id '{sessionId}' does not match '{expectedSessionId}'.");

        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var workRoot = EnsureTrailingSep(
            CollectorRequestValidator.ValidateCanonicalLocalPath(ReadRequiredString(obj, "authorized_work_root"), "authorized_work_root"));
        if (!string.Equals(workRoot, canonicalExpectedWorkRoot, cmp))
            throw new UnauthorizedAccessException($"Session binding authorized_work_root '{workRoot}' does not match launcher work root '{canonicalExpectedWorkRoot}'.");
        CollectorRequestValidator.CheckNoReparseOrSymlinkInChain(workRoot, "authorized_work_root");

        var disposableRoot = EnsureTrailingSep(
            CollectorRequestValidator.ValidateCanonicalLocalPath(ReadRequiredString(obj, "disposable_root"), "disposable_root"));
        if (!IsStrictlyInside(disposableRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), workRoot, cmp))
            throw new UnauthorizedAccessException($"Session binding disposable_root '{disposableRoot}' must be a strict subdirectory inside authorized_work_root '{workRoot}'.");
        CollectorRequestValidator.CheckNoReparseOrSymlinkInChain(disposableRoot, "disposable_root");

        var issuedRaw = ReadRequiredString(obj, "issued_utc").Trim();
        if (!DateTimeOffset.TryParse(issuedRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var issuedUtc))
            throw new ArgumentException($"Session binding 'issued_utc' is not a valid ISO-8601 timestamp: '{issuedRaw}'.");

        if (!obj.TryGetPropertyValue("allowed_documents", out var docsNode) || docsNode is not JsonArray arr || arr.Count == 0)
            throw new ArgumentException("Session binding must include a non-empty 'allowed_documents' array.");

        var effectiveIdentity = pathIdentity ?? (OperatingSystem.IsWindows() ? PathIdentity.Default : null);
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var allowedDocs = new List<AllowedDocumentBinding>(arr.Count);

        foreach (var item in arr)
        {
            if (item is not JsonObject dObj)
                throw new ArgumentException("Each entry in session binding 'allowed_documents' must be an object.");

            var docPath = CollectorRequestValidator.ValidateCanonicalLocalPath(
                ReadRequiredString(dObj, "path"), "allowed_documents[].path");
            if (!string.Equals(Path.GetExtension(docPath), ".rvt", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Allowed document must be a .rvt file: '{docPath}'.");
            if (!IsStrictlyInside(docPath, disposableRoot, cmp))
                throw new UnauthorizedAccessException($"Allowed document '{docPath}' escapes disposable_root '{disposableRoot}'.");
            CollectorRequestValidator.CheckNoReparseOrSymlinkInChain(docPath, "allowed_documents[].path");

            var normKey = WritePolicy.NormalizePath(docPath);
            if (!seen.Add(normKey))
                throw new ArgumentException($"Duplicate allowed document path in session binding: '{docPath}'.");

            var rawSha = ReadRequiredString(dObj, "expected_sha256_at_start").Trim();
            if (!Sha256HexRegex.IsMatch(rawSha))
                throw new ArgumentException("Session binding 'expected_sha256_at_start' must be 64 hex characters.");
            var expectedSha = rawSha.ToLowerInvariant();

            string? sourceModelPath = null;
            if (dObj.TryGetPropertyValue("source_model_path", out var srcNode) && srcNode is not null)
            {
                if (srcNode is not JsonValue sv || sv.GetValueKind() != JsonValueKind.String)
                    throw new ArgumentException("Session binding 'source_model_path' must be a string.");
                var rawSrc = sv.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(rawSrc))
                {
                    sourceModelPath = CollectorRequestValidator.ValidateCanonicalLocalPath(rawSrc, "allowed_documents[].source_model_path");
                    if (string.Equals(sourceModelPath, docPath, cmp))
                        throw new UnauthorizedAccessException("Session binding refuses source/copy collision: source_model_path equals allowed document path.");
                    if (IsStrictlyInside(sourceModelPath, disposableRoot, cmp))
                        throw new UnauthorizedAccessException("Session binding refuses source_model_path inside disposable_root.");
                }
            }

            string? expectedGuid = null;
            if (dObj.TryGetPropertyValue("expected_creation_guid", out var guidNode) && guidNode is not null)
            {
                if (guidNode is not JsonValue gv || gv.GetValueKind() != JsonValueKind.String)
                    throw new ArgumentException("Session binding 'expected_creation_guid' must be a string.");
                var rawGuid = gv.GetValue<string>().Trim();
                if (!string.IsNullOrEmpty(rawGuid))
                {
                    if (!Guid.TryParse(rawGuid, out var parsedGuid))
                        throw new ArgumentException($"Invalid expected_creation_guid '{rawGuid}' in session binding.");
                    expectedGuid = parsedGuid.ToString("D");
                }
            }

            if (effectiveIdentity is not null && File.Exists(docPath))
            {
                if (effectiveIdentity.Refusal(docPath) is { } why)
                    throw new UnauthorizedAccessException($"Allowed document failed canonical path identity check ({why}): '{docPath}'.");
            }

            if (verifyDiskHash)
            {
                if (!File.Exists(docPath))
                    throw new FileNotFoundException($"Allowed disposable document not found at session start: '{docPath}'.", docPath);
                var actualSha = CollectorRequestValidator.ComputeSha256Hex(docPath);
                if (!string.Equals(actualSha, expectedSha, StringComparison.Ordinal))
                    throw new InvalidDataException($"Session binding SHA-256 mismatch at start for '{docPath}': expected {expectedSha}, actual {actualSha}.");
            }

            allowedDocs.Add(new AllowedDocumentBinding(docPath, expectedSha, sourceModelPath, expectedGuid));
        }

        return new HostSessionBinding(sessionId, workRoot, disposableRoot, allowedDocs, issuedUtc);
    }

    public static HostShutdownRequest ParseAndValidateRequest(
        string json,
        string expectedSessionId,
        int actualPid,
        string authorizedWorkRoot,
        HostSessionBinding? sessionBinding = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("Lifecycle shutdown request JSON is empty.");
        if (string.IsNullOrWhiteSpace(expectedSessionId))
            throw new ArgumentException("Expected session ID is empty.", nameof(expectedSessionId));

        var canonicalWorkRoot = EnsureTrailingSep(
            CollectorRequestValidator.ValidateCanonicalLocalPath(authorizedWorkRoot, "authorized_work_root"));

        JsonObject obj;
        try
        {
            obj = JsonNode.Parse(json) as JsonObject
                ?? throw new InvalidDataException("Lifecycle shutdown request root must be a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Lifecycle shutdown request JSON is malformed: " + ex.Message, ex);
        }

        var requestId = ReadRequiredString(obj, "request_id").Trim();
        CollectorRequestValidator.ValidateRequestId(requestId);

        var sessionId = ReadRequiredString(obj, "session_id").Trim();
        CollectorRequestValidator.ValidateRequestId(sessionId);

        var pid = obj["pid"] is JsonValue pv && pv.GetValueKind() == JsonValueKind.Number && pv.TryGetValue<int>(out var parsedPid)
            ? parsedPid
            : throw new ArgumentException("Lifecycle shutdown request missing integer 'pid'.");

        var action = ReadRequiredString(obj, "action").Trim();
        if (!string.Equals(action, ActionCloseAndExit, StringComparison.Ordinal))
            throw new ArgumentException($"Unsupported lifecycle action '{action}'. Expected '{ActionCloseAndExit}'.");

        var rawResult = ReadRequiredString(obj, "result_path");
        var resultPath = CollectorRequestValidator.ValidateCanonicalLocalPath(rawResult, "result_path");
        if (!string.Equals(Path.GetExtension(resultPath), ".json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Lifecycle 'result_path' must end with .json: '{resultPath}'.");

        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!IsStrictlyInside(resultPath, canonicalWorkRoot, cmp))
            throw new UnauthorizedAccessException($"Lifecycle 'result_path' escapes authorized work root: '{resultPath}'.");
        CollectorRequestValidator.CheckNoReparseOrSymlinkInChain(resultPath, "result_path");

        // DM05-OBS-02: refuse_if_unexpected_dialogs is NON-OPTIONAL.
        // Callers may omit it or pass strict boolean true; false or any malformed/non-boolean value fails closed.
        if (obj.TryGetPropertyValue("refuse_if_unexpected_dialogs", out var refuseDialogsNode))
        {
            if (refuseDialogsNode is not JsonValue rdv ||
                (rdv.GetValueKind() != JsonValueKind.True && rdv.GetValueKind() != JsonValueKind.False))
            {
                throw new ArgumentException("Lifecycle 'refuse_if_unexpected_dialogs' must be strict boolean true if supplied.");
            }
            if (rdv.GetValueKind() == JsonValueKind.False)
            {
                throw new UnauthorizedAccessException(
                    "Refusing lifecycle request: refuse_if_unexpected_dialogs=false is forbidden; unexpected modal dialogs are unconditionally refused (DM05-OBS-02).");
            }
        }

        if (!obj.TryGetPropertyValue("expected_documents", out var docsNode) || docsNode is not JsonArray arr || arr.Count == 0)
            throw new ArgumentException("Lifecycle 'expected_documents' must be a non-empty array.");

        var allowedMap = sessionBinding?.AllowedDocuments.ToDictionary(
            d => WritePolicy.NormalizePath(d.Path),
            d => d,
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        var expectedDocs = new List<ExpectedDocumentSpec>(arr.Count);
        foreach (var item in arr)
        {
            if (item is not JsonObject dObj)
                throw new ArgumentException("Each entry in 'expected_documents' must be an object.");

            var dPath = CollectorRequestValidator.ValidateCanonicalLocalPath(ReadRequiredString(dObj, "path"), "expected_documents[].path");
            if (!string.Equals(Path.GetExtension(dPath), ".rvt", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Lifecycle expected document must be a .rvt file: '{dPath}'.");
            CollectorRequestValidator.CheckNoReparseOrSymlinkInChain(dPath, "expected_documents[].path");

            if (string.Equals(dPath, resultPath, cmp))
                throw new UnauthorizedAccessException($"Lifecycle 'result_path' cannot equal expected document path: '{resultPath}'.");

            var rawGuid = ReadRequiredString(dObj, "creation_guid").Trim();
            if (!Guid.TryParse(rawGuid, out var parsedGuid))
                throw new ArgumentException($"Invalid creation_guid '{rawGuid}' in expected_documents.");
            var normGuid = parsedGuid.ToString("D");

            var allowSave = false;
            if (dObj.TryGetPropertyValue("allow_save", out var allowNode) && allowNode is not null)
            {
                if (allowNode is not JsonValue asv ||
                    (asv.GetValueKind() != JsonValueKind.True && asv.GetValueKind() != JsonValueKind.False))
                {
                    throw new ArgumentException("Lifecycle 'expected_documents[].allow_save' must be a strict JSON boolean.");
                }
                allowSave = asv.GetValueKind() == JsonValueKind.True;
            }

            if (sessionBinding is not null)
            {
                if (!IsStrictlyInside(dPath, sessionBinding.DisposableRoot, cmp))
                    throw new UnauthorizedAccessException($"Lifecycle expected document '{dPath}' escapes launch-bound disposable_root '{sessionBinding.DisposableRoot}'.");
                var normKey = WritePolicy.NormalizePath(dPath);
                if (!allowedMap!.TryGetValue(normKey, out var bound))
                    throw new UnauthorizedAccessException($"Lifecycle expected document '{dPath}' is not in the launch-bound allowed_documents set.");
                if (bound.ExpectedCreationGuid is not null &&
                    !string.Equals(bound.ExpectedCreationGuid, normGuid, StringComparison.OrdinalIgnoreCase))
                {
                    throw new UnauthorizedAccessException(
                        $"Lifecycle expected document creation_guid '{normGuid}' does not match launch-bound GUID '{bound.ExpectedCreationGuid}'.");
                }
            }

            expectedDocs.Add(new ExpectedDocumentSpec(dPath, normGuid, allowSave));
        }

        return new HostShutdownRequest(requestId, sessionId, pid, action, expectedDocs, resultPath);
    }

    public static HostShutdownPlan Evaluate(
        HostShutdownRequest request,
        string activeSessionId,
        int actualPid,
        IReadOnlyList<OpenDocumentSnapshot> openDocuments,
        IReadOnlyList<CollectorDialogRecord> observedDialogs,
        WritePolicy writePolicy,
        IPathIdentity pathIdentity,
        DateTimeOffset now,
        HostSessionBinding? sessionBinding = null)
    {
        var diagnostics = new List<string>();

        if (!string.Equals(request.SessionId, activeSessionId, StringComparison.Ordinal))
        {
            return Refuse("SESSION_MISMATCH", "Shutdown request session_id does not match the active host session.", diagnostics);
        }

        if (request.Pid != actualPid)
        {
            return Refuse("PID_MISMATCH", $"Shutdown request pid {request.Pid} does not match Revit process {actualPid}.", diagnostics);
        }

        // DM05-OBS-02: UNCONDITIONAL refusal on ANY observed unexpected dialog (zero bypass).
        if (observedDialogs.Count > 0)
        {
            foreach (var d in observedDialogs)
                diagnostics.Add($"unexpected_dialog:{d.DialogId}:{d.Action}");
            return Refuse("UNEXPECTED_DIALOG",
                $"Refusing autonomous exit: {observedDialogs.Count} unexpected dialog(s) observed during session.", diagnostics);
        }

        if (request.ExpectedDocuments.Count == 0)
        {
            return Refuse("NO_EXPECTED_DOCUMENTS", "Refusing exit: shutdown request lists no expected documents.", diagnostics);
        }

        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var keyCmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var expectedByKey = new Dictionary<string, ExpectedDocumentSpec>(keyCmp);
        var boundByKey = sessionBinding?.AllowedDocuments.ToDictionary(
            d => WritePolicy.NormalizePath(d.Path),
            d => d,
            keyCmp);

        foreach (var exp in request.ExpectedDocuments)
        {
            var key = WritePolicy.NormalizePath(exp.Path);
            if (!expectedByKey.TryAdd(key, exp))
                return Refuse("AMBIGUOUS_EXPECTED_DOCUMENTS", $"Duplicate expected document path: '{exp.Path}'.", diagnostics);

            if (sessionBinding is not null)
            {
                if (!IsStrictlyInside(exp.Path, sessionBinding.DisposableRoot, cmp) || !boundByKey!.ContainsKey(key))
                {
                    diagnostics.Add($"outside_session_binding:{Path.GetFileName(exp.Path)}");
                    return Refuse("DOCUMENT_OUTSIDE_SESSION_BINDING",
                        $"Refusing exit: expected document '{Path.GetFileName(exp.Path)}' is not bound to this session's disposable root.", diagnostics);
                }
            }
        }

        var docsToSave = new List<string>();
        var nonActiveToClose = new List<string>();
        var matchedExpectedKeys = new HashSet<string>(keyCmp);
        var activeCount = 0;

        foreach (var doc in openDocuments)
        {
            if (doc.IsActive) activeCount++;

            if (string.IsNullOrWhiteSpace(doc.Path))
            {
                diagnostics.Add($"unsaved_untitled_document:{doc.Title}");
                return Refuse("UNRELATED_DOCUMENT_OPEN",
                    $"Refusing exit: unsaved/untitled document '{doc.Title}' is open.", diagnostics);
            }

            if (doc.IsWorkshared)
            {
                diagnostics.Add($"workshared_document:{doc.Title}");
                return Refuse("WORKSHARED_UNSUPPORTED",
                    $"Refusing exit: workshared document '{doc.Title}' is open.", diagnostics);
            }

            var normPath = WritePolicy.NormalizePath(doc.Path);
            if (sessionBinding is not null)
            {
                if (!IsStrictlyInside(normPath, sessionBinding.DisposableRoot, cmp) || !boundByKey!.TryGetValue(normPath, out var boundDoc))
                {
                    diagnostics.Add($"unrelated_outside_binding:{doc.Title}");
                    return Refuse("UNRELATED_DOCUMENT_OPEN",
                        $"Refusing exit: open document '{doc.Title}' is outside the launch-bound disposable fixture set.", diagnostics);
                }
                if (boundDoc.ExpectedCreationGuid is not null &&
                    !string.Equals(boundDoc.ExpectedCreationGuid, doc.CreationGuid, StringComparison.OrdinalIgnoreCase))
                {
                    diagnostics.Add($"binding_guid_mismatch:{doc.Title}:bound={boundDoc.ExpectedCreationGuid}:actual={doc.CreationGuid}");
                    return Refuse("DOCUMENT_IDENTITY_MISMATCH",
                        $"Refusing exit: open document '{doc.Title}' CreationGUID {doc.CreationGuid} does not match launch-bound {boundDoc.ExpectedCreationGuid}.", diagnostics);
                }
            }

            if (!expectedByKey.TryGetValue(normPath, out var spec))
            {
                diagnostics.Add($"unrelated_document:{doc.Title}");
                return Refuse("UNRELATED_DOCUMENT_OPEN",
                    $"Refusing exit: unexpected/unrelated document '{doc.Title}' is open.", diagnostics);
            }

            if (!string.Equals(spec.CreationGuid, doc.CreationGuid, StringComparison.OrdinalIgnoreCase))
            {
                diagnostics.Add($"guid_mismatch:{doc.Title}:expected={spec.CreationGuid}:actual={doc.CreationGuid}");
                return Refuse("DOCUMENT_IDENTITY_MISMATCH",
                    $"Refusing exit: document '{doc.Title}' CreationGUID {doc.CreationGuid} does not match expected {spec.CreationGuid}.", diagnostics);
            }

            if (pathIdentity.Refusal(normPath) is { } pathWhy)
            {
                diagnostics.Add($"path_identity_refused:{doc.Title}:{pathWhy}");
                return Refuse("NON_CANONICAL_DOCUMENT_PATH",
                    $"Refusing exit: document '{doc.Title}' failed canonical path identity check ({pathWhy}).", diagnostics);
            }

            matchedExpectedKeys.Add(normPath);

            if (doc.IsModified)
            {
                if (!spec.AllowSave)
                {
                    diagnostics.Add($"dirty_document_not_allowed_to_save:{doc.Title}");
                    return Refuse("DIRTY_DOCUMENT_REFUSED",
                        $"Refusing exit: document '{doc.Title}' has unsaved changes (allow_save=false); never silently discarding work.", diagnostics);
                }

                // Enforce live WritePolicy authorization at the exact moment of save
                try
                {
                    writePolicy.Authorize("doc.save", normPath, doc.CreationGuid, now);
                }
                catch (HostError he)
                {
                    diagnostics.Add($"save_not_approved:{doc.Title}:{he.Code}");
                    return Refuse(he.Code,
                        $"Refusing save/exit for dirty document '{doc.Title}': {he.Message}", diagnostics);
                }

                docsToSave.Add(normPath);
            }

            if (!doc.IsActive)
            {
                nonActiveToClose.Add(normPath);
            }
        }

        if (activeCount > 1)
        {
            return Refuse("AMBIGUOUS_ACTIVE_DOCUMENT", $"Multiple active documents reported ({activeCount}).", diagnostics);
        }

        foreach (var expKey in expectedByKey.Keys)
        {
            if (!matchedExpectedKeys.Contains(expKey))
            {
                diagnostics.Add($"expected_document_missing:{Path.GetFileName(expKey)}");
                return Refuse("EXPECTED_DOCUMENT_NOT_OPEN",
                    $"Refusing exit: expected document '{Path.GetFileName(expKey)}' is not open.", diagnostics);
            }
        }

        return new HostShutdownPlan(
            AllowExit: true,
            Code: "ALLOW_EXIT",
            Reason: "All open documents match launch-bound disposable identities and cleanliness/save policy.",
            DocumentsToSave: docsToSave,
            NonActiveDocumentsToClose: nonActiveToClose,
            Diagnostics: diagnostics);
    }

    /// <summary>
    /// Mandatory post-save/post-close re-verification executed immediately before posting
    /// <c>PostableCommand.ExitRevit</c> (DM05-OBS-02 &amp; DM05-OBS-03). Fails closed if any unexpected dialog
    /// occurred during save/close, if any remaining document is dirty, untitled, workshared, non-canonical,
    /// or outside the launch-bound/expected document set.
    /// </summary>
    public static HostShutdownPlan EvaluatePostPrep(
        HostShutdownRequest request,
        IReadOnlyList<OpenDocumentSnapshot> remainingDocuments,
        IReadOnlyList<CollectorDialogRecord> observedDialogsAfterPrep,
        IPathIdentity pathIdentity,
        HostSessionBinding? sessionBinding = null)
    {
        var diagnostics = new List<string>();

        if (observedDialogsAfterPrep.Count > 0)
        {
            foreach (var d in observedDialogsAfterPrep)
                diagnostics.Add($"unexpected_dialog_after_prep:{d.DialogId}:{d.Action}");
            return Refuse("UNEXPECTED_DIALOG_AFTER_PREP",
                $"Refusing exit after save/close prep: {observedDialogsAfterPrep.Count} unexpected dialog(s) observed.", diagnostics);
        }

        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var keyCmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var expectedByKey = request.ExpectedDocuments.ToDictionary(d => WritePolicy.NormalizePath(d.Path), d => d, keyCmp);
        var boundByKey = sessionBinding?.AllowedDocuments.ToDictionary(d => WritePolicy.NormalizePath(d.Path), d => d, keyCmp);

        foreach (var doc in remainingDocuments)
        {
            if (string.IsNullOrWhiteSpace(doc.Path))
            {
                diagnostics.Add($"untitled_after_prep:{doc.Title}");
                return Refuse("UNRELATED_DOCUMENT_AFTER_PREP",
                    $"Refusing exit: untitled document '{doc.Title}' is open right before ExitRevit.", diagnostics);
            }

            if (doc.IsWorkshared)
            {
                diagnostics.Add($"workshared_after_prep:{doc.Title}");
                return Refuse("WORKSHARED_UNSUPPORTED",
                    $"Refusing exit: workshared document '{doc.Title}' is open right before ExitRevit.", diagnostics);
            }

            var normPath = WritePolicy.NormalizePath(doc.Path);
            if (!expectedByKey.TryGetValue(normPath, out var spec))
            {
                diagnostics.Add($"unrelated_after_prep:{doc.Title}");
                return Refuse("UNRELATED_DOCUMENT_AFTER_PREP",
                    $"Refusing exit: unexpected document '{doc.Title}' is open right before ExitRevit.", diagnostics);
            }

            if (sessionBinding is not null && (!IsStrictlyInside(normPath, sessionBinding.DisposableRoot, cmp) || !boundByKey!.ContainsKey(normPath)))
            {
                diagnostics.Add($"outside_binding_after_prep:{doc.Title}");
                return Refuse("DOCUMENT_OUTSIDE_SESSION_BINDING",
                    $"Refusing exit: document '{doc.Title}' is outside launch-bound disposable root right before ExitRevit.", diagnostics);
            }

            if (!string.Equals(spec.CreationGuid, doc.CreationGuid, StringComparison.OrdinalIgnoreCase))
            {
                diagnostics.Add($"guid_drift_after_prep:{doc.Title}:expected={spec.CreationGuid}:actual={doc.CreationGuid}");
                return Refuse("DOCUMENT_IDENTITY_MISMATCH",
                    $"Refusing exit: document '{doc.Title}' CreationGUID drifted after prep.", diagnostics);
            }

            if (pathIdentity.Refusal(normPath) is { } pathWhy)
            {
                diagnostics.Add($"path_identity_after_prep:{doc.Title}:{pathWhy}");
                return Refuse("NON_CANONICAL_DOCUMENT_PATH",
                    $"Refusing exit: document '{doc.Title}' failed canonical path identity check after prep ({pathWhy}).", diagnostics);
            }

            if (doc.IsModified)
            {
                diagnostics.Add($"dirty_after_prep:{doc.Title}");
                return Refuse("DIRTY_DOCUMENT_AFTER_PREP",
                    $"Refusing exit: document '{doc.Title}' is still modified right before ExitRevit.", diagnostics);
            }
        }

        return new HostShutdownPlan(
            AllowExit: true,
            Code: "ALLOW_EXIT",
            Reason: "Post-prep recheck passed: zero unexpected dialogs, all remaining documents clean and identity-verified.",
            DocumentsToSave: [],
            NonActiveDocumentsToClose: [],
            Diagnostics: diagnostics);
    }

    private static HostShutdownPlan Refuse(string code, string reason, List<string> diagnostics) =>
        new(AllowExit: false, Code: code, Reason: reason, DocumentsToSave: [], NonActiveDocumentsToClose: [], Diagnostics: diagnostics);

    private static bool IsStrictlyInside(string candidatePath, string rootWithTrailingSep, StringComparison comparison)
    {
        var candidateTrimmed = candidatePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootTrimmed = rootWithTrailingSep.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(candidateTrimmed, rootTrimmed, comparison))
            return false;
        return candidatePath.StartsWith(rootWithTrailingSep, comparison);
    }

    private static string EnsureTrailingSep(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;

    private static string ReadRequiredString(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is not JsonValue jv ||
            jv.GetValueKind() != JsonValueKind.String ||
            !jv.TryGetValue<string>(out var val) || string.IsNullOrWhiteSpace(val))
        {
            throw new ArgumentException($"Lifecycle JSON missing required string field '{key}'.");
        }
        return val;
    }
}
