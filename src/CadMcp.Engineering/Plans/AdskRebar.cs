using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CadMcp.Engineering.Plans;

public sealed class RebarProfileException : ArgumentException
{
    public RebarProfileException(string message) : base(message) { }
}

/// <summary>
/// ADSK KZh v3.0 rebar classification helpers (pure data, no Revit types).
/// Exact port of <c>core/cadmcp/plans/adsk_rebar.py</c>. Nothing here substitutes one class for another.
/// </summary>
public static class AdskRebar
{
    public static string FormatDiameter(double d) =>
        double.IsFinite(d) && d == Math.Truncate(d) && Math.Abs(d) < 9e15
            ? ((long)d).ToString(CultureInfo.InvariantCulture)
            : d.ToString("G", CultureInfo.InvariantCulture);

    public static string Slug(string cls)
    {
        var sb = new StringBuilder(cls.Length);
        foreach (var ch in cls)
        {
            sb.Append(ch switch
            {
                'А' => 'A',
                'С' => 'C',
                'В' => 'B',
                'р' => 'p',
                _ => ch,
            });
        }
        return sb.ToString().ToLowerInvariant();
    }

    public static JsonObject RebarClass(JsonObject profile, string cls)
    {
        if (profile["rebar_classes"] is JsonObject classes &&
            classes.TryGetPropertyValue(cls, out var rcNode) &&
            rcNode is JsonObject rc)
        {
            return rc;
        }
        throw new RebarProfileException($"Rebar class {cls} has no profile mapping (no substitution).");
    }

    public static string BarTypeName(JsonObject profile, string cls, double d)
    {
        var rc = RebarClass(profile, cls);
        var pattern = JsonUtil.RequireString(rc["bar_type_pattern"], $"rebar_classes.{cls}.bar_type_pattern");
        return pattern.Replace("{d}", FormatDiameter(d), StringComparison.Ordinal);
    }

    public static string? ExpectedMaterial(JsonObject profile, string cls)
    {
        var rc = RebarClass(profile, cls);
        return rc["verification"] is JsonObject ver ? JsonUtil.GetOptionalString(ver, "material_exact") : null;
    }

    /// <summary>
    /// <c>mcp_call</c> steps that create (or verify existing) derived bar types of a class.
    /// </summary>
    public static List<JsonObject> DerivationCalls(JsonObject profile, string cls, IEnumerable<double> diameters, string runId)
    {
        var rc = RebarClass(profile, cls);
        var status = JsonUtil.GetOptionalString(rc, "status");
        if (string.Equals(status, "ABSENT_IN_TEMPLATE", StringComparison.Ordinal))
            throw new RebarProfileException($"{cls} is absent in the template and has no derivation in the profile.");
        if (!string.Equals(status, "DERIVED_IN_PROJECT", StringComparison.Ordinal))
            return new List<JsonObject>();

        var der = JsonUtil.RequireObject(rc["derivation"], $"rebar_classes.{cls}.derivation");
        var mat = JsonUtil.RequireObject(der["material"], $"rebar_classes.{cls}.derivation.material");
        var duplicateFrom = JsonUtil.RequireString(mat["duplicate_from"], $"rebar_classes.{cls}.derivation.material.duplicate_from");
        var matName = JsonUtil.RequireString(mat["name"], $"rebar_classes.{cls}.derivation.material.name");
        var sourcePattern = JsonUtil.RequireString(der["source_bar_type_pattern"], $"rebar_classes.{cls}.derivation.source_bar_type_pattern");
        var targetPattern = JsonUtil.RequireString(rc["bar_type_pattern"], $"rebar_classes.{cls}.bar_type_pattern");
        var typeParamsTemplate = JsonUtil.RequireObject(der["type_params"], $"rebar_classes.{cls}.derivation.type_params");

        var slug = Slug(cls);
        var calls = new List<JsonObject>
        {
            new()
            {
                ["label"] = $"mat_{slug}",
                ["tool"] = "revit_duplicate_material",
                ["args"] = new JsonObject
                {
                    ["source"] = new JsonObject { ["name"] = duplicateFrom },
                    ["new_name"] = matName,
                    ["on_existing"] = "verify",
                    ["expected_document_id"] = "$DOC",
                    ["idempotency_key"] = $"{runId}:mat_{slug}",
                },
            },
        };

        foreach (var d in diameters.Distinct().Order())
        {
            var dStr = FormatDiameter(d);
            var tp = (JsonObject)FormatNode(typeParamsTemplate, dStr)!;
            calls.Add(new JsonObject
            {
                ["label"] = $"bt_{slug}_{dStr}",
                ["tool"] = "revit_derive_rebar_bar_type",
                ["args"] = new JsonObject
                {
                    ["source"] = sourcePattern.Replace("{d}", dStr, StringComparison.Ordinal),
                    ["new_name"] = targetPattern.Replace("{d}", dStr, StringComparison.Ordinal),
                    ["material"] = new JsonObject { ["name"] = matName },
                    ["type_params"] = tp,
                    ["on_existing"] = "verify",
                    ["expected_document_id"] = "$DOC",
                    ["idempotency_key"] = $"{runId}:bt_{slug}_{dStr}",
                },
            });
        }

        return calls;
    }

    /// <summary>
    /// Instance parameters for a rebar set, preserving key order: key-schedule key FIRST,
    /// followed by <c>required_rebar_instance_flags</c>, followed by <c>ADSK_Позиция</c>.
    /// </summary>
    public static JsonObject RebarInstanceParams(JsonObject profile, string role, string position)
    {
        var doc = JsonUtil.RequireObject(profile["documentation"], "documentation");
        var rs = JsonUtil.RequireObject(doc["rebar_schedule"], "documentation.rebar_schedule");
        var result = new JsonObject();

        if (rs["key_schedule"] is JsonObject ks)
        {
            var roleKeys = JsonUtil.RequireObject(ks["role_keys"], "documentation.rebar_schedule.key_schedule.role_keys");
            var key = JsonUtil.GetOptionalString(roleKeys, role);
            if (key is null)
                throw new RebarProfileException($"No key-schedule key for rebar role '{role}' in the profile.");
            var keyParam = JsonUtil.RequireString(ks["key_parameter"], "documentation.rebar_schedule.key_schedule.key_parameter");
            result[keyParam] = new JsonObject { ["key"] = key };
        }

        if (rs["required_rebar_instance_flags"] is JsonObject flags)
        {
            foreach (var (k, v) in flags)
                result[k] = JsonUtil.DeepCloneNode(v);
        }

        result["ADSK_Позиция"] = new JsonObject { ["value"] = position };
        return result;
    }

    public static double? NominalMass(JsonObject profile, string cls, double d)
    {
        var rc = RebarClass(profile, cls);
        if (rc["nominal_linear_mass_kg_m"] is not JsonObject masses)
            return null;
        if (!masses.TryGetPropertyValue(FormatDiameter(d), out var entry) || entry is not JsonObject entryObj)
            return null;
        return entryObj["value"] is JsonValue jv && JsonUtil.TryGetDouble(jv, out var val) ? val : null;
    }

    private static JsonNode? FormatNode(JsonNode? node, string dStr)
    {
        if (node is null)
            return null;
        if (node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String)
            return JsonValue.Create(jv.GetValue<string>().Replace("{d}", dStr, StringComparison.Ordinal));
        if (node is JsonObject obj)
        {
            var clone = new JsonObject();
            foreach (var (k, v) in obj)
                clone[k] = FormatNode(v, dStr);
            return clone;
        }
        return node.DeepClone();
    }
}
