using System.Text.Json.Nodes;

namespace CadMcp.Host.Core;

/// <summary>What an element's host ownership stamp proves (ADR-S2-3, S1-L4).</summary>
public enum StampKind
{
    /// <summary>No host stamp.</summary>
    None,
    /// <summary>Stamp v4 bound to this element's UniqueId: the host created (or derived) exactly this element.</summary>
    Verified,
    /// <summary>Stamp v4 bound to ANOTHER element: copied along with an element (copy / paste, array, mirror). Not ownership,
    /// not evidence of a request's result.</summary>
    Copied,
    /// <summary>Stamp written before S2 (v3 and older) without element identity: cannot tell the host's element from a copy.
    /// Protected like a manual edit (owner decision 04.12.2026).</summary>
    Legacy,
}

/// <summary>
/// Format and classification of the ownership stamp's Digest field (pure logic; the Revit side supplies UniqueId and the
/// content hash). v4: "v4|&lt;UniqueId&gt;|&lt;sha256 of the user-controllable state&gt;"; anything else is a legacy stamp.
/// The stamp records provenance (who created the element, which request) and is evidence for in-doubt reconciliation. It
/// is NOT what authorises a change: a write scope's task area does that (ADR-S2-3).
/// </summary>
public static class OwnershipStamp
{
    public const string Version = "4";
    public const string Prefix = "v4|";

    public static string Format(string uniqueId, string contentHash)
    {
        if (string.IsNullOrEmpty(uniqueId) || uniqueId.Contains('|', StringComparison.Ordinal))
            throw new ArgumentException("UniqueId must be non-empty and without '|'.", nameof(uniqueId));
        return Prefix + uniqueId + "|" + contentHash;
    }

    public static StampKind Classify(string? owner, string? stored, string expectedOwner, string actualUniqueId)
    {
        if (!string.Equals(owner, expectedOwner, StringComparison.Ordinal)) return StampKind.None;
        if (!TryParse(stored, out var uid, out _)) return StampKind.Legacy;
        return string.Equals(uid, actualUniqueId, StringComparison.Ordinal) ? StampKind.Verified : StampKind.Copied;
    }

    /// <summary>True only for a verified stamp whose recorded state equals the element's current state.</summary>
    public static bool Matches(StampKind kind, string? stored, string contentHash) =>
        kind == StampKind.Verified && TryParse(stored, out _, out var h) && string.Equals(h, contentHash, StringComparison.Ordinal);

    public static bool TryParse(string? stored, out string uniqueId, out string contentHash)
    {
        uniqueId = contentHash = "";
        if (stored == null || !stored.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var rest = stored[Prefix.Length..];
        var bar = rest.LastIndexOf('|');
        if (bar <= 0 || bar == rest.Length - 1) return false;
        uniqueId = rest[..bar];
        contentHash = rest[(bar + 1)..];
        return true;
    }

    public static string Name(StampKind k) => k.ToString().ToLowerInvariant();
}
