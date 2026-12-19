using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CadMcp.Engineering.Plans;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace CadMcp.Server;

/// <summary>
/// Minimal Python-free C# port of <c>tools/live/mcp_call.py</c> (DM-05 Part B).
/// Executes an ordered JSON plan of MCP tool calls through the real <c>CadMcp.Server</c> stdio facade
/// using the official C# MCP SDK (<see cref="McpClient"/>), with exact <c>$DOC</c> and <c>$label.path</c>
/// substitution, idempotency reporting, <c>--rerun</c> (<c>MANUAL_EDIT_DETECTED</c> -> <c>KEPT</c>),
/// zero blind write retry, and sanitized NDJSON logging.
/// </summary>
internal static class McpRunCli
{
    private const string Usage =
        "Usage:\n" +
        "  CadMcp.Server mcp-run (--pid <pid> | --fake) --calls <file.json | -> --log <jsonl>\n" +
        "                        [--toolset production|test|experimental|all] [--rerun]\n" +
        "                        [--meta-out <json>] [--print <N>] [--timeout-sec <N>]";

    private static readonly JsonSerializerOptions WriteCompact = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions WriteIndented = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.Error.WriteLine(Usage);
            return 0;
        }

        int? pid = null;
        var fake = false;
        string? callsPath = null;
        string? logPath = null;
        var toolset = "production";
        var rerun = false;
        string? metaOut = null;
        var printLimit = 600;
        var timeoutSec = 300;

        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                var a = args[i];
                switch (a)
                {
                    case "--pid":
                        pid = int.Parse(NextArg(args, ref i, a), CultureInfo.InvariantCulture);
                        break;
                    case "--fake":
                        fake = true;
                        break;
                    case "--calls":
                        callsPath = NextArg(args, ref i, a);
                        break;
                    case "--log":
                        logPath = NextArg(args, ref i, a);
                        break;
                    case "--toolset":
                        toolset = NextArg(args, ref i, a);
                        break;
                    case "--rerun":
                        rerun = true;
                        break;
                    case "--meta-out":
                        metaOut = NextArg(args, ref i, a);
                        break;
                    case "--print":
                        printLimit = int.Parse(NextArg(args, ref i, a), CultureInfo.InvariantCulture);
                        break;
                    case "--timeout-sec":
                        timeoutSec = int.Parse(NextArg(args, ref i, a), CultureInfo.InvariantCulture);
                        break;
                    default:
                        throw new ArgumentException($"unrecognized option: {a}");
                }
            }

            if (fake == pid.HasValue)
                throw new ArgumentException("specify exactly one of --pid <pid> or --fake");
            if (string.IsNullOrWhiteSpace(callsPath))
                throw new ArgumentException("missing required option --calls");
            if (string.IsNullOrWhiteSpace(logPath))
                throw new ArgumentException("missing required option --log");
            if (printLimit < 1)
                throw new ArgumentException("--print must be >= 1");
            if (timeoutSec < 1)
                throw new ArgumentException("--timeout-sec must be >= 1");
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            Console.Error.WriteLine(Usage);
            return 2;
        }

        JsonArray calls;
        try
        {
            var rawJson = callsPath == "-"
                ? Console.In.ReadToEnd()
                : File.ReadAllText(callsPath, Encoding.UTF8);
            var parsed = JsonNode.Parse(rawJson);
            calls = parsed as JsonArray ?? throw new InvalidDataException("--calls JSON root must be an array.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
        {
            Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}");
            return 2;
        }

        var homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(homeDir))
            homeDir = Environment.GetEnvironmentVariable("HOME") ?? "";

        var childArgs = new List<string>();
        if (fake)
            childArgs.Add("--fake");
        else
            childArgs.AddRange(["--pid", pid!.Value.ToString(CultureInfo.InvariantCulture)]);
        childArgs.AddRange(["--toolset", toolset]);

        var psi = BuildSelfServerStartInfo(childArgs);
        using var child = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start CadMcp.Server child process.");

        var stderrBuf = new StringBuilder();
        child.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                lock (stderrBuf) stderrBuf.AppendLine(e.Data);
        };
        child.BeginErrorReadLine();

        var logDir = Path.GetDirectoryName(Path.GetFullPath(logPath));
        if (!string.IsNullOrEmpty(logDir))
            Directory.CreateDirectory(logDir);

        var results = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        var okCount = 0;
        var replays = new List<string>();
        var kept = new List<string>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
        try
        {
            var transport = new StreamClientTransport(child.StandardInput.BaseStream, child.StandardOutput.BaseStream);
            await using var client = await McpClient.CreateAsync(transport, cancellationToken: cts.Token).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(metaOut))
            {
                var listed = await client.ListToolsAsync(cancellationToken: cts.Token).ConfigureAwait(false);
                var toolsArr = new JsonArray();
                foreach (var t in listed)
                {
                    var proto = t.ProtocolTool;
                    toolsArr.Add(new JsonObject
                    {
                        ["name"] = proto.Name,
                        ["description"] = proto.Description,
                        ["inputSchema"] = JsonNode.Parse(proto.InputSchema.GetRawText()),
                        ["outputSchema"] = proto.OutputSchema.HasValue ? JsonNode.Parse(proto.OutputSchema.Value.GetRawText()) : null,
                        ["annotations"] = new JsonObject
                        {
                            ["readOnlyHint"] = proto.Annotations?.ReadOnlyHint,
                            ["destructiveHint"] = proto.Annotations?.DestructiveHint,
                            ["idempotentHint"] = proto.Annotations?.IdempotentHint,
                            ["openWorldHint"] = proto.Annotations?.OpenWorldHint,
                        },
                    });
                }
                var meta = new JsonObject
                {
                    ["server_kind"] = "csharp",
                    ["toolset"] = toolset,
                    ["server_name"] = client.ServerInfo?.Name,
                    ["server_version"] = client.ServerInfo?.Version,
                    ["instructions"] = client.ServerInstructions,
                    ["tools_count"] = listed.Count,
                    ["tools"] = toolsArr,
                };
                var metaDir = Path.GetDirectoryName(Path.GetFullPath(metaOut));
                if (!string.IsNullOrEmpty(metaDir)) Directory.CreateDirectory(metaDir);
                File.WriteAllText(metaOut, CleanNode(meta, homeDir)!.ToJsonString(WriteIndented) + "\n", new UTF8Encoding(false));
            }

            // Resolve active $DOC via revit_list_documents
            var docsRes = await client.CallToolAsync("revit_list_documents", new Dictionary<string, object?>(), cancellationToken: cts.Token).ConfigureAwait(false);
            var docsEnv = ExtractEnvelope(docsRes);
            string? activeDoc = null;
            if (docsEnv["result"] is JsonObject resObj && resObj["documents"] is JsonArray docList)
            {
                foreach (var dNode in docList.OfType<JsonObject>())
                {
                    if (dNode["is_active"] is JsonValue av && av.TryGetValue<bool>(out var isAct) && isAct)
                    {
                        activeDoc = dNode["document_id"]?.GetValue<string>();
                        break;
                    }
                }
            }
            if (!string.IsNullOrEmpty(activeDoc))
                results["__doc"] = JsonValue.Create(activeDoc);

            Console.OutputEncoding = new UTF8Encoding(false);
            using var logWriter = new StreamWriter(logPath, append: true, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

            foreach (var itemNode in calls)
            {
                if (itemNode is not JsonObject c)
                    throw new InvalidDataException("Each entry in --calls must be a JSON object.");
                var label = c["label"]?.GetValue<string>() ?? throw new InvalidDataException("Call missing 'label'.");
                var tool = c["tool"]?.GetValue<string>() ?? throw new InvalidDataException($"Call '{label}' missing 'tool'.");
                var expect = c["expect"]?.GetValue<string>() ?? "ok";
                var rawArgs = c["args"] as JsonObject ?? new JsonObject();

                JsonObject resolvedArgs;
                try
                {
                    resolvedArgs = (JsonObject)ResolveNode(rawArgs, results)!;
                }
                catch (Exception depEx) when (depEx is KeyNotFoundException or IndexOutOfRangeException or InvalidOperationException or FormatException)
                {
                    var depEnv = new JsonObject
                    {
                        ["ok"] = false,
                        ["error"] = new JsonObject { ["code"] = "DEPENDENCY_FAILED", ["message"] = depEx.Message },
                    };
                    results[label] = depEnv;
                    var failLog = new JsonObject
                    {
                        ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                        ["label"] = label,
                        ["tool"] = tool,
                        ["expect"] = expect,
                        ["pass"] = false,
                        ["envelope"] = depEnv.DeepClone(),
                    };
                    logWriter.WriteLine(CleanNode(failLog, homeDir)!.ToJsonString(WriteCompact));
                    Console.Out.WriteLine($"[FAIL] {label} {tool} :: DEPENDENCY_FAILED (not sent)");
                    continue;
                }

                // Single ordered MCP call — NEVER blindly retry writes
                var argsDict = ToArgumentsDict(resolvedArgs);
                var sw = Stopwatch.StartNew();
                var callRes = await client.CallToolAsync(tool, argsDict, cancellationToken: cts.Token).ConfigureAwait(false);
                sw.Stop();
                var ms = (long)Math.Round(sw.Elapsed.TotalMilliseconds);

                var envObj = ExtractEnvelope(callRes);
                results[label] = envObj;

                var errCode = (envObj["error"] as JsonObject)?["code"]?.GetValue<string>();
                var isErr = callRes.IsError == true;
                var passed = expect == "ok" ? !isErr : string.Equals(errCode, expect, StringComparison.Ordinal);

                if (rerun && expect == "ok" && string.Equals(errCode, "MANUAL_EDIT_DETECTED", StringComparison.Ordinal))
                {
                    passed = true;
                    kept.Add(label);
                    var msg = (envObj["error"] as JsonObject)?["message"]?.GetValue<string>();
                    Console.Out.WriteLine($"[KEPT] {label} manual edit kept: {msg}");
                }

                if (passed) okCount++;

                var logRec = new JsonObject
                {
                    ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                    ["label"] = label,
                    ["tool"] = tool,
                    ["args"] = resolvedArgs.DeepClone(),
                    ["ms"] = ms,
                    ["expect"] = expect,
                    ["pass"] = passed,
                    ["envelope"] = envObj.DeepClone(),
                };
                logWriter.WriteLine(CleanNode(logRec, homeDir)!.ToJsonString(WriteCompact));

                if ((envObj["receipt"] as JsonObject)?["replayed"] is JsonValue rv && rv.TryGetValue<bool>(out var isRep) && isRep)
                {
                    replays.Add(label);
                    var keyStr = resolvedArgs["idempotency_key"]?.GetValue<string>();
                    var origReq = (envObj["receipt"] as JsonObject)?["request_id"]?.GetValue<string>();
                    Console.Out.WriteLine($"[REPLAYED] {label} key={keyStr} original={origReq}");
                }

                var body = !isErr ? envObj["result"] : envObj["error"];
                var bodyStr = CleanNode(body, homeDir)?.ToJsonString(WriteCompact) ?? "null";
                if (bodyStr.Length > printLimit) bodyStr = bodyStr[..printLimit];
                Console.Out.WriteLine($"[{(passed ? "PASS" : "FAIL")}] {label} {tool} {ms}ms :: {bodyStr}");
            }

            var summary = $"SUMMARY {okCount}/{calls.Count}";
            if (replays.Count > 0) summary += $" REPLAYED {replays.Count}: [{string.Join(", ", replays)}]";
            if (kept.Count > 0) summary += $" KEPT {kept.Count}: [{string.Join(", ", kept)}]";
            Console.Out.WriteLine(summary);
            return okCount == calls.Count ? 0 : 1;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidDataException or JsonException or ModelContextProtocol.McpException)
        {
            Console.Error.WriteLine($"mcp-run error ({ex.GetType().Name}): {ex.Message}");
            string childErr;
            lock (stderrBuf) childErr = stderrBuf.ToString().Trim();
            if (!string.IsNullOrEmpty(childErr))
                Console.Error.WriteLine("child stderr: " + childErr);
            return 1;
        }
        finally
        {
            try { child.StandardInput.Close(); } catch { }
            try
            {
                if (!child.WaitForExit(5000))
                    child.Kill(entireProcessTree: false);
            }
            catch { }
        }
    }

    private static ProcessStartInfo BuildSelfServerStartInfo(IReadOnlyList<string> serverArgs)
    {
        var procPath = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot determine Environment.ProcessPath.");
        var cmdArgs = Environment.GetCommandLineArgs();
        var psi = new ProcessStartInfo
        {
            FileName = procPath,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };

        // If launched as `dotnet CadMcp.Server.dll ...`, forward the DLL path before flags
        var exeName = Path.GetFileNameWithoutExtension(procPath);
        if (string.Equals(exeName, "dotnet", StringComparison.OrdinalIgnoreCase) && cmdArgs.Length > 0 &&
            cmdArgs[0].EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            psi.ArgumentList.Add(cmdArgs[0]);
        }

        foreach (var a in serverArgs)
            psi.ArgumentList.Add(a);
        return psi;
    }

    private static JsonObject ExtractEnvelope(CallToolResult res)
    {
        if (res.StructuredContent.HasValue && JsonNode.Parse(res.StructuredContent.Value.GetRawText()) is JsonObject obj)
            return obj;
        var text = res.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? "empty tool result";
        return new JsonObject
        {
            ["ok"] = false,
            ["error"] = new JsonObject { ["code"] = "SCHEMA_OR_PROTOCOL", ["message"] = text },
        };
    }

    private static Dictionary<string, object?> ToArgumentsDict(JsonObject obj)
    {
        var raw = obj.ToJsonString(WriteCompact);
        using var doc = JsonDocument.Parse(raw);
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var prop in doc.RootElement.EnumerateObject())
            dict[prop.Name] = prop.Value.Clone();
        return dict;
    }

    private static JsonNode? ResolveNode(JsonNode? node, Dictionary<string, JsonNode?> results)
    {
        if (node is null) return null;
        if (node is JsonValue jv && jv.TryGetValue<string>(out var s) && s.StartsWith('$'))
        {
            if (s == "$DOC")
            {
                if (!results.TryGetValue("__doc", out var docNode) || docNode is null)
                    throw new KeyNotFoundException("No active document ($DOC) returned by revit_list_documents.");
                return docNode.DeepClone();
            }
            var rest = s[1..];
            var dot = rest.IndexOf('.');
            var label = dot >= 0 ? rest[..dot] : rest;
            var path = dot >= 0 ? rest[(dot + 1)..] : "";
            if (!results.TryGetValue(label, out var cur) || cur is null)
                throw new KeyNotFoundException($"Referenced step '{label}' has no result.");
            if (!string.IsNullOrEmpty(path))
            {
                foreach (var part in path.Split('.'))
                {
                    if (cur is JsonArray arr)
                    {
                        var idx = int.Parse(part, CultureInfo.InvariantCulture);
                        if (idx < 0 || idx >= arr.Count)
                            throw new IndexOutOfRangeException($"Index {idx} out of range in '{s}'.");
                        cur = arr[idx];
                    }
                    else if (cur is JsonObject obj)
                    {
                        if (!obj.TryGetPropertyValue(part, out cur))
                            throw new KeyNotFoundException($"Key '{part}' not found while resolving '{s}'.");
                    }
                    else
                    {
                        throw new InvalidOperationException($"Cannot traverse '{part}' in '{s}'.");
                    }
                }
            }
            return cur?.DeepClone();
        }
        if (node is JsonObject jo)
        {
            var copy = new JsonObject();
            foreach (var (k, v) in jo)
                copy[k] = ResolveNode(v, results);
            return copy;
        }
        if (node is JsonArray ja)
        {
            var copy = new JsonArray();
            foreach (var item in ja)
                copy.Add(ResolveNode(item, results));
            return copy;
        }
        return node.DeepClone();
    }

    private static JsonNode? CleanNode(JsonNode? node, string homeDir)
    {
        if (node is null) return null;
        if (node is JsonValue jv && jv.TryGetValue<string>(out var s))
        {
            if (!string.IsNullOrEmpty(homeDir))
                s = s.Replace(homeDir, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
            return JsonValue.Create(s);
        }
        if (node is JsonArray arr)
        {
            var outArr = new JsonArray();
            foreach (var x in arr) outArr.Add(CleanNode(x, homeDir));
            return outArr;
        }
        if (node is JsonObject obj)
        {
            var outObj = new JsonObject();
            foreach (var (k, v) in obj) outObj[k] = CleanNode(v, homeDir);
            return outObj;
        }
        return node.DeepClone();
    }

    private static string NextArg(string[] args, ref int i, string flag)
    {
        if (i + 1 >= args.Length) throw new ArgumentException($"missing value for {flag}");
        return args[++i];
    }
}
