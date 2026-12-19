using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using CadMcp.Host.Core;

namespace CadMcp.Server.Transport;

/// <summary>
/// Persistent local NDJSON client for <c>CadMcp.RevitHost</c> reusing <see cref="Protocol"/> constants
/// and <see cref="ErrorCodes"/> from <c>CadMcp.Host.Core</c>. Preserves full STABILIZATION-01 S4 and
/// POST-STAB-FIX-01 REAUD-002 transport semantics: pre-flight 1 MiB UTF-8 encoding/size check,
/// correlated responses (including <c>session.open</c>), 16 MiB response cap, bounded deadlines,
/// explicit <c>not_sent</c>/<c>no_model_change</c>/<c>unknown</c> outcomes, no blind retry after write,
/// and immediate close of any desynchronized or failed pipe.
/// </summary>
public sealed class PipeHostClient : IHostTransport
{
    public const int DefaultGraceMs = 15_000;
    public const int DefaultSessionTimeoutMs = 15_000;
    public const int DefaultConnectWaitMs = 4_000;
    public const int ReadChunkBytes = 65_536;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    internal static readonly JsonSerializerOptions WireJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly int? _pid;
    private readonly string _clientName;
    private readonly Func<int?, string> _discover;
    private readonly Func<string, IPipeIo> _opener;
    private readonly int _graceMs;
    private readonly int _sessionTimeoutMs;
    private readonly int _maxResponseBytes;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private IPipeIo? _io;
    public JsonNode? Session { get; private set; }
    internal bool IsConnected => _io is not null;

    public PipeHostClient(
        int? pid = null,
        string clientName = "cadmcp-facade",
        Func<string, IPipeIo>? opener = null,
        Func<int?, string>? discover = null,
        int graceMs = DefaultGraceMs,
        int sessionTimeoutMs = DefaultSessionTimeoutMs,
        int maxResponseBytes = Protocol.MaxResponseBytes)
    {
        _pid = pid;
        _clientName = clientName;
        _discover = discover ?? WindowsPipeIo.Discover;
        _opener = opener ?? (name => WindowsPipeIo.Open(name, DefaultConnectWaitMs));
        _graceMs = graceMs;
        _sessionTimeoutMs = sessionTimeoutMs;
        _maxResponseBytes = maxResponseBytes;
    }

    public static byte[] EncodeRequest(JsonObject req)
    {
        var reqId = (string?)req["id"];
        var op = (string?)req["op"];
        try
        {
            ValidateEncodable(req);
            var json = req.ToJsonString(WireJsonOptions);
            var body = StrictUtf8.GetBytes(json);
            if (body.Length > Protocol.MaxLineBytes)
            {
                throw new TransportException(
                    "REQUEST_TOO_LARGE",
                    $"{op}: the request is {body.Length} bytes of UTF-8, the host reads at most {Protocol.MaxLineBytes}; " +
                    "nothing was sent and the connection is unchanged. Narrow the request.",
                    reqId,
                    TransportOutcomes.NotSent);
            }

            var line = new byte[body.Length + 1];
            Buffer.BlockCopy(body, 0, line, 0, body.Length);
            line[body.Length] = (byte)'\n';
            return line;
        }
        catch (TransportException)
        {
            throw;
        }
        catch (Exception ex) when (ex is ArgumentException or EncoderFallbackException or NotSupportedException or JsonException)
        {
            throw new TransportException(
                "REQUEST_NOT_ENCODABLE",
                $"{op}: the request cannot be encoded as UTF-8 JSON ({ex.GetType().Name}: {ex.Message}); nothing was sent.",
                reqId,
                TransportOutcomes.NotSent,
                ex);
        }
    }

    internal static JsonObject CheckResponse(string expectedRequestId, JsonNode? parsed)
    {
        if (parsed is not JsonObject resp || resp["ok"] is not JsonValue okVal ||
            (okVal.GetValueKind() != JsonValueKind.True && okVal.GetValueKind() != JsonValueKind.False))
        {
            throw new DesyncException("malformed response envelope");
        }

        var idNode = resp["id"];
        if (idNode is JsonValue idVal && idVal.GetValueKind() == JsonValueKind.String &&
            string.Equals(idVal.GetValue<string>(), expectedRequestId, StringComparison.Ordinal))
        {
            return resp;
        }

        var isNullId = idNode is null || (idNode is JsonValue nv && nv.GetValueKind() == JsonValueKind.Null);
        if (isNullId &&
            okVal.GetValueKind() == JsonValueKind.False &&
            resp["error"] is JsonObject errObj &&
            errObj["code"] is JsonValue codeVal &&
            codeVal.GetValueKind() == JsonValueKind.String &&
            string.Equals(codeVal.GetValue<string>(), ErrorCodes.BadRequest, StringComparison.Ordinal))
        {
            var msg = errObj["message"] is JsonValue msgVal && msgVal.GetValueKind() == JsonValueKind.String
                ? msgVal.GetValue<string>()
                : ErrorCodes.BadRequest;
            throw new RejectedException(msg);
        }

        var got = idNode is null ? "null" : idNode.ToJsonString(WireJsonOptions);
        throw new DesyncException($"response id {got} is not the id of the request sent ({expectedRequestId})");
    }

