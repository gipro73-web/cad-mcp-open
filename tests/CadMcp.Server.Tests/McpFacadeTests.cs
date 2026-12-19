using System.Diagnostics;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CadMcp.Server.Catalog;
using CadMcp.Server.Transport;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace CadMcp.Server.Tests;

public sealed class McpFacadeTests
{
    private static readonly HashSet<string> TestTools = new(StringComparer.Ordinal)
    {
        "revit_test_foreign_edit",
        "revit_test_tag_param_updater",
        "revit_probe_schedule_formula_api",
    };

    private static readonly HashSet<string> WipTools = new(StringComparer.Ordinal)
    {
        "revit_extend_rebar_assortment",
    };

    private static async Task RunSessionAsync(
        IHostTransport host,
        string toolset,
        Func<McpClient, Task> body)
    {
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();

        await using var serverTransport = new StreamServerTransport(
            clientToServer.Reader.AsStream(),
            serverToClient.Writer.AsStream(),
            McpFacade.ServerName);
        await using var server = McpServer.Create(serverTransport, McpFacade.CreateOptions(host, toolset));

        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var serverTask = server.RunAsync(serverCts.Token);

        var clientTransport = new StreamClientTransport(
            clientToServer.Writer.AsStream(),
            serverToClient.Reader.AsStream());
        await using var client = await McpClient.CreateAsync(clientTransport, cancellationToken: serverCts.Token);

        try
        {
            await body(client);
        }
        finally
        {
            await clientToServer.Writer.CompleteAsync();
            await serverCts.CancelAsync();
            try { await serverTask; } catch (OperationCanceledException) { }
        }
    }

    private static JsonObject AsStructuredObject(CallToolResult result)
    {
        Assert.NotNull(result.StructuredContent);
        return (JsonObject)JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!;
    }

    private static string FirstText(CallToolResult result)
    {
        Assert.NotEmpty(result.Content);
        var tb = Assert.IsType<TextContentBlock>(result.Content[0]);
        return tb.Text;
    }

    [Fact]
    public async Task InitializeAndListToolsStrictSchemasAndAnnotations()
    {
        using var host = new FakeHost();
        await RunSessionAsync(host, "production", async client =>
        {
            Assert.NotNull(client.ServerInfo);
            Assert.Equal(McpFacade.ServerName, client.ServerInfo!.Name);
            Assert.Equal(McpFacade.ServerVersion, client.ServerInfo.Version);
            Assert.Equal(McpFacade.Instructions, client.ServerInstructions);

            var tools = await client.ListToolsAsync();
            var expected = ToolCatalog.ToolsFor("production");
            Assert.Equal(expected.Count, tools.Count);
            Assert.Equal(expected.Select(t => t.Name), tools.Select(t => t.Name));

            var byName = expected.ToDictionary(t => t.Name, StringComparer.Ordinal);
            foreach (var t in tools)
            {
                var proto = t.ProtocolTool;
                Assert.False(proto.InputSchema.GetProperty("additionalProperties").GetBoolean());
                Assert.NotNull(proto.OutputSchema);
                var spec = byName[t.Name];
                Assert.NotNull(proto.Annotations);
                Assert.Equal(spec.ReadOnlyHint, proto.Annotations!.ReadOnlyHint);
                Assert.Equal(spec.DestructiveHint, proto.Annotations.DestructiveHint);
                Assert.Equal(spec.IdempotentHint, proto.Annotations.IdempotentHint);
                Assert.False(proto.Annotations.OpenWorldHint);

                if (spec.IsWrite)
                {
                    var req = proto.InputSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToHashSet();
                    Assert.Contains("expected_document_id", req);
                    Assert.Contains("idempotency_key", req);
                }
            }
        });
    }

    [Fact]
    public async Task UnknownArgumentAndMissingWriteGuardsRejectedBeforeHost()
    {
        using var host = new FakeHost();
        await RunSessionAsync(host, "production", async client =>
        {
            var r1 = await client.CallToolAsync("revit_host_status", new Dictionary<string, object?> { ["unexpected"] = 1 });
            Assert.True(r1.IsError);
            Assert.Contains("Input validation error", FirstText(r1));
            Assert.Empty(host.Calls);

            var r2 = await client.CallToolAsync("revit_create_level", new Dictionary<string, object?> { ["name"] = "L", ["elevation_mm"] = 0 });
            Assert.True(r2.IsError);
            Assert.Contains("Input validation error", FirstText(r2));
            Assert.Empty(host.Calls);
        });
    }

    [Fact]
    public async Task TagParameterStatusAcceptsDocumentGuardAndReachesHost()
    {
        using var host = new FakeHost();
        await RunSessionAsync(host, "production", async client =>
        {
            var r = await client.CallToolAsync("revit_tag_parameter_status", new Dictionary<string, object?>
            {
                ["expected_document_id"] = FakeHost.DocId,
                ["timeout_ms"] = 5000,
            });
            Assert.DoesNotContain("Input validation error", FirstText(r));
            Assert.Single(host.Calls);
            Assert.Equal("params.tag_status", host.Calls[0].Op);
            Assert.Null(host.Calls[0].Key);
            Assert.Equal(FakeHost.DocId, host.Calls[0].Doc);
        });
    }

