using System.Text;
using System.Text.Json.Nodes;

namespace CadMcp.Host.Core;

/// <summary>
/// Line framing of the pipe protocol with limits in UTF-8 BYTES (STABILIZATION-01 S4, AUD-025): a request line is read
/// up to <see cref="Protocol.MaxLineBytes"/> bytes (before S4 the limit counted chars, so Cyrillic text could reach
/// twice the limit), and a response line never exceeds <see cref="Protocol.MaxResponseBytes"/> including its newline.
/// </summary>
public static class PipeFraming
{
    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>One line without its terminator ('\r' bytes are skipped, as before); null at the end of the stream with
    /// nothing read. <paramref name="overflow"/>: the line is longer than <paramref name="maxBytes"/> bytes (the rest
    /// is left unread; the caller answers and closes the connection). Read through a buffered stream.</summary>
    public static string? ReadLine(Stream s, int maxBytes, out bool overflow)
    {
        overflow = false;
        var buf = new MemoryStream();
        while (true)
        {
            var b = s.ReadByte();
            if (b < 0) return buf.Length == 0 ? null : Decode(buf);
            if (b == '\n') return Decode(buf);
            if (b == '\r') continue;          // 0x0D never occurs inside a multi-byte UTF-8 sequence
            if (buf.Length >= maxBytes) { overflow = true; return Decode(buf); }
            buf.WriteByte((byte)b);
        }
    }

    private static string Decode(MemoryStream m) => Utf8.GetString(m.GetBuffer(), 0, (int)m.Length);

    /// <summary>
    /// The response as one JSON line of at most <paramref name="maxBytes"/> bytes with its newline. A response over the
    /// limit keeps its outcome — <c>ok</c>, <c>error</c> and the receipt's status are never changed by the transport —
    /// and loses its payload: <c>result</c> and <c>receipt.result</c> keep their top-level scalar fields and say what was
    /// omitted (<c>result_omitted</c>: reason, sizes, every omitted field with its JSON type and element count).
    /// <paramref name="originalBytes"/> is the size of the full response; <paramref name="omitted"/> tells whether
    /// anything was dropped.
    /// </summary>
    public static string BoundResponse(JsonObject resp, int maxBytes, out long originalBytes, out bool omitted)
    {
        var text = resp.ToJsonString();
        originalBytes = Utf8.GetByteCount(text);
        omitted = false;
        if (originalBytes + 1 <= maxBytes) return text;
        omitted = true;
        var marker = new JsonObject
        {
            ["reason"] = "RESPONSE_TOO_LARGE", ["response_bytes"] = originalBytes, ["limit_bytes"] = maxBytes,
            ["note"] = "the transport limit was exceeded: the outcome (ok, error, receipt status) is complete, the payload "
                       + "is not; narrow the request. For a write, op.status reports the outcome the same way.",
        };
        var b = (JsonObject)resp.DeepClone();
        if (b.ContainsKey("result")) b["result"] = Shallow(b["result"], marker);
        if (b["receipt"] is JsonObject rc && rc.ContainsKey("result")) rc["result"] = Shallow(rc["result"], marker);
        text = b.ToJsonString();
        if (Utf8.GetByteCount(text) + 1 <= maxBytes) return text;
        // last resort (huge scalars or receipt): the envelope, the error and the receipt's scalars only
        var minimal = new JsonObject
        {
            ["v"] = b["v"]?.DeepClone(), ["id"] = b["id"]?.DeepClone(), ["ok"] = b["ok"]?.DeepClone(),
            ["result"] = new JsonObject { ["result_omitted"] = marker.DeepClone() },
            ["error"] = b["error"] is JsonObject err && Utf8.GetByteCount(err.ToJsonString()) < maxBytes / 4 ? err.DeepClone() : null,
            ["receipt"] = b["receipt"] is JsonObject r ? Scalars(r) : null,
        };
        return minimal.ToJsonString();
    }

    private static JsonNode Shallow(JsonNode? r, JsonObject marker)
    {
        var m = (JsonObject)marker.DeepClone();
        var fields = new JsonObject();
        JsonObject res;
        switch (r)
        {
            case JsonObject o:
                res = new JsonObject();
                foreach (var (k, v) in o)
                {
                    if (v is JsonObject vo) fields[k] = new JsonObject { ["type"] = "object", ["count"] = vo.Count };
                    else if (v is JsonArray va) fields[k] = new JsonObject { ["type"] = "array", ["count"] = va.Count };
                    else res[k] = v?.DeepClone();
                }
                break;
            case JsonArray a:
                res = new JsonObject();
                fields["(result)"] = new JsonObject { ["type"] = "array", ["count"] = a.Count };
                break;
            default:
                res = new JsonObject();
                fields["(result)"] = new JsonObject { ["type"] = "scalar" };
                break;
        }
        m["omitted_fields"] = fields;
        res["result_omitted"] = m;
        return res;
    }

    private static JsonObject Scalars(JsonObject o)
    {
        var res = new JsonObject();
        foreach (var (k, v) in o)
            if (v is JsonValue jv && Utf8.GetByteCount(jv.ToJsonString()) < 1024) res[k] = jv.DeepClone();
        return res;
    }
}
