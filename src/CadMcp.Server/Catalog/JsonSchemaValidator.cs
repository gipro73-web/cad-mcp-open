using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CadMcp.Server.Catalog;

/// <summary>
/// Strict JSON Schema (Draft 2020-12 subset) runtime validator covering every keyword used by the
/// 81 MCP tool schemas in <see cref="ToolCatalog"/> without pulling third-party schema packages.
/// </summary>
public static class JsonSchemaValidator
{
    private static readonly ConcurrentDictionary<string, Regex> PatternCache = new(StringComparer.Ordinal);
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Complete allowlist of JSON Schema keywords handled by <see cref="JsonSchemaValidator"/>
    /// (enforced validation keywords plus non-validating annotation metadata). Any other keyword
    /// causes <see cref="Validate"/> to fail closed and is flagged by <see cref="FindUnsupportedKeywords"/>.
    /// </summary>
    public static readonly IReadOnlySet<string> SupportedKeywords = new HashSet<string>(StringComparer.Ordinal)
    {
        // Structural / validation keywords enforced in ValidateNode/ValidateObject/ValidateArray/ValidateString/ValidateNumber
        "type",
        "properties",
        "required",
        "additionalProperties",
        "minProperties",
        "items",
        "minItems",
        "maxItems",
        "minLength",
        "maxLength",
        "pattern",
        "minimum",
        "maximum",
        "exclusiveMinimum",
        "exclusiveMaximum",
        "enum",
        "anyOf",
        // Annotation-only metadata keywords (non-validating)
        "description",
        "default",
        "title",
    };

    /// <summary>
    /// Recursively walks JSON Schema nodes (distinguishing object property names under <c>properties</c>
    /// from schema keywords) and returns any unsupported schema keywords with their schema path.
    /// </summary>
    public static IReadOnlyList<string> FindUnsupportedKeywords(JsonObject schema)
    {
        var unsupported = new List<string>();
        WalkSchemaKeywords(schema, "$", unsupported);
        return unsupported;
    }

    private static void WalkSchemaKeywords(JsonObject schema, string path, List<string> unsupported)
    {
        foreach (var (key, val) in schema)
        {
            if (!SupportedKeywords.Contains(key))
            {
                unsupported.Add($"{path}.{key}");
                continue;
            }

            if (key == "properties" && val is JsonObject propsObj)
            {
                // Keys of 'properties' are instance property names, NOT JSON Schema keywords.
                foreach (var (propName, propSchemaNode) in propsObj)
                {
                    if (propSchemaNode is JsonObject propSchema)
                        WalkSchemaKeywords(propSchema, $"{path}.properties[{propName}]", unsupported);
                }
            }
            else if (key == "additionalProperties" && val is JsonObject addSchema)
            {
                WalkSchemaKeywords(addSchema, $"{path}.additionalProperties", unsupported);
            }
            else if (key == "items" && val is JsonObject itemsSchema)
            {
                WalkSchemaKeywords(itemsSchema, $"{path}.items", unsupported);
            }
            else if (key == "anyOf" && val is JsonArray anyOfArr)
            {
                for (var i = 0; i < anyOfArr.Count; i++)
                {
                    if (anyOfArr[i] is JsonObject subSchema)
                        WalkSchemaKeywords(subSchema, $"{path}.anyOf[{i}]", unsupported);
                }
            }
        }
    }

    public static IReadOnlyList<string> Validate(JsonObject schema, JsonNode? instance)
    {
        var errors = new List<string>();
        ValidateNode(schema, instance, "$", errors);
        return errors;
    }

    public static string FormatError(IReadOnlyList<string> errors) =>
        "Input validation error: " + string.Join("; ", errors);

    private static void ValidateNode(JsonObject schema, JsonNode? value, string path, List<string> errors)
    {
        if (schema.Count == 0)
            return;

        // Fail closed on any unsupported JSON Schema keyword (DM01-05).
        var hasUnsupported = false;
        foreach (var (key, _) in schema)
        {
            if (!SupportedKeywords.Contains(key))
            {
                errors.Add($"{path}: unsupported JSON Schema keyword '{key}'");
                hasUnsupported = true;
            }
        }
        if (hasUnsupported)
            return;

        if (schema["anyOf"] is JsonArray anyOf)
        {
            var matched = false;
            foreach (var sub in anyOf)
            {
                if (sub is not JsonObject subSchema) continue;
                var subErrors = new List<string>();
                ValidateNode(subSchema, value, path, subErrors);
                if (subErrors.Count == 0)
                {
                    matched = true;
                    break;
                }
            }
            if (!matched)
                errors.Add($"{path}: value does not match any allowed schema in anyOf");
        }

        if (schema["type"] is JsonNode typeNode)
        {
            if (!MatchesType(typeNode, value))
            {
                errors.Add($"{path}: expected type {typeNode.ToJsonString()}, got {DescribeKind(value)}");
                return;
            }
        }

        if (schema["enum"] is JsonArray enumValues)
        {
            if (!enumValues.Any(e => JsonValuesEqual(e, value)))
            {
                errors.Add($"{path}: value is not one of the allowed enum values");
                return;
            }
        }

        if (value is JsonObject obj)
        {
            ValidateObject(schema, obj, path, errors);
        }
        else if (value is JsonArray arr)
        {
            ValidateArray(schema, arr, path, errors);
        }
        else if (value is JsonValue jv)
        {
            var kind = jv.GetValueKind();
            if (kind == JsonValueKind.String)
                ValidateString(schema, jv.GetValue<string>(), path, errors);
            else if (kind == JsonValueKind.Number)
                ValidateNumber(schema, jv, path, errors);
        }
    }

