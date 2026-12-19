using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CadMcp.Validation.Common;

/// <summary>
/// Shared JSON, formatting, rounding, and regex helpers for DM-03 independent validators.
/// </summary>
public static class ValidationJson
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

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly Regex PythonNamedGroupRe = new(@"\(\?P<([A-Za-z_][A-Za-z0-9_]*)>", RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);
    private static readonly ConcurrentDictionary<string, Regex> RegexCache = new(StringComparer.Ordinal);

    public static JsonObject ParseObjectFile(string path)
    {
        var node = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
        if (node is not JsonObject obj)
            throw new ArgumentException($"Expected JSON object in '{path}'.");
        return obj;
    }

    public static JsonArray ParseArrayFile(string path)
    {
        var node = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
        if (node is not JsonArray arr)
            throw new ArgumentException($"Expected JSON array in '{path}'.");
        return arr;
    }

    public static JsonNode? ParseNodeFile(string path) =>
        JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));

    public static JsonObject RequireObject(JsonNode? node, string name) =>
        node is JsonObject obj ? obj : throw new ArgumentException($"Expected JSON object for '{name}'.");

    public static JsonArray RequireArray(JsonNode? node, string name) =>
        node is JsonArray arr ? arr : throw new ArgumentException($"Expected JSON array for '{name}'.");

    public static string RequireString(JsonNode? node, string name) =>
        node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String
            ? jv.GetValue<string>()
            : throw new ArgumentException($"Expected JSON string for '{name}'.");

    public static string? GetOptionalString(JsonObject? obj, string key) =>
        obj is not null && obj.TryGetPropertyValue(key, out var node) && node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String
            ? jv.GetValue<string>()
            : null;

    public static bool? GetOptionalBool(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is not JsonValue jv)
            return null;
        return jv.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }

    public static bool IsTruthy(JsonNode? node)
    {
        if (node is null) return false;
        if (node is JsonObject o) return o.Count > 0;
        if (node is JsonArray a) return a.Count > 0;
        if (node is JsonValue v)
        {
            return v.GetValueKind() switch
            {
                JsonValueKind.Null or JsonValueKind.False or JsonValueKind.Undefined => false,
                JsonValueKind.True => true,
                JsonValueKind.String => v.GetValue<string>().Length > 0,
                JsonValueKind.Number => TryGetDouble(v, out var d) && d != 0.0,
                _ => true,
            };
        }
        return true;
    }

    public static double RequireDouble(JsonNode? node, string name) =>
        TryGetDouble(node, out var d) && double.IsFinite(d)
            ? d
            : throw new ArgumentException($"Expected finite JSON number for '{name}'.");

    public static double? GetOptionalDouble(JsonObject? obj, string key) =>
        obj is not null && obj.TryGetPropertyValue(key, out var node) && TryGetDouble(node, out var d) && double.IsFinite(d)
            ? d
            : null;

    public static long RequireInt64(JsonNode? node, string name) =>
        TryGetInt64(node, out var l)
            ? l
            : throw new ArgumentException($"Expected integer JSON number for '{name}'.");

    public static long? GetOptionalInt64(JsonObject? obj, string key) =>
        obj is not null && obj.TryGetPropertyValue(key, out var node) && TryGetInt64(node, out var l)
            ? l
            : null;

    public static bool TryGetInt64(JsonNode? node, out long result)
    {
        result = 0;
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number)
            return false;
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
        return false;
    }

    public static bool TryGetDouble(JsonNode? node, out double result)
    {
        result = 0;
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number)
            return false;
        if (v.TryGetValue<double>(out result)) return true;
        if (v.TryGetValue<long>(out var l)) { result = l; return true; }
        if (v.TryGetValue<int>(out var i)) { result = i; return true; }
        if (v.TryGetValue<decimal>(out var dec)) { result = (double)dec; return true; }
        if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out result))
            return true;
        return false;
    }

    public static string? NodeAsString(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonValue jv)
        {
            return jv.GetValueKind() switch
            {
                JsonValueKind.Null => null,
                JsonValueKind.String => jv.GetValue<string>(),
                JsonValueKind.True => "True",
                JsonValueKind.False => "False",
                JsonValueKind.Number => TryGetInt64(jv, out var l) && !IsFloatToken(jv)
                    ? l.ToString(CultureInfo.InvariantCulture)
                    : FormatPyFloat(RequireDouble(jv, "num")),
                _ => jv.ToJsonString(),
            };
        }
        return node.ToJsonString(WriteCompact);
    }

    private static bool IsFloatToken(JsonValue jv)
    {
        if (jv.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number)
            return el.GetRawText().IndexOfAny(new[] { '.', 'e', 'E' }) >= 0;
        return jv.TryGetValue<double>(out _) || jv.TryGetValue<float>(out _) || jv.TryGetValue<decimal>(out _);
    }

    public static double RoundEven(double value, int digits) =>
        Math.Round(value, digits, MidpointRounding.ToEven);

    public static long RoundInt(double value) =>
        (long)Math.Round(value, 0, MidpointRounding.ToEven);

    public static bool Close(double? a, double? b, double tol) =>
        a.HasValue && b.HasValue && Math.Abs(a.Value - b.Value) <= tol;

    public static string FormatDiameter(double d) =>
        double.IsFinite(d) && d == Math.Truncate(d) && Math.Abs(d) < 9e15
            ? ((long)d).ToString(CultureInfo.InvariantCulture)
            : d.ToString("G", CultureInfo.InvariantCulture);

    public static string FormatGeneral(double d) =>
        d.ToString("G", CultureInfo.InvariantCulture);

    public static string FormatPyFloat(double d)
    {
        var s = d.ToString(CultureInfo.InvariantCulture);
        if (s.Contains('E', StringComparison.Ordinal))
            return s.Replace("E", "e", StringComparison.Ordinal);
        if (!s.Contains('.', StringComparison.Ordinal))
            return s + ".0";
        return s;
    }

    public static double? ParseNumber(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var norm = text.Trim().Replace("−", "-", StringComparison.Ordinal).Replace(',', '.');
        return double.TryParse(norm, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;
    }

    public static JsonNode NumberNode(double value) =>
        double.IsFinite(value) && value == Math.Truncate(value) && Math.Abs(value) < 9e15
            ? JsonValue.Create((long)value)!
            : JsonValue.Create(value)!;

    public static JsonNode? DeepClone(JsonNode? node) => node?.DeepClone();

    public static Regex CompileSearchRegex(string pattern) =>
        RegexCache.GetOrAdd("SEARCH:" + pattern, _ =>
        {
            var translated = PythonNamedGroupRe.Replace(pattern, "(?<$1>");
            return new Regex(translated, RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);
        });

    public static Regex CompileFullMatchRegex(string pattern) =>
        RegexCache.GetOrAdd("FULL:" + pattern, _ =>
        {
            var translated = PythonNamedGroupRe.Replace(pattern, "(?<$1>");
            return new Regex(@"\A(?:" + translated + @")\z", RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);
        });

    public static bool JsonDeepEquals(JsonNode? a, JsonNode? b)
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
                if (!JsonDeepEquals(aa[i], ab[i])) return false;
            return true;
        }
        if (a is JsonObject oa && b is JsonObject ob)
        {
            if (oa.Count != ob.Count) return false;
            foreach (var (k, v) in oa)
                if (!ob.TryGetPropertyValue(k, out var ov) || !JsonDeepEquals(v, ov)) return false;
            return true;
        }
        return false;
    }

    public static string PythonCompatSha256(JsonNode? node)
    {
        var sb = new StringBuilder();
        WritePythonCompat(node, sortKeys: true, sb);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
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
                var entries = sortKeys ? obj.OrderBy(kv => kv.Key, StringComparer.Ordinal) : (IEnumerable<KeyValuePair<string, JsonNode?>>)obj;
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
            case JsonValueKind.Null: sb.Append("null"); return;
            case JsonValueKind.True: sb.Append("true"); return;
            case JsonValueKind.False: sb.Append("false"); return;
            case JsonValueKind.String: WritePythonString(val.GetValue<string>(), sb); return;
            case JsonValueKind.Number:
                if (val.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number)
                {
                    var raw = el.GetRawText();
                    if (raw.IndexOfAny(new[] { '.', 'e', 'E' }) >= 0)
                        sb.Append(FormatPyFloat(el.GetDouble()));
                    else
                        sb.Append(raw);
                    return;
                }
                if (val.TryGetValue<int>(out var i)) { sb.Append(i.ToString(CultureInfo.InvariantCulture)); return; }
                if (val.TryGetValue<long>(out var l)) { sb.Append(l.ToString(CultureInfo.InvariantCulture)); return; }
                if (TryGetDouble(val, out var d)) { sb.Append(FormatPyFloat(d)); return; }
                sb.Append(val.ToJsonString());
                return;
            default:
                sb.Append(val.ToJsonString());
                return;
        }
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
                    if (c < 0x20) sb.Append($"\\u{(int)c:x4}");
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }
}