    [Fact]
    public async Task StructuredUnicodeIdempotentReplayConflictPendingAndPolicy()
    {
        using var host = new FakeHost();
        await RunSessionAsync(host, "production", async client =>
        {
            var a = await client.CallToolAsync("revit_create_level", new Dictionary<string, object?>
            {
                ["name"] = "Уровень Ø-0.900",
                ["elevation_mm"] = -900,
                ["expected_document_id"] = FakeHost.DocId,
                ["idempotency_key"] = "k1",
            });
            var b = await client.CallToolAsync("revit_create_level", new Dictionary<string, object?>
            {
                ["name"] = "Уровень Ø-0.900",
                ["elevation_mm"] = -900,
                ["expected_document_id"] = FakeHost.DocId,
                ["idempotency_key"] = "k1",
            });
            var c = await client.CallToolAsync("revit_create_level", new Dictionary<string, object?>
            {
                ["name"] = "Уровень Ø-0.900",
                ["elevation_mm"] = -901,
                ["expected_document_id"] = FakeHost.DocId,
                ["idempotency_key"] = "k1",
            });

            Assert.NotEqual(true, a.IsError);
            var envA = AsStructuredObject(a);
            var envB = AsStructuredObject(b);
            var envC = AsStructuredObject(c);
            Assert.Equal("Уровень Ø-0.900", (string?)envA["result"]!["name"]);
            Assert.Contains("Уровень Ø-0.900", FirstText(a));
            Assert.True(envB["receipt"]!["replayed"]!.GetValue<bool>());
            Assert.True(JsonNode.DeepEquals(envA["result"], envB["result"]));
            Assert.True(c.IsError);
            Assert.Equal("IDEMPOTENCY_CONFLICT", (string?)envC["error"]!["code"]);
            Assert.Equal(2, host.Levels.Count);

            var pending = await client.CallToolAsync("revit_create_level", new Dictionary<string, object?>
            {
                ["name"] = "SLOW",
                ["elevation_mm"] = 0,
                ["expected_document_id"] = FakeHost.DocId,
                ["idempotency_key"] = "k-slow",
            });
            Assert.True(pending.IsError);
            var envP = AsStructuredObject(pending);
            Assert.Equal("OPERATION_PENDING", (string?)envP["error"]!["code"]);
            Assert.Equal("pending", (string?)envP["receipt"]!["status"]);

            host.CompletePending();
            var opStatus = await client.CallToolAsync("revit_operation_status", new Dictionary<string, object?>
            {
                ["idempotency_key"] = "k-slow",
            });
            Assert.NotEqual(true, opStatus.IsError);
            Assert.Equal("committed", (string?)AsStructuredObject(opStatus)["result"]!["status"]);

            var wrongDoc = await client.CallToolAsync("revit_create_level", new Dictionary<string, object?>
            {
                ["name"] = "X",
                ["elevation_mm"] = 0,
                ["expected_document_id"] = new string('f', 32),
                ["idempotency_key"] = "k3",
            });
            Assert.Equal("DOCUMENT_CHANGED", (string?)AsStructuredObject(wrongDoc)["error"]!["code"]);
        });

        using var roHost = new FakeHost(writeEnabled: false);
        await RunSessionAsync(roHost, "production", async client =>
        {
            var r = await client.CallToolAsync("revit_create_level", new Dictionary<string, object?>
            {
                ["name"] = "X",
                ["elevation_mm"] = 0,
                ["expected_document_id"] = FakeHost.DocId,
                ["idempotency_key"] = "k4",
            });
            Assert.True(r.IsError);
            Assert.Equal("WRITE_NOT_APPROVED", (string?)AsStructuredObject(r)["error"]!["code"]);
        });
    }

