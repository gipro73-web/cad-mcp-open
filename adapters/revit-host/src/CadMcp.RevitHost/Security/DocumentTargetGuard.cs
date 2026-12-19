// Adapted from BIMwright rvt-mcp v2.5.2 (commit 8d7a27e4c9cecdcccf27a7be9ccb6e942b222c2c),
// src/shared/Infrastructure/Execution/DocumentTargetGuard.cs, Copyright 2026 Khoa Le (bimwright contributors),
// licensed under the Apache License 2.0 (see adapters/revit-host/third_party/bimwright/LICENSE).
// Changes: namespace, System.Text.Json output, persistent fingerprint (CreationGUID + path) added
// for idempotency binding; session tokens remain per open-document lifetime as in the original.
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace CadMcp.RevitHost;

/// <summary>
/// Only accessed on the Revit UI thread. Tokens identify one open-document lifetime (names and
/// paths are not identities). A write must carry the token the client confirmed via doc.list.
/// </summary>
internal static class DocumentTargetGuard
{
    private static readonly Dictionary<Document, string> Documents = new();

    private static void RemoveInvalidDocuments()
    {
        var live = Documents.Where(p => p.Key.IsValidObject).ToArray();
        if (live.Length == Documents.Count) return;
        Documents.Clear();
        foreach (var p in live) Documents.Add(p.Key, p.Value);
    }

    internal static string? GetOrCreateToken(Document? doc)
    {
        RemoveInvalidDocuments();
        if (doc == null || !doc.IsValidObject) return null;
        if (!Documents.TryGetValue(doc, out var token))
            Documents.Add(doc, token = Guid.NewGuid().ToString("N"));
        return token;
    }

    /// <summary>Stable across sessions: SHA-256 of creation GUID and normalised path.</summary>
    internal static string Fingerprint(Document doc)
    {
        var path = string.IsNullOrEmpty(doc.PathName) ? "<unsaved>" : Path.GetFullPath(doc.PathName).ToUpperInvariant();
        var bytes = Encoding.UTF8.GetBytes(doc.CreationGUID.ToString("D") + "|" + path);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    internal static JsonObject Capture(UIApplication app)
    {
        var doc = app.ActiveUIDocument?.Document;
        using var process = Process.GetCurrentProcess();
        return new JsonObject
        {
            ["pid"] = process.Id,
            ["revit_version"] = app.Application.VersionNumber,
            ["revit_build"] = app.Application.VersionBuild,
            ["document_id"] = GetOrCreateToken(doc),
            ["document_title"] = doc?.Title,
            ["is_family_document"] = doc?.IsFamilyDocument,
        };
    }
}
