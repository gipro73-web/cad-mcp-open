using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CadMcp.Engineering.Plans;

/// <summary>
/// Shared JSON helpers for DM-02 engineering modules, including deterministic Python-compatible JSON
/// serialization for <c>input_sha256</c> and <c>assumptions[].text</c> parity with the Python oracle.
/// </summary>
public static class JsonUtil
{
    public static readonly JsonSerializerOptions WriteIndented = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static readonly JsonSerializerOptions WriteCompact = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static JsonObject ParseObjectFile(string path)
    {
        var text = File.ReadAllText(path, Encoding.UTF8);
        return ParseObject(text, path);
    }

    public static JsonArray ParseArrayFile(string path)
    {
        var text = File.ReadAllText(path, Encoding.UTF8);
        var node = JsonNode.Parse(text);
        if (node is not JsonArray arr)
            throw new ArgumentException($"Expected JSON array in '{path}'.");
        return arr;
    }

    public static JsonObject ParseObject(string json, string context = "input")
    {
        var node = JsonNode.Parse(json);
        if (node is not JsonObject obj)
            throw new ArgumentException($"Expected JSON object in '{context}'.");
        return obj;
    }

    public static JsonObject RequireObject(JsonNode? node, string name)
    {
        if (node is JsonObject obj)
            return obj;
        throw new ArgumentException($"Expected JSON object for '{name}'.");
    }

    public static JsonArray RequireArray(JsonNode? node, string name)
    {
        if (node is JsonArray arr)
            return arr;
        throw new ArgumentException($"Expected JSON array for '{name}'.");
    }

    public static string RequireString(JsonNode? node, string name)
    {
        if (node is JsonValue v && v.GetValueKind() == JsonValueKind.String)
            return v.GetValue<string>();
        throw new ArgumentException($"Expected JSON string for '{name}'.");
    }

    public static string? GetOptionalString(JsonObject obj, string key)
    {
        if (obj.TryGetPropertyValue(key, out var node) && node is JsonValue v && v.GetValueKind() == JsonValueKind.String)
            return v.GetValue<string>();
        return null;
    }

    public static bool GetOptionalBool(JsonObject obj, string key, bool fallback = false)
    {
        if (obj.TryGetPropertyValue(key, out var node) && node is JsonValue v)
        {
            var kind = v.GetValueKind();
            if (kind == JsonValueKind.True) return true;
            if (kind == JsonValueKind.False) return false;
        }
        return fallback;
    }

    public static double RequireDouble(JsonNode? node, string name)
    {
        if (node is JsonValue v && TryGetDouble(v, out var d) && double.IsFinite(d))
            return d;
        throw new ArgumentException($"Expected finite JSON number for '{name}'.");
    }

    public static double GetOptionalDouble(JsonObject obj, string key, double fallback)
    {
        if (obj.TryGetPropertyValue(key, out var node) && node is JsonValue v && TryGetDouble(v, out var d) && double.IsFinite(d))
            return d;
        return fallback;
    }

    public static long RequireInt64(JsonNode? node, string name)
    {
        if (node is JsonValue v && TryGetInt64(v, out var l))
            return l;
        throw new ArgumentException($"Expected integer JSON number for '{name}'.");
    }

