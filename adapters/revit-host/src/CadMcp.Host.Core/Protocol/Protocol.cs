using System.Text.Json.Nodes;

namespace CadMcp.Host.Core;

/// <summary>
/// Host wire protocol v1: NDJSON over a per-user local named pipe "cadmcp-revit-&lt;pid&gt;".
/// Request:  {"v":1,"id":"..","op":"..","args":{..},"idempotency_key":"..","expected_document_id":"..","timeout_ms":60000}
/// Response: {"v":1,"id":"..","ok":true,"result":{..},"receipt":{..}} | {"v":1,"id":"..","ok":false,"error":{..},"receipt":{..}}
/// The first request on a connection must be "session.open".
/// </summary>
public static class Protocol
{
    public const int Version = 1;
    public const string PipePrefix = "cadmcp-revit-";
    /// <summary>Longest request line in UTF-8 bytes (S4: counted in bytes, not chars).</summary>
    public const int MaxLineBytes = 1 << 20;
    /// <summary>Longest response line in UTF-8 bytes including the newline (S4, AUD-025): PipeFraming.BoundResponse; the
    /// Python client reads at most this much.</summary>
    public const int MaxResponseBytes = 16 << 20;
    public const int DefaultTimeoutMs = 60_000;
    public const int MaxTimeoutMs = 900_000;

    public static JsonObject Ok(string? id, JsonNode? result, JsonObject? receipt = null) => new()
    {
        ["v"] = Version, ["id"] = id, ["ok"] = true, ["result"] = result, ["receipt"] = receipt,
    };

    public static JsonObject Fail(string? id, HostError err, JsonObject? receipt = null) => new()
    {
        ["v"] = Version, ["id"] = id, ["ok"] = false, ["error"] = err.ToJson(), ["receipt"] = receipt,
    };
}