    public async Task<JsonObject> RequestAsync(
        string op,
        JsonObject args,
        string? idempotencyKey = null,
        string? expectedDocumentId = null,
        int? timeoutMs = null,
        CancellationToken cancellationToken = default)
    {
        var reqId = Guid.NewGuid().ToString("N");
        var req = new JsonObject
        {
            ["v"] = Protocol.Version,
            ["id"] = reqId,
            ["op"] = op,
            ["args"] = args.DeepClone(),
        };
        if (idempotencyKey is not null)
            req["idempotency_key"] = idempotencyKey;
        if (expectedDocumentId is not null)
            req["expected_document_id"] = expectedDocumentId;
        if (timeoutMs.HasValue)
            req["timeout_ms"] = timeoutMs.Value;

        var hostWaitMs = Math.Clamp(timeoutMs ?? Protocol.DefaultTimeoutMs, 1, Protocol.MaxTimeoutMs);
        var isWrite = idempotencyKey is not null;

        // Pre-flight validation and UTF-8 byte-size check before opening or touching the pipe (REAUD-002).
        var payload = EncodeRequest(req);

        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            throw new TransportException("REQUEST_CANCELLED", $"{op}: cancelled before sending; nothing was sent.", reqId, TransportOutcomes.NotSent, ex);
        }