    public static bool TryGetInt64(JsonValue v, out long result)
    {
        if (v.GetValueKind() != JsonValueKind.Number)
        {
            result = 0;
            return false;
        }
        if (v.TryGetValue<long>(out result)) return true;
        if (v.TryGetValue<int>(out var i)) { result = i; return true; }
        if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number)
        {
            if (el.TryGetInt64(out result)) return true;
            if (el.TryGetDouble(out var d) && double.IsFinite(d) && d == Math.Truncate(d) && Math.Abs(d) < 9e15)
            {
                result = (long)d;
                return true;
            }
        }
        if (v.TryGetValue<double>(out var dv) && double.IsFinite(dv) && dv == Math.Truncate(dv) && Math.Abs(dv) < 9e15)
        {
            result = (long)dv;
            return true;
        }
        result = 0;
        return false;
    }

    public static bool TryGetDouble(JsonValue v, out double result)
    {
        if (v.GetValueKind() != JsonValueKind.Number)
        {
            result = 0;
            return false;
        }
        if (v.TryGetValue<double>(out result)) return true;
        if (v.TryGetValue<long>(out var l)) { result = l; return true; }
        if (v.TryGetValue<int>(out var i)) { result = i; return true; }
        if (v.TryGetValue<decimal>(out var dec)) { result = (double)dec; return true; }
        if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out result))
            return true;
        result = 0;
        return false;
    }

    public static bool IsIntegralJsonNumber(JsonValue v)
    {
        if (v.GetValueKind() != JsonValueKind.Number)
            return false;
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

    /// <summary>Creates an integer <see cref="JsonNode"/> when whole and within safe int64 range, otherwise a double.</summary>
    public static JsonNode NumberNode(double value)
    {
        if (double.IsFinite(value) && value == Math.Truncate(value) && Math.Abs(value) < 9e15)
            return JsonValue.Create((long)value)!;
        return JsonValue.Create(value)!;
    }

    public static string FormatGeneral(double value)
    {
        if (double.IsFinite(value) && value == Math.Truncate(value) && Math.Abs(value) < 9e15)
            return ((long)value).ToString(CultureInfo.InvariantCulture);
        return value.ToString("G", CultureInfo.InvariantCulture);
    }

    public static JsonNode? DeepCloneNode(JsonNode? node) => node?.DeepClone();

    /// <summary>
    /// Computes SHA-256 hex digest matching Python <c>json.dumps(obj, sort_keys=True, ensure_ascii=False)</c>,
    /// keeping <c>input_sha256</c> bit-for-bit identical across Python and C# plan generators.
    /// </summary>
    public static string PythonCompatSha256(JsonNode? node)
    {
        var raw = Encoding.UTF8.GetBytes(SerializePythonCompat(node, sortKeys: true));
        return Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
    }

    /// <summary>
    /// Serializes JSON matching Python's <c>json.dumps(node, ensure_ascii=False, sort_keys=sortKeys)</c>
    /// (default <c>", "</c> and <c>": "</c> separators, unescaped non-ASCII Unicode, float vs int preservation).
    /// </summary>
    public static string SerializePythonCompat(JsonNode? node, bool sortKeys)
    {
        var sb = new StringBuilder();
        WritePythonCompat(node, sortKeys, sb);
        return sb.ToString();
    }

    private static void WritePythonCompat(JsonNode? node, bool sortKeys, StringBuilder sb)
    {
        switch (node)
        {
            case null:
                sb.Append("null");
                return;
            case JsonObject obj:
                sb.Append('{');
                var entries = sortKeys
                    ? obj.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    : (IEnumerable<KeyValuePair<string, JsonNode?>>)obj;
                var first = true;
                foreach (var kv in entries)
                {
                    if (!first) sb.Append(", ");
                    first = false;
                    WritePythonString(kv.Key, sb);
                    sb.Append(": ");
                    WritePythonCompat(kv.Value, sortKeys, sb);
                }
                sb.Append('}');
                return;
            case JsonArray arr:
                sb.Append('[');
                for (var i = 0; i < arr.Count; i++)
                {
                    if (i > 0) sb.Append(", ");
                    WritePythonCompat(arr[i], sortKeys, sb);
                }
                sb.Append(']');
                return;
            case JsonValue val:
                WritePythonValue(val, sb);
                return;
        }
    }

    private static void WritePythonValue(JsonValue val, StringBuilder sb)
    {
        switch (val.GetValueKind())
        {
            case JsonValueKind.Null:
                sb.Append("null");
                return;
            case JsonValueKind.True:
                sb.Append("true");
                return;
            case JsonValueKind.False:
                sb.Append("false");
                return;
            case JsonValueKind.String:
                WritePythonString(val.GetValue<string>(), sb);
                return;
            case JsonValueKind.Number:
                WritePythonNumber(val, sb);
                return;
            default:
                sb.Append(val.ToJsonString());
                return;
        }
    }

    private static void WritePythonNumber(JsonValue val, StringBuilder sb)
    {
        if (val.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number)
        {
            var raw = el.GetRawText();
            if (raw.IndexOfAny(new[] { '.', 'e', 'E' }) >= 0)
            {
                sb.Append(FormatPythonFloat(el.GetDouble()));
                return;
            }
            sb.Append(raw);
            return;
        }
        if (val.TryGetValue<int>(out var i))
        {
            sb.Append(i.ToString(CultureInfo.InvariantCulture));
            return;
        }
        if (val.TryGetValue<long>(out var l))
        {
            sb.Append(l.ToString(CultureInfo.InvariantCulture));
            return;
        }
        if (TryGetDouble(val, out var d))
        {
            sb.Append(FormatPythonFloat(d));
            return;
        }
        sb.Append(val.ToJsonString());
    }

    private static string FormatPythonFloat(double d)
    {
        if (!double.IsFinite(d))
            throw new ArgumentException("Non-finite float cannot be serialized to JSON.");
        var s = d.ToString(CultureInfo.InvariantCulture);
        if (s.Contains('E', StringComparison.Ordinal))
            return s.Replace("E", "e", StringComparison.Ordinal);
        if (!s.Contains('.', StringComparison.Ordinal))
            return s + ".0";
        return s;
    }

    private static void WritePythonString(string s, StringBuilder sb)
    {
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20)
                        sb.Append($"\\u{(int)c:x4}");
                    else
                        sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    /// <summary>Structural JSON value equality with JSON Schema numeric equivalence (500 == 500.0, true != 1).</summary>
    public static bool JsonValuesEqual(JsonNode? a, JsonNode? b)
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
        if (a is JsonArray aa && b is JsonArray ab)
        {
            if (aa.Count != ab.Count) return false;
            for (var i = 0; i < aa.Count; i++)
            {
                if (!JsonValuesEqual(aa[i], ab[i]))
                    return false;
            }
            return true;
        }
        if (a is JsonObject oa && b is JsonObject ob)
        {
            if (oa.Count != ob.Count) return false;
            foreach (var (k, v) in oa)
            {
                if (!ob.TryGetPropertyValue(k, out var ov) || !JsonValuesEqual(v, ov))
                    return false;
            }
            return true;
        }
        return false;
    }
}