    private static void ValidateObject(JsonObject schema, JsonObject obj, string path, List<string> errors)
    {
        if (schema["minProperties"] is JsonValue minPropsVal && TryGetInt64(minPropsVal, out var minProps))
        {
            if (obj.Count < minProps)
                errors.Add($"{path}: object has {obj.Count} properties, minimum is {minProps}");
        }

        if (schema["required"] is JsonArray required)
        {
            foreach (var req in required)
            {
                var propName = req?.GetValue<string>();
                if (propName != null && !obj.ContainsKey(propName))
                    errors.Add($"{path}: '{propName}' is a required property");
            }
        }

        var properties = schema["properties"] as JsonObject;
        var additional = schema["additionalProperties"];

        foreach (var (key, propVal) in obj)
        {
            var childPath = $"{path}.{key}";
            if (properties != null && properties.TryGetPropertyValue(key, out var propSchemaNode))
            {
                if (propSchemaNode is JsonObject propSchema)
                    ValidateNode(propSchema, propVal, childPath, errors);
            }
            else if (additional is JsonValue addBool && addBool.GetValueKind() == JsonValueKind.False)
            {
                errors.Add($"{path}: Additional properties are not allowed ('{key}' was unexpected)");
            }
            else if (additional is JsonObject addSchema)
            {
                ValidateNode(addSchema, propVal, childPath, errors);
            }
        }
    }

    private static void ValidateArray(JsonObject schema, JsonArray arr, string path, List<string> errors)
    {
        if (schema["minItems"] is JsonValue minVal && TryGetInt64(minVal, out var minItems) && arr.Count < minItems)
            errors.Add($"{path}: array length {arr.Count} is less than minItems {minItems}");
        if (schema["maxItems"] is JsonValue maxVal && TryGetInt64(maxVal, out var maxItems) && arr.Count > maxItems)
            errors.Add($"{path}: array length {arr.Count} exceeds maxItems {maxItems}");

        if (schema["items"] is JsonObject itemSchema)
        {
            for (var i = 0; i < arr.Count; i++)
                ValidateNode(itemSchema, arr[i], $"{path}[{i}]", errors);
        }
    }

    private static void ValidateString(JsonObject schema, string str, string path, List<string> errors)
    {
        var runeCount = CountRunes(str);
        if (schema["minLength"] is JsonValue minVal && TryGetInt64(minVal, out var minLen) && runeCount < minLen)
            errors.Add($"{path}: string length {runeCount} is less than minLength {minLen}");
        if (schema["maxLength"] is JsonValue maxVal && TryGetInt64(maxVal, out var maxLen) && runeCount > maxLen)
            errors.Add($"{path}: string length {runeCount} exceeds maxLength {maxLen}");
        if (schema["pattern"] is JsonValue patVal && patVal.GetValueKind() == JsonValueKind.String)
        {
            var pattern = patVal.GetValue<string>();
            var regex = PatternCache.GetOrAdd(pattern, p =>
            {
                // Anchor '$' strictly to end-of-string (not before trailing '\n') matching JSON Schema semantics.
                var normalized = p.EndsWith('$') && !p.EndsWith(@"\$", StringComparison.Ordinal)
                    ? p[..^1] + @"\z"
                    : p;
                return new Regex(normalized, RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);
            });
            if (!regex.IsMatch(str))
                errors.Add($"{path}: string does not match pattern '{pattern}'");
        }
    }

    private static void ValidateNumber(JsonObject schema, JsonValue jv, string path, List<string> errors)
    {
        if (!TryGetDouble(jv, out var num) || !double.IsFinite(num))
        {
            errors.Add($"{path}: number must be finite");
            return;
        }
        if (schema["minimum"] is JsonValue minVal && TryGetDouble(minVal, out var min) && num < min)
            errors.Add($"{path}: {num.ToString(CultureInfo.InvariantCulture)} is less than minimum {min.ToString(CultureInfo.InvariantCulture)}");
        if (schema["maximum"] is JsonValue maxVal && TryGetDouble(maxVal, out var max) && num > max)
            errors.Add($"{path}: {num.ToString(CultureInfo.InvariantCulture)} is greater than maximum {max.ToString(CultureInfo.InvariantCulture)}");
        if (schema["exclusiveMinimum"] is JsonValue exMinVal && TryGetDouble(exMinVal, out var exMin) && num <= exMin)
            errors.Add($"{path}: {num.ToString(CultureInfo.InvariantCulture)} must be greater than {exMin.ToString(CultureInfo.InvariantCulture)}");
        if (schema["exclusiveMaximum"] is JsonValue exMaxVal && TryGetDouble(exMaxVal, out var exMax) && num >= exMax)
            errors.Add($"{path}: {num.ToString(CultureInfo.InvariantCulture)} must be less than {exMax.ToString(CultureInfo.InvariantCulture)}");
    }

