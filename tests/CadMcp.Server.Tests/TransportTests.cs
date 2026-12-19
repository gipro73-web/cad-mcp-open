using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CadMcp.Host.Core;
using CadMcp.Server.Transport;
using Xunit;

namespace CadMcp.Server.Tests;

public sealed class TransportTests
{
    private const string Echo = "echo0000000000000000000000000000";
    private static readonly UTF8Encoding Utf8 = new(false);

    private static byte[] OkBytes(string rid = Echo, JsonNode? result = null)
    {
        var obj = new JsonObject
        {
            ["v"] = 1,
            ["id"] = rid,
            ["ok"] = true,
            ["result"] = result?.DeepClone() ?? new JsonObject(),
        };
        return Utf8.GetBytes(obj.ToJsonString(PipeHostClient.WireJsonOptions) + "\n");
    }

    private static byte[] RespBytes(string? rid, JsonNode? okVal, JsonObject? error = null, JsonNode? result = null)
    {
        var obj = new JsonObject
        {
            ["v"] = 1,
            ["id"] = rid is null ? null : JsonValue.Create(rid),
            ["ok"] = okVal?.DeepClone(),
        };
        if (error is not null) obj["error"] = error.DeepClone();
        if (result is not null) obj["result"] = result.DeepClone();
        return Utf8.GetBytes(obj.ToJsonString(PipeHostClient.WireJsonOptions) + "\n");
    }

    private static byte[] BadRequestNullIdBytes() =>
        RespBytes(null, JsonValue.Create(false), new JsonObject
        {
            ["code"] = "BAD_REQUEST",
            ["message"] = "Request exceeds 1048576 bytes (UTF-8); the connection is closed.",
        });

    private abstract record ScriptStep;
    private sealed record BytesStep(byte[] Data) : ScriptStep;
    private sealed record ChunksStep(IReadOnlyList<byte[]> Chunks) : ScriptStep;
    private sealed record HangStep : ScriptStep;
    private sealed record CloseStep : ScriptStep;
    private sealed record WaitCancelStep(TaskCompletionSource<bool> Entered) : ScriptStep;

    private sealed class ScriptedPipe(IEnumerable<ScriptStep> script) : IPipeIo
    {
        private readonly Queue<ScriptStep> _script = new(script);
        private readonly Queue<object> _pending = new();

        public List<JsonObject> Written { get; } = [];
        public List<int> Sizes { get; } = [];
        public List<TimeSpan> ReadTimeouts { get; } = [];
        public bool Closed { get; private set; }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Assert.False(Closed);
            cancellationToken.ThrowIfCancellationRequested();
            var text = Utf8.GetString(data.Span);
            var req = (JsonObject)JsonNode.Parse(text)!;
            Written.Add(req);
            Sizes.Add(data.Length);

            var step = _script.Dequeue();
            var reqId = (string)req["id"]!;
            switch (step)
            {
                case BytesStep b:
                    _pending.Enqueue(ReplaceEcho(b.Data, reqId));
                    break;
                case ChunksStep c:
                    foreach (var chunk in c.Chunks)
                        _pending.Enqueue(ReplaceEcho(chunk, reqId));
                    break;
                default:
                    _pending.Enqueue(step);
                    break;
            }
            return ValueTask.CompletedTask;
        }

        public async ValueTask<int> ReadAsync(Memory<byte> buffer, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Assert.False(Closed);
            ReadTimeouts.Add(timeout);
            Assert.True(_pending.Count > 0, "read without an answer");

            var item = _pending.Peek();
            if (item is HangStep)
                throw new PipeTimeoutException();
            if (item is WaitCancelStep wc)
            {
                wc.Entered.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                return 0;
            }
            if (item is CloseStep)
            {
                _pending.Dequeue();
                return 0;
            }

            var bytes = (byte[])item;
            var take = Math.Min(buffer.Length, bytes.Length);
            bytes.AsMemory(0, take).CopyTo(buffer);
            _pending.Dequeue();
            if (take < bytes.Length)
            {
                // Push remaining bytes to front of queue
                var rest = bytes[take..];
                var items = _pending.ToArray();
                _pending.Clear();
                _pending.Enqueue(rest);
                foreach (var it in items) _pending.Enqueue(it);
            }
            return take;
        }

        private static byte[] ReplaceEcho(byte[] src, string reqId)
        {
            var s = Utf8.GetString(src);
            if (!s.Contains(Echo, StringComparison.Ordinal)) return src;
            return Utf8.GetBytes(s.Replace(Echo, reqId, StringComparison.Ordinal));
        }

