using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CadMcp.Host.Core.Collector;

/// <summary>
/// Supported independent read-only Revit collector modes (DM-04 Part B).
/// </summary>
public static class CollectorModes
{
    public const string TagParams = "tag-params";
    public const string AdskInventory = "adsk-inventory";
    public const string DraftingInventory = "drafting-inventory";
    public const string ModelSnapshot = "model-snapshot";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        TagParams,
        AdskInventory,
        DraftingInventory,
        ModelSnapshot,
    };
}

/// <summary>
/// Validated, canonicalized request for an isolated read-only collector run on a disposable .rvt copy.
/// </summary>
public sealed record CollectorRequest(
    string Mode,
    string ModelPath,
    string OutputPath,
    string ExpectedModelSha256,
    string DisposableRoot,
    string RequestId,
    IReadOnlyList<string> ExtraGuids,
    IReadOnlyList<string> ShapeParamGuids,
    IReadOnlyList<string> ScheduleNames,
    IReadOnlyList<string> ViewNames,
    bool Full,
    string? OutputRoot = null,
    string? SourceModelPath = null,
    string? ExpectedCreationGuid = null,
    string? ExpectedDocumentTitle = null,
    IReadOnlyList<string>? Include = null)
{
    public string EffectiveOutputRoot => OutputRoot ?? DisposableRoot;
    public IReadOnlyList<string> EffectiveInclude => Include is { Count: > 0 } ? Include : ["QA"];
}

/// <summary>
/// Strict fail-closed validator, canonical path / alias guard, SHA-256 integrity verifier,
/// document identity verifier, and atomic UTF-8 JSON writer shared between
/// <c>CadMcp.RevitCollector</c> and cross-platform offline tests (DM04-OBS-01..03).
/// </summary>
public static class CollectorRequestValidator
{
    private static readonly Regex Sha256HexRegex = new("^[0-9a-fA-F]{64}$", RegexOptions.Compiled);
    private static readonly Regex SafeIdRegex = new("^[A-Za-z0-9._-]{1,128}$", RegexOptions.Compiled);
    private static readonly Regex SafeLabelRegex = new("^[A-Za-z0-9._-]{1,64}$", RegexOptions.Compiled);

