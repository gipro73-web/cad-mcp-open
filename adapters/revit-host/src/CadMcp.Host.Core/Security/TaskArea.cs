using System.Text.Json.Nodes;

namespace CadMcp.Host.Core;

/// <summary>
/// The task area of an operator write scope (ADR-S2-3): the part of the model the approved task may change, whoever
/// created the elements. Inside it the host may modify existing elements — the engineer's included — without a
/// confirmation per element; outside it only the host's own unedited elements (verified stamp v4) as before. Declared in
/// the policy file next to the operations:
/// <code>"task_area": {"description": "slab 1 reinforcement", "host_ids": [123], "categories": ["OST_Rebar"], "element_ids": [456]}</code>
/// An element belongs to the area when its id is listed; or, with host_ids, when its host is listed (and its category is
/// listed, if categories are given); or, with categories alone, when its category is listed (the whole category of the
/// document). Categories are BuiltInCategory names (language-independent).
/// </summary>
public sealed class TaskArea
{
    public const int MaxIds = 20_000;
    public IReadOnlySet<long> ElementIds { get; }
    public IReadOnlySet<long> HostIds { get; }
    public IReadOnlySet<string> Categories { get; }
    public string? Description { get; }

    public TaskArea(IEnumerable<long> elementIds, IEnumerable<long> hostIds, IEnumerable<string> categories, string? description)
    {
        ElementIds = elementIds.ToHashSet();
        HostIds = hostIds.ToHashSet();
        Categories = categories.ToHashSet(StringComparer.Ordinal);
        Description = description;
        if (ElementIds.Count == 0 && HostIds.Count == 0 && Categories.Count == 0)
            throw new FormatException("task_area must list element_ids, host_ids or categories.");
        if (ElementIds.Count > MaxIds || HostIds.Count > MaxIds)
            throw new FormatException($"task_area lists more than {MaxIds} ids.");
        foreach (var c in Categories)
            if (!c.StartsWith("OST_", StringComparison.Ordinal) || c.Length < 5 || !c.Skip(4).All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_'))
                throw new FormatException($"task_area category '{c}' is not a BuiltInCategory name (OST_...).");
        if (ElementIds.Any(i => i <= 0) || HostIds.Any(i => i <= 0))
            throw new FormatException("task_area ids must be positive element ids.");
    }

    public bool Contains(long elementId, long? hostId, string? category)
    {
        if (ElementIds.Contains(elementId)) return true;
        var catOk = Categories.Count == 0 || (category != null && Categories.Contains(category));
        if (HostIds.Count > 0) return hostId is { } h && HostIds.Contains(h) && catOk;
        return Categories.Count > 0 && catOk;
    }

    /// <summary>Null when absent; FormatException when present but invalid (the whole policy is then read-only).</summary>
    public static TaskArea? Parse(JsonNode? node)
    {
        if (node == null) return null;
        if (node is not JsonObject o) throw new FormatException("task_area must be an object.");
        static IEnumerable<long> Longs(JsonNode? n) => (n as JsonArray ?? new JsonArray()).Select(x => (long)x!);
        static IEnumerable<string> Strs(JsonNode? n) => (n as JsonArray ?? new JsonArray()).Select(x => (string)x!);
        return new TaskArea(Longs(o["element_ids"]), Longs(o["host_ids"]), Strs(o["categories"]), (string?)o["description"]);
    }

    public JsonObject Summary() => new()
    {
        ["description"] = Description,
        ["element_ids"] = ElementIds.Count,
        ["host_ids"] = new JsonArray(HostIds.OrderBy(x => x).Take(50).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
        ["host_ids_count"] = HostIds.Count,
        ["host_ids_truncated"] = HostIds.Count > 50,
        ["categories"] = new JsonArray(Categories.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
    };
}