        public void Close() => Closed = true;
        public void Dispose() => Close();
    }

    private sealed class PipeHarness
    {
        public List<ScriptedPipe> Made { get; } = [];
        public Queue<ScriptStep[]> Scripts { get; } = new();

        public PipeHostClient CreateClient(int graceMs = PipeHostClient.DefaultGraceMs,
            int sessionTimeoutMs = PipeHostClient.DefaultSessionTimeoutMs,
            int maxResponseBytes = Protocol.MaxResponseBytes) =>
            new(
                discover: _ => "cadmcp-revit-test",
                opener: _ =>
                {
                    var p = new ScriptedPipe(Scripts.Dequeue());
                    Made.Add(p);
                    return p;
                },
                graceMs: graceMs,
                sessionTimeoutMs: sessionTimeoutMs,
                maxResponseBytes: maxResponseBytes);
    }

    private static JsonObject SizedArgs(int targetBytes, string? key = null, string fill = "б", int? timeoutMs = null)
    {
        int Measure(string s)
        {
            var req = new JsonObject
            {
                ["v"] = Protocol.Version,
                ["id"] = new string('i', 32),
                ["op"] = "doc.inventory",
                ["args"] = new JsonObject { ["blob"] = s },
            };
            if (key is not null) req["idempotency_key"] = key;
            if (timeoutMs.HasValue) req["timeout_ms"] = timeoutMs.Value;
            return Utf8.GetByteCount(req.ToJsonString(PipeHostClient.WireJsonOptions));
        }

        var fillBytes = Utf8.GetByteCount(fill);
        var count = (targetBytes - Measure("")) / fillBytes;
        var sb = new StringBuilder(count * fill.Length + 16);
        for (var i = 0; i < count; i++) sb.Append(fill);
        var rem = targetBytes - Measure(sb.ToString());
        if (rem > 0) sb.Append('x', rem);
        var result = sb.ToString();
        Assert.Equal(targetBytes, Measure(result));
        return new JsonObject { ["blob"] = result };
    }

    [Fact]
    public async Task RoundtripInChunksAndDeadlineIsHostWaitPlusGrace()
    {
        var h = new PipeHarness();
        var full = OkBytes(Echo, new JsonObject { ["a"] = new string('б', 100) });
        h.Scripts.Enqueue([
            new BytesStep(OkBytes(Echo, new JsonObject { ["session_id"] = "1" })),
            new ChunksStep([full[..7], full[7..]]),
        ]);

        using var c = h.CreateClient(graceMs: 2000);
        var r = await c.RequestAsync("host.status", new JsonObject(), timeoutMs: 5000);
        Assert.Equal(new string('б', 100), (string?)r["result"]!["a"]);
        Assert.Equal("1", (string?)c.Session!["session_id"]);

        var lastTimeout = h.Made[0].ReadTimeouts[^1].TotalSeconds;
        Assert.InRange(lastTimeout, 6.5, 7.5);
    }

    [Fact]
    public async Task DefaultAndClampedHostWait()
    {
        var h = new PipeHarness();
        h.Scripts.Enqueue([new BytesStep(OkBytes()), new BytesStep(OkBytes()), new BytesStep(OkBytes())]);
        using var c = h.CreateClient(graceMs: 0);

        await c.RequestAsync("host.status", new JsonObject());
        Assert.InRange(h.Made[0].ReadTimeouts[^1].TotalSeconds, 59, 61);

        await c.RequestAsync("host.status", new JsonObject(), timeoutMs: 1_000_000_000);
        Assert.InRange(h.Made[0].ReadTimeouts[^1].TotalSeconds, 899, 901);
    }

    [Fact]
    public async Task FailedSessionOpenClosesHandleAndNeverSendsRequest()
    {
        var h = new PipeHarness();
        h.Scripts.Enqueue([new BytesStep(RespBytes(Echo, JsonValue.Create(false), new JsonObject { ["code"] = "PROTOCOL_MISMATCH" }))]);
        h.Scripts.Enqueue([new CloseStep()]);
        h.Scripts.Enqueue([new HangStep()]);
        h.Scripts.Enqueue([new BytesStep(OkBytes()), new BytesStep(OkBytes())]);

        using var c = h.CreateClient();
        for (var i = 0; i < 3; i++)
        {
            var ex = await Assert.ThrowsAsync<TransportException>(() => c.RequestAsync("host.status", new JsonObject()));
            Assert.Equal("SESSION_FAILED", ex.Code);
            Assert.Equal(TransportOutcomes.NotSent, ex.Outcome);
            Assert.True(h.Made[^1].Closed);
            Assert.False(c.IsConnected);
            Assert.Null(c.Session);
            Assert.Equal(["session.open"], h.Made[^1].Written.Select(w => (string)w["op"]!).ToArray());
        }

        var ok = await c.RequestAsync("host.status", new JsonObject());
        Assert.True(ok["ok"]!.GetValue<bool>());
        Assert.Equal(4, h.Made.Count);
    }

    [Theory]
    [InlineData("hang", "TRANSPORT_TIMEOUT")]
    [InlineData("close", "TRANSPORT_LOST")]
    public async Task WriteFailureIsUnknownOutcomeClosedAndNeverResent(string mode, string kind)
    {
        var h = new PipeHarness();
        ScriptStep failStep = mode == "hang" ? new HangStep() : new CloseStep();
        h.Scripts.Enqueue([new BytesStep(OkBytes()), failStep]);
        h.Scripts.Enqueue([new BytesStep(OkBytes()), new BytesStep(OkBytes(Echo, new JsonObject { ["request_id"] = "?", ["status"] = "committed" }))]);

        using var c = h.CreateClient();
        var ex = await Assert.ThrowsAsync<TransportException>(() =>
            c.RequestAsync("model.create_level", new JsonObject { ["name"] = "L" },
                idempotencyKey: "k1", expectedDocumentId: "d", timeoutMs: 1000));

        Assert.Equal(kind + "_UNKNOWN_OUTCOME", ex.Code);
        Assert.Equal(TransportOutcomes.Unknown, ex.Outcome);
        Assert.Contains("revit_operation_status", ex.Message);
        Assert.False(string.IsNullOrEmpty(ex.RequestId));
        Assert.True(h.Made[0].Closed);
        Assert.False(c.IsConnected);

        var writes = h.Made[0].Written.Where(w => (string)w["op"]! == "model.create_level").ToList();
        Assert.Single(writes);
        Assert.Equal(ex.RequestId, (string)writes[0]["id"]!);

        await c.RequestAsync("op.status", new JsonObject { ["request_id"] = ex.RequestId });
        Assert.Equal(2, h.Made.Count);
        Assert.Equal(["session.open", "op.status"], h.Made[1].Written.Select(w => (string)w["op"]!).ToArray());
    }

    [Theory]
    [InlineData("hang", "TRANSPORT_TIMEOUT")]
    [InlineData("close", "TRANSPORT_LOST")]
    public async Task ReadFailureIsNoModelChange(string mode, string kind)
    {
        var h = new PipeHarness();
        ScriptStep failStep = mode == "hang" ? new HangStep() : new CloseStep();
        h.Scripts.Enqueue([new BytesStep(OkBytes()), failStep]);

        using var c = h.CreateClient();
        var ex = await Assert.ThrowsAsync<TransportException>(() => c.RequestAsync("doc.list", new JsonObject()));
        Assert.Equal(kind, ex.Code);
        Assert.Equal(TransportOutcomes.NoModelChange, ex.Outcome);
        Assert.True(h.Made[0].Closed);
    }

    [Theory]
    [InlineData(null, "RESPONSE_TOO_LARGE")]
    [InlineData("k", "RESPONSE_TOO_LARGE_UNKNOWN_OUTCOME")]
    public async Task ResponseSizeIsBounded(string? key, string expectedCode)
    {
        var h = new PipeHarness();
        var big = Utf8.GetBytes("{\"v\":1,\"ok\":true,\"result\":\"" + new string('x', 5000));
        var chunks = Enumerable.Range(0, (big.Length + 99) / 100)
            .Select(i => big[(i * 100)..Math.Min(big.Length, (i + 1) * 100)])
            .ToArray();
        h.Scripts.Enqueue([new BytesStep(OkBytes()), new ChunksStep(chunks)]);

        using var c = h.CreateClient(maxResponseBytes: 1000);
        var ex = await Assert.ThrowsAsync<TransportException>(() =>
            c.RequestAsync("doc.inventory", new JsonObject(), idempotencyKey: key));
        Assert.Equal(expectedCode, ex.Code);
        Assert.True(h.Made[0].Closed);
        Assert.True(h.Made[0].ReadTimeouts.Count <= 1 + 1000 / 100 + 1);
    }

    [Fact]
    public async Task ResponseExactlyAtLimitIsAccepted()
    {
        var h = new PipeHarness();
        var emptyLine = OkBytes(Echo, new JsonObject { ["s"] = "" });
        var pad = 300 - emptyLine.Length;
        var exact = OkBytes(Echo, new JsonObject { ["s"] = new string('y', pad) });
        Assert.Equal(300, exact.Length);
        h.Scripts.Enqueue([new BytesStep(OkBytes()), new BytesStep(exact)]);

        using var c = h.CreateClient(maxResponseBytes: 300);
        var r = await c.RequestAsync("host.status", new JsonObject());
        Assert.Equal(new string('y', pad), (string?)r["result"]!["s"]);
    }

    [Fact]
    public async Task BytesAfterLineCloseConnection()
    {
        var h = new PipeHarness();
        var combined = OkBytes().Concat(Utf8.GetBytes("{\"v\":1}")).ToArray();
        h.Scripts.Enqueue([new BytesStep(OkBytes()), new BytesStep(combined)]);

        using var c = h.CreateClient();
        var ex = await Assert.ThrowsAsync<TransportException>(() =>
            c.RequestAsync("model.x", new JsonObject(), idempotencyKey: "k"));
        Assert.Equal("TRANSPORT_LOST_UNKNOWN_OUTCOME", ex.Code);
        Assert.True(h.Made[0].Closed);
    }

    [Fact]
    public async Task InvalidJsonAnswerIsLostTransport()
    {
        var h = new PipeHarness();
        h.Scripts.Enqueue([new BytesStep(OkBytes()), new BytesStep(Utf8.GetBytes("not json\n"))]);

        using var c = h.CreateClient();
        var ex = await Assert.ThrowsAsync<TransportException>(() => c.RequestAsync("doc.list", new JsonObject()));
        Assert.Equal("TRANSPORT_LOST", ex.Code);
        Assert.True(h.Made[0].Closed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("k-write")]
    public async Task RequestAtHostLimitIsSentAndOneByteMoreIsRefusedNotSent(string? key)
    {
        var h = new PipeHarness();
        h.Scripts.Enqueue([new BytesStep(OkBytes()), new BytesStep(OkBytes()), new BytesStep(OkBytes())]);
        using var c = h.CreateClient();

        var ok = await c.RequestAsync("doc.inventory", SizedArgs(Protocol.MaxLineBytes, key), idempotencyKey: key);
        Assert.True(ok["ok"]!.GetValue<bool>());
        Assert.Equal(Protocol.MaxLineBytes + 1, h.Made[0].Sizes[^1]);

        var ex = await Assert.ThrowsAsync<TransportException>(() =>
            c.RequestAsync("doc.inventory", SizedArgs(Protocol.MaxLineBytes + 1, key), idempotencyKey: key));
        Assert.Equal("REQUEST_TOO_LARGE", ex.Code);
        Assert.Equal(TransportOutcomes.NotSent, ex.Outcome);
        Assert.Equal(2, h.Made[0].Written.Count);
        Assert.False(h.Made[0].Closed);
        Assert.True(c.IsConnected);

        var next = await c.RequestAsync("model.create_level", new JsonObject { ["name"] = "L" }, idempotencyKey: "k2");
        Assert.True(next["ok"]!.GetValue<bool>());
        Assert.Single(h.Made);
        Assert.Equal(["session.open", "doc.inventory", "model.create_level"], h.Made[0].Written.Select(w => (string)w["op"]!).ToArray());
    }

    [Fact]
    public async Task OversizeBeforeConnectOpensNothing()
    {
        var h = new PipeHarness();
        using var c = h.CreateClient();
        var ex = await Assert.ThrowsAsync<TransportException>(() =>
            c.RequestAsync("doc.inventory", new JsonObject { ["blob"] = new string('ж', Protocol.MaxLineBytes / 2 + 1) }));
        Assert.Equal("REQUEST_TOO_LARGE", ex.Code);
        Assert.Equal(TransportOutcomes.NotSent, ex.Outcome);
        Assert.Empty(h.Made);
    }

    [Fact]
    public async Task UnencodableRequestLoneSurrogateOrNaNIsNotSent()
    {
        var h = new PipeHarness();
        h.Scripts.Enqueue([new BytesStep(OkBytes()), new BytesStep(OkBytes())]);
        using var c = h.CreateClient();
        await c.RequestAsync("host.status", new JsonObject());

        var exSurrogate = await Assert.ThrowsAsync<TransportException>(() =>
            c.RequestAsync("model.x", new JsonObject { ["s"] = "\uD800" }, idempotencyKey: "k"));
        Assert.Equal("REQUEST_NOT_ENCODABLE", exSurrogate.Code);
        Assert.Equal(TransportOutcomes.NotSent, exSurrogate.Outcome);

        var exNan = await Assert.ThrowsAsync<TransportException>(() =>
            c.RequestAsync("model.x", new JsonObject { ["x"] = double.NaN }, idempotencyKey: "k"));
        Assert.Equal("REQUEST_NOT_ENCODABLE", exNan.Code);
        Assert.Equal(TransportOutcomes.NotSent, exNan.Outcome);

        Assert.Equal(["session.open", "host.status"], h.Made[0].Written.Select(w => (string)w["op"]!).ToArray());
        Assert.False(h.Made[0].Closed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("k1")]
    public async Task HostLineRejectionClosesAndNextWriteReconnects(string? key)
    {
        var h = new PipeHarness();
        h.Scripts.Enqueue([new BytesStep(OkBytes()), new BytesStep(BadRequestNullIdBytes())]);
        h.Scripts.Enqueue([new BytesStep(OkBytes()), new BytesStep(OkBytes(Echo, new JsonObject { ["created"] = 1 }))]);

        using var c = h.CreateClient();
        var ex = await Assert.ThrowsAsync<TransportException>(() =>
            c.RequestAsync("doc.list", new JsonObject(), idempotencyKey: key));
        Assert.Equal("BAD_REQUEST", ex.Code);
        Assert.Equal(TransportOutcomes.NoModelChange, ex.Outcome);
        Assert.Contains("1048576", ex.Message);
        Assert.True(h.Made[0].Closed);
        Assert.False(c.IsConnected);

        var r = await c.RequestAsync("model.create_level", new JsonObject { ["name"] = "L" }, idempotencyKey: "k2");
        Assert.Equal(1, r["result"]!["created"]!.GetValue<int>());
        Assert.Equal(2, h.Made.Count);
        Assert.Equal(["session.open", "model.create_level"], h.Made[1].Written.Select(w => (string)w["op"]!).ToArray());
    }

    public static IEnumerable<object?[]> DesyncCases()
    {
        byte[][] answers =
        [
            RespBytes("another-request-id", JsonValue.Create(true), result: new JsonObject { ["created"] = 99 }),
            RespBytes("another-request-id", JsonValue.Create(false), error: new JsonObject { ["code"] = "WRITE_NOT_APPROVED" }),
            RespBytes(null, JsonValue.Create(true), result: new JsonObject { ["created"] = 99 }),
            RespBytes(null, JsonValue.Create(false), error: new JsonObject { ["code"] = "MANUAL_EDIT_DETECTED" }),
            Utf8.GetBytes("[1, 2]\n"),
            Utf8.GetBytes("{\"v\": 1}\n"),
            RespBytes(Echo, JsonValue.Create("yes")),
        ];
        foreach (var ans in answers)
        {
            yield return [ans, "k", "PROTOCOL_DESYNC_UNKNOWN_OUTCOME", TransportOutcomes.Unknown];
            yield return [ans, null, "PROTOCOL_DESYNC", TransportOutcomes.NoModelChange];
        }
    }

    [Theory]
    [MemberData(nameof(DesyncCases))]
    public async Task UncorrelatedOrMalformedAnswerIsNeverTakenAsResult(byte[] answer, string? key, string code, string outcome)
    {
        var h = new PipeHarness();
        h.Scripts.Enqueue([new BytesStep(OkBytes()), new BytesStep(answer)]);
        h.Scripts.Enqueue([new BytesStep(OkBytes()), new BytesStep(OkBytes(Echo, new JsonObject { ["request_id"] = "?", ["status"] = "committed" }))]);

        using var c = h.CreateClient();
        var ex = await Assert.ThrowsAsync<TransportException>(() =>
            c.RequestAsync("model.create_level", new JsonObject { ["name"] = "L" }, idempotencyKey: key));
        Assert.Equal(code, ex.Code);
        Assert.Equal(outcome, ex.Outcome);
        Assert.True(h.Made[0].Closed);
        Assert.False(c.IsConnected);
        Assert.Equal(1, h.Made[0].Written.Count(w => (string)w["op"]! == "model.create_level"));

        await c.RequestAsync("op.status", new JsonObject { ["request_id"] = ex.RequestId });
        Assert.Equal(2, h.Made.Count);
    }

    [Fact]
    public async Task SessionOpenAnswerMustBeCorrelated()
    {
        byte[][] badAnswers =
        [
            RespBytes("other", JsonValue.Create(true), result: new JsonObject { ["session_id"] = "s" }),
            BadRequestNullIdBytes(),
            Utf8.GetBytes("[]\n"),
        ];
        foreach (var ans in badAnswers)
        {
            var h = new PipeHarness();
            h.Scripts.Enqueue([new BytesStep(ans)]);
            using var c = h.CreateClient();
            var ex = await Assert.ThrowsAsync<TransportException>(() =>
                c.RequestAsync("model.create_level", new JsonObject(), idempotencyKey: "k"));
            Assert.Equal("SESSION_FAILED", ex.Code);
            Assert.Equal(TransportOutcomes.NotSent, ex.Outcome);
            Assert.True(h.Made[0].Closed);
            Assert.Null(c.Session);
            Assert.Equal(["session.open"], h.Made[0].Written.Select(w => (string)w["op"]!).ToArray());
        }
    }

    [Fact]
    public async Task ConcurrencySerializesCallsAndCancellationInFlightClosesWriteAsUnknown()
    {
        var h = new PipeHarness();
        h.Scripts.Enqueue([
            new BytesStep(OkBytes()),
            new BytesStep(OkBytes(Echo, new JsonObject { ["n"] = 1 })),
            new BytesStep(OkBytes(Echo, new JsonObject { ["n"] = 2 })),
            new BytesStep(OkBytes(Echo, new JsonObject { ["n"] = 3 })),
        ]);
        using var c = h.CreateClient();
        var tasks = Enumerable.Range(1, 3).Select(_ => c.RequestAsync("host.status", new JsonObject())).ToArray();
        var results = await Task.WhenAll(tasks);
        Assert.Equal([1, 2, 3], results.Select(r => r["result"]!["n"]!.GetValue<int>()).Order().ToArray());
        Assert.Single(h.Made);

        // Pre-cancelled token never opens or sends
        using var preCts = new CancellationTokenSource();
        preCts.Cancel();
        var exPre = await Assert.ThrowsAsync<TransportException>(() =>
            c.RequestAsync("model.create_level", new JsonObject { ["name"] = "L" }, idempotencyKey: "k", cancellationToken: preCts.Token));
        Assert.Equal("REQUEST_CANCELLED", exPre.Code);
        Assert.Equal(TransportOutcomes.NotSent, exPre.Outcome);
        Assert.False(h.Made[0].Closed);

        // In-flight cancellation on write closes pipe and marks outcome unknown
        var h2 = new PipeHarness();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        h2.Scripts.Enqueue([new BytesStep(OkBytes()), new WaitCancelStep(entered)]);
        using var c2 = h2.CreateClient();
        using var flightCts = new CancellationTokenSource();
        var callTask = c2.RequestAsync("model.create_level", new JsonObject { ["name"] = "L" },
            idempotencyKey: "k-cancel", cancellationToken: flightCts.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        flightCts.Cancel();
        var exFlight = await Assert.ThrowsAsync<TransportException>(() => callTask);
        Assert.Equal("TRANSPORT_CANCELLED_UNKNOWN_OUTCOME", exFlight.Code);
        Assert.Equal(TransportOutcomes.Unknown, exFlight.Outcome);
        Assert.True(h2.Made[0].Closed);
    }

    [Fact]
    public void OffWindowsDiscoveryFailsClosed()
    {
        if (OperatingSystem.IsWindows()) return;
        var ex = Assert.Throws<TransportException>(() => WindowsPipeIo.Discover());
        Assert.Equal("HOST_UNAVAILABLE", ex.Code);
        Assert.Equal(TransportOutcomes.NotSent, ex.Outcome);
    }

    // ------------------------------------------------------------------ real Windows Named Pipe tests

    [SupportedOSPlatform("windows")]
    private static NamedPipeServerStream CreateSecuredServerPipe(string name, int maxInstances = 4)
    {
        var me = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("no user SID");
        var sec = new PipeSecurity();
        sec.SetOwner(me);
        sec.AddAccessRule(new PipeAccessRule(me, PipeAccessRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, maxInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 65536, 65536, sec);
    }

    [WindowsTheory]
    [InlineData("answer")]
    [InlineData("hang")]
    [InlineData("flood")]
    [InlineData("close")]
    public async Task RealWindowsPipe_AnswerHangFloodClose(string mode)
    {
        if (!OperatingSystem.IsWindows()) return;
        var pipeName = "cadmcp-revit-test-" + Guid.NewGuid().ToString("N");
        var requests = new List<JsonObject>();
        using var release = new ManualResetEventSlim(false);
        using var server = CreateSecuredServerPipe(pipeName, 1);

        var serverTask = Task.Run(() =>
        {
            try
            {
                server.WaitForConnection();
                var input = new BufferedStream(server, 8192);
                var openLine = PipeFraming.ReadLine(input, Protocol.MaxLineBytes, out _);
                var openReq = (JsonObject)JsonNode.Parse(openLine!)!;
                var openResp = OkBytes((string)openReq["id"]!, new JsonObject { ["session_id"] = "s" });
                server.Write(openResp);
                server.Flush();

                var line = PipeFraming.ReadLine(input, Protocol.MaxLineBytes, out _);
                var req = (JsonObject)JsonNode.Parse(line!)!;
                requests.Add(req);
                if (mode == "answer")
                {
                    var resp = OkBytes((string)req["id"]!, new JsonObject { ["echo"] = (string)req["op"]! });
                    server.Write(resp);
                    server.Flush();
                    release.Wait(5000);
                }
                else if (mode == "hang")
                {
                    release.Wait(10_000);
                }
                else if (mode == "flood")
                {
                    var flood = Enumerable.Repeat((byte)'z', 300_000).ToArray();
                    server.Write(flood);
                    server.Flush();
                    release.Wait(5000);
                }
                // "close": exit and dispose immediately
            }
            catch (IOException) { }
            finally
            {
                server.Dispose();
            }
        });

        using var c = new PipeHostClient(discover: _ => pipeName, graceMs: 300, maxResponseBytes: 100_000);
        var sw = Stopwatch.StartNew();
        try
        {
            if (mode == "answer")
            {
                var r = await c.RequestAsync("doc.list", new JsonObject(), timeoutMs: 1000);
                Assert.Equal("doc.list", (string?)r["result"]!["echo"]);
                return;
            }

            var ex = await Assert.ThrowsAsync<TransportException>(() =>
                c.RequestAsync("model.create_level", new JsonObject(), idempotencyKey: "k", timeoutMs: 200));
            sw.Stop();

            var expected = mode switch
            {
                "hang" => "TRANSPORT_TIMEOUT_UNKNOWN_OUTCOME",
                "flood" => "RESPONSE_TOO_LARGE_UNKNOWN_OUTCOME",
                "close" => "TRANSPORT_LOST_UNKNOWN_OUTCOME",
                _ => throw new InvalidOperationException(),
            };
            Assert.Equal(expected, ex.Code);
            Assert.Equal(TransportOutcomes.Unknown, ex.Outcome);
            Assert.False(c.IsConnected);
            Assert.True(sw.Elapsed.TotalSeconds < 5, $"Expected bounded wait, took {sw.Elapsed.TotalSeconds:F2}s");
            if (mode == "hang")
                Assert.True(sw.Elapsed.TotalSeconds >= 0.40, $"Expected >=0.40s wait, took {sw.Elapsed.TotalSeconds:F2}s");
            Assert.Equal(["model.create_level"], requests.Select(r => (string)r["op"]!).ToArray());
        }
        finally
        {
            c.Close();
            release.Set();
            await serverTask;
        }
    }

    [WindowsFact]
    public async Task RealWindowsPipe_RequestLimitHostRejectionAndReconnect()
    {
        if (!OperatingSystem.IsWindows()) return;
        var pipeName = "cadmcp-revit-test-" + Guid.NewGuid().ToString("N");
        var connections = new List<List<string>>();
        var sync = new object();

        var acceptTask = Task.Run(() =>
        {
            if (!OperatingSystem.IsWindows()) return;
            var workers = new List<Task>();
            for (var i = 0; i < 3; i++)
            {
                var srv = CreateSecuredServerPipe(pipeName, 16);
                srv.WaitForConnection();
                var ops = new List<string>();
                lock (sync) connections.Add(ops);
                workers.Add(Task.Run(() =>
                {
                    try
                    {
                        using (srv)
                        {
                            var input = new BufferedStream(srv, 8192);
                            while (srv.IsConnected)
                            {
                                var line = PipeFraming.ReadLine(input, Protocol.MaxLineBytes, out var overflow);
                                if (line is null) break;
                                if (overflow)
                                {
                                    ops.Add("<overflow>");
                                    srv.Write(BadRequestNullIdBytes());
                                    srv.Flush();
                                    break;
                                }
                                var req = (JsonObject)JsonNode.Parse(line)!;
                                var op = (string)req["op"]!;
                                ops.Add(op);
                                if (op == "doc.reject_me")
                                {
                                    srv.Write(RespBytes(null, JsonValue.Create(false), new JsonObject
                                    {
                                        ["code"] = "BAD_REQUEST",
                                        ["message"] = "Request must be one JSON object per line.",
                                    }));
                                    srv.Flush();
                                    break;
                                }
                                srv.Write(OkBytes((string)req["id"]!, new JsonObject { ["echo"] = op }));
                                srv.Flush();
                            }
                            Thread.Sleep(150);
                        }
                    }
                    catch (IOException) { }
                }));
            }
            Task.WaitAll(workers.ToArray());
        });

        using var c = new PipeHostClient(discover: _ => pipeName, graceMs: 300);
        try
        {
            // 1. Oversize refused before opening any connection
            var exLarge = await Assert.ThrowsAsync<TransportException>(() =>
                c.RequestAsync("model.create_level", new JsonObject { ["blob"] = new string('ж', Protocol.MaxLineBytes / 2 + 1) },
                    idempotencyKey: "k0", timeoutMs: 1000));
            Assert.Equal("REQUEST_TOO_LARGE", exLarge.Code);
            Assert.Equal(TransportOutcomes.NotSent, exLarge.Outcome);
            lock (sync) Assert.Empty(connections);

            // 2. Write at exact 1 MiB UTF-8 limit goes through
            var exactArgs = SizedArgs(Protocol.MaxLineBytes, "k1", timeoutMs: 1000);
            var okRes = await c.RequestAsync("doc.inventory", exactArgs, idempotencyKey: "k1", timeoutMs: 1000);
            Assert.Equal("doc.inventory", (string?)okRes["result"]!["echo"]);

            // 3. Raw client sending limit+1 gets id:null BAD_REQUEST and EOF
            using (var raw = WindowsPipeIo.Open(pipeName))
            {
                var overflowPayload = Enumerable.Repeat((byte)'x', Protocol.MaxLineBytes + 1).Append((byte)'\n').ToArray();
                await raw.WriteAsync(overflowPayload, TimeSpan.FromSeconds(5), CancellationToken.None);
                var buf = new byte[4096];
                var n = await raw.ReadAsync(buf, TimeSpan.FromSeconds(5), CancellationToken.None);
                var resp = (JsonObject)JsonNode.Parse(Utf8.GetString(buf, 0, n).TrimEnd('\r', '\n'))!;
                Assert.Null(resp["id"]);
                Assert.Equal("BAD_REQUEST", (string?)resp["error"]!["code"]);
                Assert.Equal(0, await raw.ReadAsync(buf, TimeSpan.FromSeconds(5), CancellationToken.None));
            }

            // 4. Host line rejection -> BAD_REQUEST no_model_change, closed, next write reconnects
            var exRej = await Assert.ThrowsAsync<TransportException>(() =>
                c.RequestAsync("doc.reject_me", new JsonObject(), idempotencyKey: "k2", timeoutMs: 1000));
            Assert.Equal("BAD_REQUEST", exRej.Code);
            Assert.Equal(TransportOutcomes.NoModelChange, exRej.Outcome);
            Assert.False(c.IsConnected);

            var next = await c.RequestAsync("model.create_level", new JsonObject { ["name"] = "L2" },
                idempotencyKey: "k3", timeoutMs: 1000);
            Assert.True(next["ok"]!.GetValue<bool>());
        }
        finally
        {
            c.Close();
            await acceptTask.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.Equal(3, connections.Count);
        Assert.Equal(["session.open", "doc.inventory", "doc.reject_me"], connections[0].ToArray());
        Assert.Equal(["<overflow>"], connections[1].ToArray());
        Assert.Equal(["session.open", "model.create_level"], connections[2].ToArray());
    }

    [WindowsFact]
    public void RealWindowsPipe_DiscoverByPidMatchesSecuredPipe()
    {
        if (!OperatingSystem.IsWindows()) return;
        var syntheticPid = 900_000 + Random.Shared.Next(1, 90_000);
        var pipeName = $"{Protocol.PipePrefix}{syntheticPid}";
        using var srv = CreateSecuredServerPipe(pipeName, 1);

        var found = WindowsPipeIo.Discover(syntheticPid);
        Assert.Equal(pipeName, found);

        var exMissing = Assert.Throws<TransportException>(() => WindowsPipeIo.Discover(syntheticPid + 1));
        Assert.Equal("HOST_UNAVAILABLE", exMissing.Code);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("null")]
    [InlineData("number")]
    public async Task SessionOpenWithoutValidResultObjectClosesPipeAndFailsClosed(string variant)
    {
        // REVIEW-OBS-002: ok=true without a JSON object 'result' on session.open must fail closed with SESSION_FAILED.
        var badResp = variant switch
        {
            "missing" => RespBytes(Echo, JsonValue.Create(true)),
            "null" => Utf8.GetBytes(new JsonObject { ["v"] = 1, ["id"] = Echo, ["ok"] = true, ["result"] = null }.ToJsonString(PipeHostClient.WireJsonOptions) + "\n"),
            "number" => RespBytes(Echo, JsonValue.Create(true), result: JsonValue.Create(123)),
            _ => throw new ArgumentOutOfRangeException(nameof(variant)),
        };

        var opened = new List<ScriptedPipe>();
        var callIndex = 0;
        using var client = new PipeHostClient(
            discover: _ => "cadmcp-revit-test",
            opener: _ =>
            {
                callIndex++;
                var pipe = callIndex == 1
                    ? new ScriptedPipe([new BytesStep(badResp)])
                    : new ScriptedPipe([new BytesStep(OkBytes(result: new JsonObject { ["session_id"] = "s2" })), new BytesStep(OkBytes(result: new JsonObject { ["host"] = "ok" }))]);
                opened.Add(pipe);
                return pipe;
            });

        var ex = await Assert.ThrowsAsync<TransportException>(() => client.RequestAsync("host.status", new JsonObject()));
        Assert.Equal("SESSION_FAILED", ex.Code);
        Assert.Equal(TransportOutcomes.NotSent, ex.Outcome);
        Assert.True(opened[0].Closed);
        Assert.Null(client.Session);

        // Next request reconnects cleanly against a valid host.
        var ok = await client.RequestAsync("host.status", new JsonObject());
        Assert.True(ok["ok"]!.GetValue<bool>());
        Assert.Equal(2, opened.Count);
        Assert.NotNull(client.Session);
    }
}