    public static void ValidateLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label) || !SafeLabelRegex.IsMatch(label) || label.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException($"Invalid collector label '{label}'. Must match ^[A-Za-z0-9._-]{{1,64}}$ without '..'.");
    }

    public static void ValidateRequestId(string? requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId) || !SafeIdRegex.IsMatch(requestId) || requestId.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException($"Invalid collector request_id '{requestId}'. Must match ^[A-Za-z0-9._-]{{1,128}}$ without '..'.");
    }

    public static CollectorRequest LoadAndValidate(string requestPath)
    {
        if (string.IsNullOrWhiteSpace(requestPath))
            throw new ArgumentException("Collector request path is empty.", nameof(requestPath));
        var fullReqPath = ValidateCanonicalLocalPath(requestPath, "request_path");
        CheckNoReparseOrSymlinkInChain(fullReqPath, "request_path");
        if (!File.Exists(fullReqPath))
            throw new FileNotFoundException($"Collector request file not found: {fullReqPath}", fullReqPath);

        var text = File.ReadAllText(fullReqPath, Encoding.UTF8);
        return ParseAndValidate(text, fullReqPath);
    }

    public static CollectorRequest ParseAndValidate(string json, string? requestFilePath = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("Collector request JSON is empty.");

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Collector request JSON is malformed: {ex.Message}", ex);
        }

        if (root is not JsonObject obj)
            throw new InvalidDataException("Collector request JSON root must be an object.");

        var mode = ReadRequiredString(obj, "mode");
        if (!CollectorModes.All.Contains(mode))
            throw new ArgumentException($"Unsupported collector mode '{mode}'. Expected one of: {string.Join(", ", CollectorModes.All)}.");

        // DM04-OBS-01: mandatory non-empty disposable_root, expected_model_sha256, request_id
        var rawRoot = ReadRequiredString(obj, "disposable_root");
        var disposableRoot = EnsureTrailingSep(ValidateCanonicalLocalPath(rawRoot, "disposable_root"));

        string? outputRoot = null;
        if (TryReadOptionalString(obj, "output_root", out var rawOutRoot) && !string.IsNullOrWhiteSpace(rawOutRoot))
            outputRoot = EnsureTrailingSep(ValidateCanonicalLocalPath(rawOutRoot, "output_root"));
        var effectiveOutRoot = outputRoot ?? disposableRoot;

        var rawModel = ReadRequiredString(obj, "model");
        var modelPath = ValidateCanonicalLocalPath(rawModel, "model");
        if (!string.Equals(Path.GetExtension(modelPath), ".rvt", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Collector request 'model' must be a .rvt file: '{modelPath}'.");

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!IsStrictlyInside(modelPath, disposableRoot, comparison))
            throw new UnauthorizedAccessException($"Refusing to open model outside disposable_root: '{modelPath}' is not inside '{disposableRoot}'.");

        var rawOut = ReadRequiredString(obj, "out");
        var outPath = ValidateCanonicalLocalPath(rawOut, "out");
        if (!string.Equals(Path.GetExtension(outPath), ".json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Collector request 'out' must be a .json file: '{outPath}'.");
        if (!IsStrictlyInside(outPath, effectiveOutRoot, comparison))
            throw new UnauthorizedAccessException($"Refusing to write output outside authorized output root: '{outPath}' is not inside '{effectiveOutRoot}'.");
        if (string.Equals(outPath, modelPath, comparison))
            throw new UnauthorizedAccessException($"Refusing to write output onto model path: '{outPath}'.");
        if (!string.IsNullOrEmpty(requestFilePath))
        {
            var canonicalReq = Path.GetFullPath(requestFilePath);
            if (string.Equals(outPath, canonicalReq, comparison))
                throw new UnauthorizedAccessException($"Refusing to write output onto request file path: '{outPath}'.");
        }

        string? sourceModelPath = null;
        if (TryReadOptionalString(obj, "source_model_path", out var rawSource) && !string.IsNullOrWhiteSpace(rawSource))
        {
            sourceModelPath = ValidateCanonicalLocalPath(rawSource, "source_model_path");
            if (string.Equals(sourceModelPath, modelPath, comparison))
                throw new UnauthorizedAccessException("Refusing in-place collection: 'source_model_path' equals disposable 'model'.");
            if (string.Equals(sourceModelPath, outPath, comparison))
                throw new UnauthorizedAccessException("Refusing to write output onto 'source_model_path'.");
            if (IsStrictlyInside(sourceModelPath, disposableRoot, comparison))
                throw new UnauthorizedAccessException("Refusing: 'source_model_path' must not reside inside 'disposable_root'.");
        }

        var rawSha = ReadRequiredString(obj, "expected_model_sha256").Trim();
        if (!Sha256HexRegex.IsMatch(rawSha))
            throw new ArgumentException("Collector request 'expected_model_sha256' must be 64 hex characters.");
        var expectedSha = rawSha.ToLowerInvariant();

        var requestId = ReadRequiredString(obj, "request_id").Trim();
        ValidateRequestId(requestId);

        string? expectedCreationGuid = null;
        if (TryReadOptionalString(obj, "expected_creation_guid", out var rawGuid) && !string.IsNullOrWhiteSpace(rawGuid))
        {
            if (!Guid.TryParse(rawGuid.Trim(), out var parsedGuid))
                throw new ArgumentException($"Collector request 'expected_creation_guid' is not a valid GUID: '{rawGuid}'.");
            expectedCreationGuid = parsedGuid.ToString("D");
        }

        string? expectedDocumentTitle = null;
        if (TryReadOptionalString(obj, "expected_document_title", out var rawTitle) && !string.IsNullOrWhiteSpace(rawTitle))
            expectedDocumentTitle = rawTitle.Trim();

        var extraGuids = ReadGuidList(obj, "extra_guids");
        var shapeGuids = ReadGuidList(obj, "shape_param_guids");
        var scheduleNames = ReadStringList(obj, "schedule_names");
        var viewNames = ReadStringList(obj, "view_names");
        var include = ReadStringList(obj, "include");
        var full = obj["full"] is JsonValue fv && fv.TryGetValue<bool>(out var fb) && fb;

        return new CollectorRequest(
            mode,
            modelPath,
            outPath,
            expectedSha,
            disposableRoot,
            requestId,
            extraGuids,
            shapeGuids,
            scheduleNames,
            viewNames,
            full,
            outputRoot,
            sourceModelPath,
            expectedCreationGuid,
            expectedDocumentTitle,
            include.Count > 0 ? include : null);
    }

    /// <summary>
    /// Validates canonical local path syntax: rooted, non-UNC/non-device, no relative traversal segments ('..').
    /// </summary>
    public static string ValidateCanonicalLocalPath(string rawPath, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            throw new ArgumentException($"Collector request '{fieldName}' is empty.");
        if (rawPath.IndexOf('\0') >= 0)
            throw new ArgumentException($"Collector request '{fieldName}' contains NUL character.");
        if (rawPath.StartsWith(@"\\", StringComparison.Ordinal) || rawPath.StartsWith("//", StringComparison.Ordinal))
            throw new UnauthorizedAccessException($"Collector request '{fieldName}' must be a local path, not a UNC/device path: '{rawPath}'.");
        if (!Path.IsPathFullyQualified(rawPath))
            throw new ArgumentException($"Collector request '{fieldName}' must be a fully qualified absolute path: '{rawPath}'.");

        var segments = rawPath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            if (seg == ".." || seg == ".")
                throw new UnauthorizedAccessException($"Collector request '{fieldName}' must not contain relative traversal segment '{seg}': '{rawPath}'.");
        }

        var full = Path.GetFullPath(rawPath);
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            throw new UnauthorizedAccessException($"Collector request '{fieldName}' resolved to a network/device path: '{full}'.");
        return full;
    }

    /// <summary>
    /// Verifies that no existing component along <paramref name="fullPath"/> is a symlink, junction, or reparse point.
    /// </summary>
    public static void CheckNoReparseOrSymlinkInChain(string fullPath, string fieldName)
    {
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
            throw new ArgumentException($"Collector request '{fieldName}' has no path root: '{fullPath}'.");

        var current = Path.GetFullPath(fullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootTrimmed = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        while (!string.IsNullOrEmpty(current) && !string.Equals(current, rootTrimmed, comparison))
        {
            if (File.Exists(current))
            {
                var fi = new FileInfo(current);
                if (fi.LinkTarget is not null || (fi.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new UnauthorizedAccessException($"Refusing aliased/reparse/symlink file for '{fieldName}': '{current}'.");
            }
            else if (Directory.Exists(current))
            {
                var di = new DirectoryInfo(current);
                if (di.LinkTarget is not null || (di.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new UnauthorizedAccessException($"Refusing aliased/reparse/symlink directory for '{fieldName}': '{current}'.");
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, comparison))
                break;
            current = parent;
        }
    }

    /// <summary>
    /// Verifies that the target disposable model exists, has canonical single-link local identity
    /// (no symlink, junction, subst/mapped drive, or hardlink), output path is clean of reparse aliases,
    /// and model SHA-256 matches <see cref="CollectorRequest.ExpectedModelSha256"/> byte-for-byte before opening.
    /// </summary>
    public static string VerifyModelBeforeOpen(CollectorRequest req, IPathIdentity? pathIdentity = null)
    {
        CheckNoReparseOrSymlinkInChain(req.DisposableRoot, "disposable_root");
        CheckNoReparseOrSymlinkInChain(req.EffectiveOutputRoot, "output_root");
        CheckNoReparseOrSymlinkInChain(req.OutputPath, "out");
        CheckNoReparseOrSymlinkInChain(req.ModelPath, "model");

        if (!File.Exists(req.ModelPath))
            throw new FileNotFoundException($"Disposable model file not found: {req.ModelPath}", req.ModelPath);

        // Enforce strict Windows canonical identity (single link, real final path, no junction/symlink/subst/hardlink)
        // or injected IPathIdentity for cross-platform negative testing.
        var effectiveIdentity = pathIdentity ?? (OperatingSystem.IsWindows() ? PathIdentity.Default : null);
        if (effectiveIdentity is not null)
        {
            if (effectiveIdentity.Refusal(req.ModelPath) is { } modelRefusal)
                throw new UnauthorizedAccessException($"Refusing model with non-canonical or aliased path identity ({modelRefusal}): '{req.ModelPath}'.");
            if (File.Exists(req.OutputPath) && effectiveIdentity.Refusal(req.OutputPath) is { } outRefusal)
                throw new UnauthorizedAccessException($"Refusing output path with non-canonical or aliased identity ({outRefusal}): '{req.OutputPath}'.");
        }

        var actual = ComputeSha256Hex(req.ModelPath);
        if (!string.Equals(actual, req.ExpectedModelSha256, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Model SHA-256 mismatch before open: expected {req.ExpectedModelSha256}, actual {actual}.");
        }
        return actual;
    }

    /// <summary>
    /// Verifies expected document CreationGUID and/or Title when specified in the request (DM04-OBS-01).
    /// </summary>
    public static void VerifyOpenedDocumentIdentity(CollectorRequest req, string actualTitle, string actualCreationGuid)
    {
        if (req.ExpectedCreationGuid is not null &&
            !string.Equals(req.ExpectedCreationGuid, actualCreationGuid, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"DOCUMENT_IDENTITY_MISMATCH: expected creation_guid {req.ExpectedCreationGuid}, actual {actualCreationGuid}.");
        }

        if (req.ExpectedDocumentTitle is not null &&
            !string.Equals(req.ExpectedDocumentTitle, actualTitle, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"DOCUMENT_TITLE_MISMATCH: expected document_title '{req.ExpectedDocumentTitle}', actual '{actualTitle}'.");
        }
    }

    public static string ComputeSha256Hex(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Removes any pre-existing output file before collection so a failed run can never leave stale output behind.
    /// Refuses if the target or its parent directory is a symlink/reparse point.
    /// </summary>
    public static void RemoveStaleOutput(string outputPath)
    {
        CheckNoReparseOrSymlinkInChain(outputPath, "out");
        if (File.Exists(outputPath))
            File.Delete(outputPath);
    }

    /// <summary>
    /// Writes UTF-8 (no BOM) JSON atomically via a temp file in the destination directory.
    /// Refuses if the target path or any parent directory is a symlink/reparse point.
    /// </summary>
    public static void WriteJsonAtomically(string outputPath, JsonNode payload)
    {
        CheckNoReparseOrSymlinkInChain(outputPath, "out");
        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        CheckNoReparseOrSymlinkInChain(outputPath, "out");

        var tmpPath = outputPath + ".tmp." + Guid.NewGuid().ToString("N");
        var opts = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        var text = payload.ToJsonString(opts);
        File.WriteAllText(tmpPath, text, new UTF8Encoding(false));
        File.Move(tmpPath, outputPath, overwrite: true);
    }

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
        if (!TryReadOptionalString(obj, key, out var value) || string.IsNullOrWhiteSpace(value))
            throw new ArgumentException($"Collector request missing required string field '{key}'.");
        return value;
    }

    private static bool TryReadOptionalString(JsonObject obj, string key, out string? value)
    {
        value = null;
        if (!obj.TryGetPropertyValue(key, out var node) || node is null)
            return false;
        if (node is JsonValue jv && jv.TryGetValue<string>(out var s))
        {
            value = s;
            return true;
        }
        throw new ArgumentException($"Collector request field '{key}' must be a string.");
    }

    private static IReadOnlyList<string> ReadGuidList(JsonObject obj, string key)
    {
        var items = ReadStringList(obj, key);
        var normalized = new List<string>(items.Count);
        foreach (var raw in items)
        {
            if (!Guid.TryParse(raw, out var g))
                throw new ArgumentException($"Collector request field '{key}' contains invalid GUID '{raw}'.");
            normalized.Add(g.ToString("D"));
        }
        return normalized.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
    }

    private static IReadOnlyList<string> ReadStringList(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is null)
            return [];
        if (node is not JsonArray arr)
            throw new ArgumentException($"Collector request field '{key}' must be an array of strings.");
        var result = new List<string>(arr.Count);
        foreach (var el in arr)
        {
            if (el is not JsonValue jv || !jv.TryGetValue<string>(out var s) || string.IsNullOrWhiteSpace(s))
                throw new ArgumentException($"Collector request field '{key}' must contain only non-empty strings.");
            result.Add(s);
        }
        return result;
    }
}
