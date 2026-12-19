using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CadMcp.Host.Core;

/// <summary>
/// Canonical JSON for intent hashing: object keys sorted ordinally, no whitespace,
/// integral numbers written without fraction, other numbers in round-trip form.
/// The hash binds an idempotency key to the exact operation, arguments and target.
/// </summary>
public static class CanonicalJson
{
    public static string Serialize(JsonNode? node)
    {
        var sb = new StringBuilder();
        Write(node, sb);
        return sb.ToString();
    }

    public static string IntentHash(string op, JsonNode? args, string targetFingerprint)
    {
        var envelope = new JsonObject
        {
            ["op"] = op,
            ["args"] = args?.DeepClone(),
            ["target"] = targetFingerprint,
        };
        var bytes = Encoding.UTF8.GetBytes(Serialize(envelope));
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static void Write(JsonNode? node, StringBuilder sb)
    {
        switch (node)
        {
            case null:
                sb.Append("null");
                return;
            case JsonObject obj:
                sb.Append('{');
                var first = true;
                foreach (var kv in obj.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append(JsonSerializer.Serialize(kv.Key));
                    sb.Append(':');
                    Write(kv.Value, sb);
                }
                sb.Append('}');
                return;
            case JsonArray arr:
                sb.Append('[');
                for (var i = 0; i < arr.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    Write(arr[i], sb);
                }
                sb.Append(']');
                return;
            case JsonValue val:
                WriteValue(val, sb);
                return;
        }
    }

    private static void WriteValue(JsonValue val, StringBuilder sb)
    {
        switch (val.GetValueKind())
        {
            case JsonValueKind.Number:
                var d = val.GetValue<double>();
                if (Math.Abs(d) < 9e15 && d == Math.Floor(d))
                    sb.Append(((long)d).ToString(CultureInfo.InvariantCulture));
                else
                    sb.Append(d.ToString("R", CultureInfo.InvariantCulture));
                return;
            case JsonValueKind.String:
                sb.Append(JsonSerializer.Serialize(val.GetValue<string>()));
                return;
            case JsonValueKind.True:
                sb.Append("true");
                return;
            case JsonValueKind.False:
                sb.Append("false");
                return;
            default:
                sb.Append("null");
                return;
        }
    }
}
