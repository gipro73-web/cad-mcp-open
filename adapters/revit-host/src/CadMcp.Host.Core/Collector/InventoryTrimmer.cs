using System.Text.Json.Nodes;

namespace CadMcp.Host.Core.Collector;

/// <summary>
/// Pure cross-platform .NET 10 port of <c>tools/inventory/trim_inventory.py</c>.
/// Trims a full ADSK KZh inventory snapshot to the repo-sized rebar-class evidence subset:
/// bar types matching any class prefix, their materials and prefix-matching materials,
/// all rebar instances, key schedules and <c>QA </c>-prefixed schedules, bindings, and metadata.
/// </summary>
public static class InventoryTrimmer
{
    public static readonly string[] DefaultPrefixes = ["А500", "В500С"];

    public static JsonObject Trim(JsonObject inventorySnapshot, IReadOnlyList<string>? prefixes = null)
    {
        if (inventorySnapshot["data"] is not JsonObject data)
            throw new ArgumentException("Inventory snapshot missing required object field 'data'.", nameof(inventorySnapshot));

        var effectivePrefixes = prefixes is { Count: > 0 } ? prefixes : DefaultPrefixes;

        var allBarTypes = RequireArray(data, "rebar_bar_types");
        var allMaterials = RequireArray(data, "materials");
        var allSchedules = RequireArray(data, "schedules");
        var allInstances = RequireArray(data, "rebar_instances");

        var bts = new JsonArray();
        var usedMaterialIds = new HashSet<long>();
        foreach (var item in allBarTypes.OfType<JsonObject>())
        {
            var name = GetString(item, "name") ?? "";
            if (effectivePrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal)))
            {
                bts.Add(item.DeepClone());
                if (TryGetInt64(item["material_id"], out var mid))
                    usedMaterialIds.Add(mid);
            }
        }

        var mats = new JsonArray();
        foreach (var item in allMaterials.OfType<JsonObject>())
        {
            var name = GetString(item, "name") ?? "";
            var idMatch = TryGetInt64(item["id"], out var mid) && usedMaterialIds.Contains(mid);
            var nameMatch = effectivePrefixes.Any(p => name.Contains(p, StringComparison.Ordinal));
            if (idMatch || nameMatch)
                mats.Add(item.DeepClone());
        }

        var sch = new JsonArray();
        foreach (var item in allSchedules.OfType<JsonObject>())
        {
            var isKey = item["is_key_schedule"] is JsonValue kv && kv.TryGetValue<bool>(out var kb) && kb;
            var name = GetString(item, "name") ?? "";
            if (isKey || name.StartsWith("QA ", StringComparison.Ordinal))
                sch.Add(item.DeepClone());
        }

        var prefixesArr = new JsonArray();
        foreach (var p in effectivePrefixes)
            prefixesArr.Add(p);

        var trimmedData = new JsonObject
        {
            ["title"] = data["title"]?.DeepClone(),
            ["rebar_bar_types"] = bts,
            ["materials"] = mats,
            ["rebar_instances"] = allInstances.DeepClone(),
            ["schedules"] = sch,
            ["rebar_category_bindings"] = data["rebar_category_bindings"]?.DeepClone(),
            ["shared_parameters_subset"] = data["shared_parameters_subset"]?.DeepClone(),
            ["trimmed"] = new JsonObject
            {
                ["prefixes"] = prefixesArr,
                ["bar_types_total"] = allBarTypes.Count,
                ["materials_total"] = allMaterials.Count,
                ["schedule_names_all"] = data["schedule_names_all"]?.DeepClone(),
            },
        };

        var output = new JsonObject();
        foreach (var kv in inventorySnapshot)
        {
            output[kv.Key] = string.Equals(kv.Key, "data", StringComparison.Ordinal)
                ? trimmedData
                : kv.Value?.DeepClone();
        }
        return output;
    }

    private static JsonArray RequireArray(JsonObject obj, string key) =>
        obj[key] as JsonArray ?? throw new ArgumentException($"Inventory data missing required array '{key}'.");

    private static string? GetString(JsonObject obj, string key) =>
        obj[key] is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : null;

    private static bool TryGetInt64(JsonNode? node, out long value)
    {
        value = 0;
        if (node is not JsonValue jv) return false;
        if (jv.TryGetValue<long>(out var l)) { value = l; return true; }
        if (jv.TryGetValue<int>(out var i)) { value = i; return true; }
        return false;
    }
}