        try
        {
            if (cancellationToken.IsCancellationRequested)
                throw new TransportException("REQUEST_CANCELLED", $"{op}: cancelled before sending; nothing was sent.", reqId, TransportOutcomes.NotSent);

            if (_io is null)
                await ConnectAsync(cancellationToken).ConfigureAwait(false);

            var totalWaitMs = (long)hostWaitMs + _graceMs;
            var deadlineTicks = Stopwatch.GetTimestamp() + MillisecondsToStopwatchTicks(totalWaitMs);

            try
            {
                return await RoundtripAsync(reqId, payload, deadlineTicks, cancellationToken).ConfigureAwait(false);
            }
            catch (PipeTimeoutException ex)
            {
                CloseUnlocked();
                throw BuildFailure("TRANSPORT_TIMEOUT", op, reqId, isWrite, $"no answer within {totalWaitMs} ms", ex);
            }
            catch (OperationCanceledException ex)
            {
                CloseUnlocked();
                throw BuildFailure("TRANSPORT_CANCELLED", op, reqId, isWrite, "caller cancelled request in flight", ex);
            }
            catch (TooLargeException ex)
            {
                CloseUnlocked();
                throw BuildFailure("RESPONSE_TOO_LARGE", op, reqId, isWrite, ex.Message, ex);
            }
            catch (RejectedException ex)
            {
                CloseUnlocked();
                throw new TransportException(
                    ErrorCodes.BadRequest,
                    $"The host rejected the {op} request line before any operation saw it ({ex.Message}); " +
                    "the connection was closed and nothing was resent. Nothing was executed.",
                    reqId,
                    TransportOutcomes.NoModelChange,
                    ex);
            }
            catch (DesyncException ex)
            {
                CloseUnlocked();
                throw BuildFailure("PROTOCOL_DESYNC", op, reqId, isWrite, ex.Message, ex);
            }
            catch (Exception ex) when (ex is IOException or LostException or JsonException or DecoderFallbackException or ObjectDisposedException)
            {
                CloseUnlocked();
                throw BuildFailure("TRANSPORT_LOST", op, reqId, isWrite, $"{ex.GetType().Name}: {ex.Message}", ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ConnectAsync(CancellationToken cancellationToken)
    {
        var name = _discover(_pid);
        _io = _opener(name);
        var rid = Guid.NewGuid().ToString("N");
        var req = new JsonObject
        {
            ["v"] = Protocol.Version,
            ["id"] = rid,
            ["op"] = "session.open",
            ["args"] = new JsonObject
            {
                ["client"] = _clientName,
                ["protocol"] = Protocol.Version,
            },
        };

        JsonObject resp;
        try
        {
            var payload = EncodeRequest(req);
            var deadlineTicks = Stopwatch.GetTimestamp() + MillisecondsToStopwatchTicks(_sessionTimeoutMs);
            resp = await RoundtripAsync(rid, payload, deadlineTicks, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            CloseUnlocked();
            throw new TransportException(
                "SESSION_FAILED",
                $"session.open on {name} failed: {ex.GetType().Name} {ex.Message}".Trim(),
                rid,
                TransportOutcomes.NotSent,
                ex);
        }

        if (resp["ok"]?.GetValue<bool>() != true)
        {
            CloseUnlocked();
            var errJson = resp["error"]?.ToJsonString(WireJsonOptions) ?? "null";
            throw new TransportException("SESSION_FAILED", errJson, rid, TransportOutcomes.NotSent);
        }

        // REVIEW-OBS-002: successful session.open must carry a JSON object result; fail closed otherwise.
        if (resp["result"] is not JsonObject sessionResult)
        {
            CloseUnlocked();
            throw new TransportException(
                "SESSION_FAILED",
                $"session.open on {name} returned missing or non-object result.",
                rid,
                TransportOutcomes.NotSent);
        }

        Session = sessionResult.DeepClone();
    }

    private async Task<JsonObject> RoundtripAsync(
        string expectedRequestId,
        byte[] payload,
        long deadlineTicks,
        CancellationToken cancellationToken)
    {
        var io = _io ?? throw new LostException("not connected");
        await io.WriteAsync(payload, Remaining(deadlineTicks), cancellationToken).ConfigureAwait(false);

        using var buf = new MemoryStream();
        var chunk = new byte[ReadChunkBytes];
        while (true)
        {
            var n = await io.ReadAsync(chunk, Remaining(deadlineTicks), cancellationToken).ConfigureAwait(false);
            if (n <= 0)
                throw new LostException("Host closed the connection.");

            var start = (int)buf.Length;
            buf.Write(chunk, 0, n);
            if (buf.Length > _maxResponseBytes)
                throw new TooLargeException($"response exceeds {_maxResponseBytes} bytes");

            var raw = buf.GetBuffer();
            var total = (int)buf.Length;
            var nl = Array.IndexOf(raw, (byte)'\n', start, total - start);
            if (nl >= 0)
            {
                if (nl != total - 1)
                    throw new LostException("data after the response line (stream out of step)");

                var text = StrictUtf8.GetString(raw, 0, nl);
                JsonNode? parsed;
                try
                {
                    parsed = JsonNode.Parse(text);
                }
                catch (JsonException)
                {
                    throw;
                }

                return CheckResponse(expectedRequestId, parsed);
            }
        }
    }

    private static TimeSpan Remaining(long deadlineTicks)
    {
        var delta = deadlineTicks - Stopwatch.GetTimestamp();
        if (delta <= 0)
            return TimeSpan.Zero;
        return TimeSpan.FromSeconds((double)delta / Stopwatch.Frequency);
    }

    private static long MillisecondsToStopwatchTicks(long ms) =>
        (long)(ms / 1000.0 * Stopwatch.Frequency);

    private static TransportException BuildFailure(string kind, string op, string requestId, bool isWrite, string why, Exception inner)
    {
        if (isWrite)
        {
            return new TransportException(
                kind + "_UNKNOWN_OUTCOME",
                $"{kind} after sending {op}; the outcome is UNKNOWN and the connection was closed. Query " +
                $"revit_operation_status with request_id {requestId} or the idempotency_key before anything else; " +
                $"nothing was resent. ({why})",
                requestId,
                TransportOutcomes.Unknown,
                inner);
        }

        return new TransportException(
            kind,
            $"{kind} on {op} ({why}); the connection was closed and nothing was resent. A request without an " +
            "idempotency key does not change the model.",
            requestId,
            TransportOutcomes.NoModelChange,
            inner);
    }

    private static void ValidateEncodable(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return;
            case JsonObject obj:
                foreach (var (k, v) in obj)
                {
                    ValidateNoLoneSurrogates(k);
                    ValidateEncodable(v);
                }
                return;
            case JsonArray arr:
                foreach (var item in arr)
                    ValidateEncodable(item);
                return;
            case JsonValue val:
                var kind = val.GetValueKind();
                if (kind == JsonValueKind.String)
                {
                    ValidateNoLoneSurrogates(val.GetValue<string>());
                }
                else if (kind == JsonValueKind.Number)
                {
                    if (val.TryGetValue<double>(out var d) && !double.IsFinite(d))
                        throw new ArgumentException("Non-finite floating-point number (NaN/Infinity) is not valid JSON.");
                    if (val.TryGetValue<float>(out var f) && !float.IsFinite(f))
                        throw new ArgumentException("Non-finite floating-point number (NaN/Infinity) is not valid JSON.");
                }
                return;
        }
    }

    private static void ValidateNoLoneSurrogates(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]))
            {
                if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1]))
                    throw new EncoderFallbackException($"Unpaired high surrogate at index {i}.");
                i++;
            }
            else if (char.IsLowSurrogate(s[i]))
            {
                throw new EncoderFallbackException($"Unpaired low surrogate at index {i}.");
            }
        }
    }

    public void Close()
    {
        _gate.Wait();
        try
        {
            CloseUnlocked();
        }
        finally
        {
            _gate.Release();
        }
    }

    private void CloseUnlocked()
    {
        var io = Interlocked.Exchange(ref _io, null);
        Session = null;
        if (io is not null)
        {
            try { io.Close(); }
            catch (IOException) { }
            try { io.Dispose(); }
            catch (IOException) { }
        }
    }

    public void Dispose()
    {
        CloseUnlocked();
        _gate.Dispose();
    }

    private sealed class LostException(string message) : Exception(message);
    private sealed class TooLargeException(string message) : Exception(message);
    private sealed class DesyncException(string message) : Exception(message);
    private sealed class RejectedException(string message) : Exception(message);
}