    [Fact]
    public async Task ProductionToolsetHidesTestHooksAndReportsTransportOutcome()
    {
        using var host = new FakeHost();
        await RunSessionAsync(host, "production", async client =>
        {
            var tools = (await client.ListToolsAsync()).ToDictionary(t => t.Name, StringComparer.Ordinal);
            Assert.False(TestTools.Overlaps(tools.Keys));
            Assert.False(WipTools.Overlaps(tools.Keys));

            var r = await client.CallToolAsync("revit_test_tag_param_updater", new Dictionary<string, object?>
            {
                ["enabled"] = false,
                ["expected_document_id"] = FakeHost.DocId,
                ["idempotency_key"] = "k",
            });
            Assert.True(r.IsError);
            Assert.Equal("UNKNOWN_TOOL", (string?)AsStructuredObject(r)["error"]!["code"]);
            Assert.Empty(host.Calls);
        });

        await RunSessionAsync(host, "test", async client =>
        {
            var names = (await client.ListToolsAsync()).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            Assert.True(TestTools.IsSubsetOf(names));
            Assert.False(WipTools.Overlaps(names));
        });

        using var failing = new FailingTransport();
        await RunSessionAsync(failing, "production", async client =>
        {
            var r = await client.CallToolAsync("revit_create_level", new Dictionary<string, object?>
            {
                ["name"] = "L",
                ["elevation_mm"] = 0,
                ["expected_document_id"] = FakeHost.DocId,
                ["idempotency_key"] = "k",
            });
            Assert.True(r.IsError);
            var env = AsStructuredObject(r);
            Assert.False(env["ok"]!.GetValue<bool>());
            Assert.Equal("TRANSPORT_TIMEOUT_UNKNOWN_OUTCOME", (string?)env["error"]!["code"]);
            Assert.Equal("rid-1", (string?)env["error"]!["details"]!["request_id"]);
            Assert.Equal("unknown", (string?)env["error"]!["details"]!["outcome"]);
        });
    }

    private static string ResolveDotnetExe()
    {
        var root = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrEmpty(root))
        {
            var candidate = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (File.Exists(candidate))
                return candidate;
        }
        return "dotnet";
    }

    [Fact]
    public async Task RealStdioExecutableWorksEndToEndWithZeroStdoutPollution()
    {
        var serverDll = typeof(McpFacade).Assembly.Location;
        Assert.True(File.Exists(serverDll));
        var dotnetExe = ResolveDotnetExe();

        // 1. Official C# StdioClientTransport <-> real child CadMcp.Server process (--fake)
        var stderrLines = new List<string>();
        var stdioTransport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "cad-mcp-test-client",
            Command = dotnetExe,
            Arguments = [serverDll, "--fake", "--toolset", "production"],
            StandardErrorLines = line => stderrLines.Add(line),
        });
        await using (var client = await McpClient.CreateAsync(stdioTransport))
        {
            Assert.NotNull(client.ServerInfo);
            Assert.Equal(McpFacade.ServerName, client.ServerInfo!.Name);
            var tools = await client.ListToolsAsync();
            Assert.Equal(77, tools.Count);

            var status = await client.CallToolAsync("revit_host_status", new Dictionary<string, object?>());
            Assert.NotEqual(true, status.IsError);
            Assert.Equal("FakeHost", (string?)AsStructuredObject(status)["result"]!["host"]);
        }

        // 2. Raw JSON-RPC stdio dialogue: unknown future protocol version + unknown tool
        var psi = new ProcessStartInfo(dotnetExe, $"\"{serverDll}\" --fake")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
        };
        using (var proc = Process.Start(psi)!)
        {
            async Task SendAsync(string json)
            {
                await proc.StandardInput.WriteLineAsync(json);
                await proc.StandardInput.FlushAsync();
            }

            await SendAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2099-01-01","capabilities":{},"clientInfo":{"name":"raw","version":"0"}}}""");
            var initLine = await proc.StandardOutput.ReadLineAsync();
            Assert.NotNull(initLine);
            var init = (JsonObject)JsonNode.Parse(initLine!)!;
            Assert.NotEqual("2099-01-01", (string?)init["result"]!["protocolVersion"]);
            Assert.Equal(McpFacade.ServerName, (string?)init["result"]!["serverInfo"]!["name"]);

            await SendAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            await SendAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"no_such_tool","arguments":{}}}""");
            var callLine = await proc.StandardOutput.ReadLineAsync();
            Assert.NotNull(callLine);
            var call = (JsonObject)JsonNode.Parse(callLine!)!;
            Assert.True(call["result"]!["isError"]!.GetValue<bool>());

            proc.StandardInput.Close();
            await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(0, proc.ExitCode);
        }

        // 3. Invalid CLI option writes only to stderr, zero bytes to stdout
        var badPsi = new ProcessStartInfo(dotnetExe, $"\"{serverDll}\" --toolset invalid")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var badProc = Process.Start(badPsi)!;
        var stdout = await badProc.StandardOutput.ReadToEndAsync();
        var stderr = await badProc.StandardError.ReadToEndAsync();
        await badProc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.NotEqual(0, badProc.ExitCode);
        Assert.Equal(string.Empty, stdout);
        Assert.Contains("invalid choice", stderr);
    }

    private sealed class FailingTransport : IHostTransport
    {
        public Task<JsonObject> RequestAsync(string op, JsonObject args, string? idempotencyKey = null,
            string? expectedDocumentId = null, int? timeoutMs = null, CancellationToken cancellationToken = default) =>
            throw new TransportException("TRANSPORT_TIMEOUT_UNKNOWN_OUTCOME", "no answer", "rid-1", TransportOutcomes.Unknown);

        public void Dispose() { }
    }
}
