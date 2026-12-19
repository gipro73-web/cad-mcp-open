using System.Text.Json;
using System.Text.Json.Nodes;
using CadMcp.Server.Catalog;
using CadMcp.Server.Transport;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace CadMcp.Server;

/// <summary>
/// Official MCP C# SDK (<c>ModelContextProtocol.Core</c>) facade matching <c>core/cadmcp/facade.py</c>:
/// strict runtime input schema validation, catalog-driven toolsets and <see cref="ToolAnnotations"/>,
/// and structured <c>{ok, result, error, receipt}</c> responses in both <c>structuredContent</c> and UTF-8 text.
/// </summary>
public static class McpFacade
{
    public const string ServerName = "cad-mcp-revit";
    public const string ServerVersion = "0.1.0";

    public const string Instructions =
        "cad-mcp-core Revit host v0. Read first: revit_host_status, revit_list_documents (gives document_id). " +
        "Writes need expected_document_id and a unique idempotency_key per intent; reuse the key only to retry the same intent. " +
        "On OPERATION_PENDING or any *_UNKNOWN_OUTCOME error (connection lost, no answer in time, oversized answer after a " +
        "write) call revit_operation_status, never retry blindly. " +
        "No silent substitution: names are exact; missing or ambiguous types/materials are errors. " +
        "Existing elements are changed only when the host created them and nobody edited them since, or when they lie in the " +
        "task area of the operator's write scope (NOT_OWNED / MANUAL_EDIT_DETECTED otherwise); never work around a refusal.";

    public static McpServerOptions CreateOptions(IHostTransport host, string toolset = ToolCatalog.DefaultToolset)
    {
        ArgumentNullException.ThrowIfNull(host);
        var exposed = ToolCatalog.ToolsFor(toolset);
        var byName = exposed.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var protocolTools = exposed.Select(ToProtocolTool).ToList();

        return new McpServerOptions
        {
            ServerInfo = new Implementation
            {
                Name = ServerName,
                Version = ServerVersion,
            },
            ProtocolVersion = "2025-11-25",
            ServerInstructions = Instructions,
            Capabilities = new ServerCapabilities
            {
                Tools = new ToolsCapability { ListChanged = false },
            },
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = protocolTools }),
                CallToolHandler = (ctx, ct) => HandleCallToolAsync(host, toolset, byName, ctx, ct),
            },
        };
    }

    private static Tool ToProtocolTool(ToolSpec t) => new()
    {
        Name = t.Name,
        Description = t.Description,
        InputSchema = t.InputSchemaElement,
        OutputSchema = ToolCatalog.EnvelopeSchemaElement,
        Annotations = new ToolAnnotations
        {
            ReadOnlyHint = t.ReadOnlyHint,
            DestructiveHint = t.DestructiveHint,
            IdempotentHint = t.IdempotentHint,
            OpenWorldHint = t.OpenWorldHint,
        },
    };

    private static async ValueTask<CallToolResult> HandleCallToolAsync(
        IHostTransport host,
        string toolset,
        Dictionary<string, ToolSpec> byName,
        RequestContext<CallToolRequestParams> ctx,
        CancellationToken ct)
    {
        var name = ctx.Params?.Name ?? string.Empty;
        if (!byName.TryGetValue(name, out var tool))
        {
            return Envelope(new JsonObject
            {
                ["ok"] = false,
                ["error"] = new JsonObject
                {
                    ["code"] = "UNKNOWN_TOOL",
                    ["message"] = $"Unknown tool {name} (toolset {toolset})",
                },
            });
        }

        var argsObj = ConvertArguments(ctx.Params?.Arguments);
        var validationErrors = JsonSchemaValidator.Validate(tool.InputSchema, argsObj);
        if (validationErrors.Count > 0)
        {
            return new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = JsonSchemaValidator.FormatError(validationErrors) }],
            };
        }

        // Mirror facade.py: pop idempotency_key only for writes (reads like op.status keep it in args).
        string? idempotencyKey = null;
        if (tool.IsWrite && argsObj.TryGetPropertyValue("idempotency_key", out var keyNode))
        {
            argsObj.Remove("idempotency_key");
            idempotencyKey = keyNode?.GetValue<string>();
        }

        string? expectedDoc = null;
        if (argsObj.TryGetPropertyValue("expected_document_id", out var docNode))
        {
            argsObj.Remove("expected_document_id");
            expectedDoc = docNode?.GetValue<string>();
        }

        int? timeoutMs = null;
        if (argsObj.TryGetPropertyValue("timeout_ms", out var timeoutNode))
        {
            argsObj.Remove("timeout_ms");
            if (timeoutNode is JsonValue tv && tv.GetValueKind() == JsonValueKind.Number)
                timeoutMs = ExtractInt32(tv);
        }

        JsonObject resp;
        try
        {
            resp = await host.RequestAsync(tool.Op, argsObj, idempotencyKey, expectedDoc, timeoutMs, ct).ConfigureAwait(false);
        }
        catch (TransportException ex)
        {
            resp = new JsonObject
            {
                ["ok"] = false,
                ["error"] = new JsonObject
                {
                    ["code"] = ex.Code,
                    ["message"] = ex.Message,
                    ["retryable"] = false,
                    ["details"] = new JsonObject
                    {
                        ["request_id"] = ex.RequestId,
                        ["outcome"] = ex.Outcome,
                    },
                },
            };
        }

        return Envelope(resp);
    }

    private static JsonObject ConvertArguments(IDictionary<string, JsonElement>? arguments)
    {
        var obj = new JsonObject();
        if (arguments is null)
            return obj;

        foreach (var (k, v) in arguments)
            obj[k] = JsonNode.Parse(v.GetRawText());
        return obj;
    }

    private static int ExtractInt32(JsonValue tv)
    {
        if (tv.TryGetValue<int>(out var i)) return i;
        if (tv.TryGetValue<long>(out var l)) return checked((int)l);
        if (tv.TryGetValue<double>(out var d)) return checked((int)d);
        if (tv.TryGetValue<JsonElement>(out var el))
        {
            if (el.TryGetInt32(out var ei)) return ei;
            if (el.TryGetDouble(out var ed)) return checked((int)ed);
        }
        throw new InvalidOperationException("Invalid integer timeout_ms value.");
    }

    private static CallToolResult Envelope(JsonObject resp)
    {
        var ok = resp["ok"] is JsonValue ov && ov.GetValueKind() == JsonValueKind.True;
        var env = new JsonObject
        {
            ["ok"] = ok,
            ["result"] = resp["result"]?.DeepClone(),
            ["error"] = resp["error"]?.DeepClone(),
            ["receipt"] = resp["receipt"]?.DeepClone(),
        };
        var text = env.ToJsonString(PipeHostClient.WireJsonOptions);
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = text }],
            StructuredContent = JsonSerializer.SerializeToElement(env, PipeHostClient.WireJsonOptions),
            IsError = !ok,
        };
    }
}
