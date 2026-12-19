using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CadMcp.Host.Core;

/// <summary>
/// Operator-approved write scope, read from disk on every mutating request (no caching, no secret).
/// Absent, invalid or expired policy means read-only. A scope binds an exact document path AND its creation GUID
/// (both mandatory since audit IA-04) to operation patterns ("model.*", "doc.save"), and every document path must lie
/// under one of the policy's allowed roots (disposable stand / fixture folders), so a customer model opened by mistake
/// is refused even if a scope names it.
/// Threat model (docs/revit_host_v0/THREAT_MODEL.md): this protects against accidental and erroneous agent actions;
/// it is not isolation from untrusted software running as the same Windows user, which can edit this file.
/// </summary>
public sealed class WritePolicy
{
    public const string Schema = "cadmcp-host-policy-v1";
    public bool WriteEnabled { get; private init; }
    public List<Scope> Scopes { get; private init; } = new();
    public List<string> AllowedRoots { get; private init; } = new();
    public string? LoadError { get; private init; }
    /// <summary>POST-STAB-FIX-01 (REAUD-008): verifies that a document path is the file's canonical identity.</summary>
    public IPathIdentity Identity { get; private init; } = PathIdentity.Default;

    /// <param name="Area">Optional task area (ADR-S2-3): existing elements the approved task may change whoever created them.</param>
    public sealed record Scope(string DocumentPath, string? CreationGuid, IReadOnlyList<string> Operations, DateTimeOffset ExpiresUtc, string? ApprovedBy,
                               TaskArea? Area = null);

    public static string DefaultPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CadMcp", "host", "policy.json");

    /// <param name="identity">The path identity check; null = <see cref="PathIdentity.Default"/> (the host always uses it;
    /// unit tests of the scope logic alone may pass a check of their own).</param>
    public static WritePolicy Load(string? path = null, IPathIdentity? identity = null)
    {
        var p = LoadFile(path ?? DefaultPath());
        return identity == null ? p : new WritePolicy
        {
            WriteEnabled = p.WriteEnabled, Scopes = p.Scopes, AllowedRoots = p.AllowedRoots, LoadError = p.LoadError, Identity = identity,
        };
    }

    private static WritePolicy LoadFile(string path)
    {
        PerfCounters.Count("write_policy.load");   // S4: policy file read from disk
        try
        {
            if (!File.Exists(path)) return new WritePolicy { LoadError = "policy file absent (read-only)" };
            var root = JsonNode.Parse(File.ReadAllText(path))?.AsObject() ?? throw new JsonException("empty");
            if ((string?)root["schema"] != Schema) return new WritePolicy { LoadError = "unsupported policy schema (read-only)" };
            var scopes = new List<Scope>();
            foreach (var s in root["scopes"]?.AsArray() ?? new JsonArray())
            {
                var o = s!.AsObject();
                scopes.Add(new Scope(
                    (string)o["document_path"]!,
                    (string?)o["creation_guid"],
                    (o["operations"]?.AsArray() ?? new JsonArray()).Select(x => (string)x!).ToList(),
                    DateTimeOffset.Parse((string)o["expires_utc"]!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    (string?)o["approved_by"],
                    TaskArea.Parse(o["task_area"])));
            }
            var roots = (root["allowed_roots"]?.AsArray() ?? new JsonArray()).Select(x => (string)x!).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            return new WritePolicy { WriteEnabled = (bool?)root["write_enabled"] ?? false, Scopes = scopes, AllowedRoots = roots };
        }
        catch (Exception ex)
        {
            return new WritePolicy { LoadError = "invalid policy (read-only): " + ex.Message };
        }
    }

    public static bool OperationMatches(string pattern, string op) =>
        pattern.EndsWith(".*", StringComparison.Ordinal)
            ? op.StartsWith(pattern[..^1], StringComparison.Ordinal)
            : string.Equals(pattern, op, StringComparison.Ordinal);

    public static string NormalizePath(string p) => Path.GetFullPath(p).TrimEnd('\\', '/');

    /// <summary>True when <paramref name="path"/> lies inside <paramref name="root"/> (component-wise, case-insensitive).</summary>
    public static bool IsUnder(string path, string root)
    {
        var p = NormalizePath(path) + Path.DirectorySeparatorChar;
        var r = NormalizePath(root) + Path.DirectorySeparatorChar;
        return p.StartsWith(r, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Throws WRITE_NOT_APPROVED unless an unexpired scope covers this document (path + GUID) and operation.</summary>
    public Scope Authorize(string op, string documentPath, string creationGuid, DateTimeOffset now)
    {
        if (LoadError != null) throw new HostError(ErrorCodes.WriteNotApproved, "Write refused: " + LoadError);
        if (!WriteEnabled) throw new HostError(ErrorCodes.WriteNotApproved, "Write refused: policy write_enabled=false.");
        if (string.IsNullOrEmpty(documentPath))
            throw new HostError(ErrorCodes.WriteNotApproved, "Write refused: the active document has never been saved; scopes bind to a file path.");
        if (AllowedRoots.Count == 0)
            throw new HostError(ErrorCodes.WriteNotApproved, "Write refused: the policy lists no allowed_roots (disposable stand folders).");
        if (!AllowedRoots.Any(r => IsUnder(documentPath, r)))
            throw new HostError(ErrorCodes.WriteNotApproved, "Write refused: the document is outside every allowed root of the policy.",
                new JsonObject { ["allowed_roots"] = new JsonArray(AllowedRoots.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()) });
        if (Identity.Refusal(documentPath) is { } why)
            throw new HostError(ErrorCodes.WriteNotApproved,
                "Write refused: the document path is not the file's own canonical path (" + why + "). Write scopes are honoured only "
                + "for a document opened by its real local path under an allowed root - no junction, symbolic link, subst or mapped "
                + "drive or hard link; 8.3 short names are expanded to the long path first (POST-STAB-FIX-01, REAUD-008).",
                new JsonObject { ["path_identity"] = why });
        var norm = NormalizePath(documentPath);
        foreach (var s in Scopes)
        {
            if (!string.Equals(NormalizePath(s.DocumentPath), norm, StringComparison.OrdinalIgnoreCase)) continue;
            if (string.IsNullOrEmpty(s.CreationGuid)) continue;    // a scope without the document's creation GUID authorizes nothing
            if (!string.Equals(s.CreationGuid, creationGuid, StringComparison.OrdinalIgnoreCase)) continue;
            if (s.ExpiresUtc <= now) continue;
            if (s.Operations.Any(p => OperationMatches(p, op))) return s;
        }
        throw new HostError(ErrorCodes.WriteNotApproved,
            $"Write refused: no unexpired operator scope covers operation '{op}' for this document (path and creation GUID).",
            new JsonObject { ["operation"] = op });
    }

    /// <summary>True when the document lies under an allowed root and its path is its canonical identity (REAUD-008; used to
    /// gate test-only operations, fault injection and fixture sources).</summary>
    public bool IsDisposable(string documentPath) =>
        !string.IsNullOrEmpty(documentPath) && AllowedRoots.Any(r => IsUnder(documentPath, r)) && Identity.Refusal(documentPath) == null;

    public JsonObject Summary() => new()
    {
        ["write_enabled"] = WriteEnabled,
        ["scope_count"] = Scopes.Count,
        ["allowed_roots"] = AllowedRoots.Count,
        ["task_areas"] = Scopes.Count(s => s.Area != null),
        ["load_error"] = LoadError,
    };
}