    private static bool MatchesType(JsonNode typeNode, JsonNode? value)
    {
        if (typeNode is JsonValue single && single.GetValueKind() == JsonValueKind.String)
            return MatchesSingleType(single.GetValue<string>(), value);
        if (typeNode is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is JsonValue v && v.GetValueKind() == JsonValueKind.String && MatchesSingleType(v.GetValue<string>(), value))
                    return true;
            }
            return false;
        }
        return false;
    }

    private static bool MatchesSingleType(string expected, JsonNode? value) => expected switch
    {
        "null" => value is null || (value is JsonValue v && v.GetValueKind() == JsonValueKind.Null),
        "object" => value is JsonObject,
        "array" => value is JsonArray,
        "string" => value is JsonValue v && v.GetValueKind() == JsonValueKind.String,
        "boolean" => value is JsonValue v && (v.GetValueKind() == JsonValueKind.True || v.GetValueKind() == JsonValueKind.False),
        "number" => value is JsonValue v && v.GetValueKind() == JsonValueKind.Number && TryGetDouble(v, out var d) && double.IsFinite(d),
        "integer" => value is JsonValue v && v.GetValueKind() == JsonValueKind.Number && IsIntegralJsonNumber(v),
        _ => false,
    };

    private static bool IsIntegralJsonNumber(JsonValue v)
    {
        if (v.TryGetValue<int>(out _) || v.TryGetValue<long>(out _) || v.TryGetValue<uint>(out _) ||
            v.TryGetValue<ulong>(out _) || v.TryGetValue<short>(out _) || v.TryGetValue<byte>(out _))
            return true;
        if (v.TryGetValue<decimal>(out var dec))
            return decimal.Truncate(dec) == dec;
        if (v.TryGetValue<double>(out var d))
            return double.IsFinite(d) && Math.Truncate(d) == d;
        if (v.TryGetValue<float>(out var f))
            return float.IsFinite(f) && MathF.Truncate(f) == f;
        if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number)
        {
            if (el.TryGetInt64(out _)) return true;
            if (el.TryGetDecimal(out var ed)) return decimal.Truncate(ed) == ed;
            if (el.TryGetDouble(out var dbl)) return double.IsFinite(dbl) && Math.Truncate(dbl) == dbl;
        }
        return false;
    }

    private static bool TryGetInt64(JsonValue v, out long result)
    {
        if (v.TryGetValue<long>(out result)) return true;
        if (v.TryGetValue<int>(out var i)) { result = i; return true; }
        if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out result)) return true;
        result = 0;
        return false;
    }

    private static bool TryGetDouble(JsonValue v, out double result)
    {
        if (v.TryGetValue<double>(out result)) return true;
        if (v.TryGetValue<long>(out var l)) { result = l; return true; }
        if (v.TryGetValue<int>(out var i)) { result = i; return true; }
        if (v.TryGetValue<decimal>(out var dec)) { result = (double)dec; return true; }
        if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out result)) return true;
        result = 0;
        return false;
    }

    private static int CountRunes(string s)
    {
        var count = 0;
        foreach (var _ in s.EnumerateRunes())
            count++;
        return count;
    }

    private static bool JsonValuesEqual(JsonNode? a, JsonNode? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        if (a is JsonValue va && b is JsonValue vb)
        {
            var ka = va.GetValueKind();
            var kb = vb.GetValueKind();
            if (ka == JsonValueKind.Number && kb == JsonValueKind.Number)
                return TryGetDouble(va, out var da) && TryGetDouble(vb, out var db) && da.Equals(db);
            if (ka != kb) return false;
            return ka switch
            {
                JsonValueKind.String => string.Equals(va.GetValue<string>(), vb.GetValue<string>(), StringComparison.Ordinal),
                JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null => true,
                _ => string.Equals(va.ToJsonString(), vb.ToJsonString(), StringComparison.Ordinal),
            };
        }
        return JsonNode.DeepEquals(a, b);
    }

    private static string DescribeKind(JsonNode? node) => node switch
    {
        null => "null",
        JsonObject => "object",
        JsonArray => "array",
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.Number => IsIntegralJsonNumber(v) ? "integer" : "number",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValueKind.Null => "null",
            _ => "unknown",
        },
        _ => "unknown",
    };
}
