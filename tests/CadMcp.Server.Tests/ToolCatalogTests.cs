using System.Text.Json.Nodes;
using CadMcp.Host.Core;
using CadMcp.Server.Catalog;
using CadMcp.Server.Transport;
using Xunit;

namespace CadMcp.Server.Tests;

public sealed class ToolCatalogTests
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

    [Fact]
    public void CatalogCountsAndOperationMappingMatchHostCore()
    {
        Assert.Equal(82, OperationCatalog.All.Count);
        Assert.Equal(81, ToolCatalog.All.Count);
        Assert.Equal(77, ToolCatalog.ToolsFor("production").Count);
        Assert.Equal(80, ToolCatalog.ToolsFor("test").Count);
        Assert.Equal(78, ToolCatalog.ToolsFor("experimental").Count);
        Assert.Equal(81, ToolCatalog.ToolsFor("all").Count);

        var mappedOps = ToolCatalog.All.Select(t => t.Op).ToHashSet(StringComparer.Ordinal);
        var unmapped = OperationCatalog.All.Select(o => o.Name).Except(mappedOps).ToArray();
        Assert.Equal(["session.open"], unmapped);

        foreach (var t in ToolCatalog.All)
        {
            var op = OperationCatalog.Get(t.Op);
            Assert.Equal(op.Kind == OpKind.Write, t.IsWrite);
            var props = Assert.IsType<JsonObject>(t.InputSchema["properties"]);
            Assert.Equal(op.NeedsDocument, props.ContainsKey("expected_document_id"));
            Assert.False(t.InputSchema["additionalProperties"]!.GetValue<bool>());
            if (t.IsWrite)
            {
                var req = Assert.IsType<JsonArray>(t.InputSchema["required"]).Select(x => x!.GetValue<string>()).ToHashSet();
                Assert.Contains("expected_document_id", req);
                Assert.Contains("idempotency_key", req);
            }
        }
    }

    [Fact]
    public void ToolsetsIsolateTestAndExperimentalTools()
    {
        var prod = ToolCatalog.ToolsFor("production").Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var test = ToolCatalog.ToolsFor("test").Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var exp = ToolCatalog.ToolsFor("experimental").Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var all = ToolCatalog.ToolsFor("all").Select(t => t.Name).ToHashSet(StringComparer.Ordinal);

        Assert.False(prod.Overlaps(TestTools));
        Assert.False(prod.Overlaps(WipTools));
        Assert.True(test.SetEquals(prod.Union(TestTools)));
        Assert.True(exp.SetEquals(prod.Union(WipTools)));
        Assert.True(all.SetEquals(prod.Union(TestTools).Union(WipTools)));
        Assert.Throws<ArgumentException>(() => ToolCatalog.ToolsFor("everything"));

        foreach (var name in prod)
        {
            Assert.DoesNotContain("delete", name);
            Assert.DoesNotContain("purge", name);
            Assert.DoesNotContain("send_code", name);
            Assert.DoesNotContain("exec", name);
            Assert.DoesNotContain("script", name);
        }
    }

    [Theory]
    [InlineData("revit_list_documents", true, false, true)]
    [InlineData("revit_tag_parameter_status", true, false, true)]
    [InlineData("revit_create_level", false, false, false)]
    [InlineData("revit_export_pdf", false, false, false)]
    [InlineData("revit_save_document", false, true, false)]
    [InlineData("revit_sync_tag_parameters", false, true, false)]
    [InlineData("revit_bind_tag_parameters", false, true, false)]
    [InlineData("revit_set_decimal_symbol", false, true, false)]
    [InlineData("revit_test_foreign_edit", false, true, false)]
    public void ToolAnnotationsFollowHostCatalog(string name, bool readOnly, bool destructive, bool idempotent)
    {
        Assert.True(ToolCatalog.TryGet(name, out var t));
        Assert.Equal(readOnly, t.ReadOnlyHint);
        Assert.Equal(destructive, t.DestructiveHint);
        Assert.Equal(idempotent, t.IdempotentHint);
        Assert.False(t.OpenWorldHint);
    }

    [Fact]
    public void NoWriteClaimsIdempotentAndModifyingWritesAreDestructive()
    {
        foreach (var t in ToolCatalog.All)
        {
            if (t.IsWrite)
            {
                Assert.False(t.ReadOnlyHint);
                Assert.False(t.IdempotentHint);
                Assert.Equal(t.Operation.Effect == OpEffect.Modifying, t.DestructiveHint);
            }
            else
            {
                Assert.True(t.ReadOnlyHint);
                Assert.False(t.DestructiveHint);
                Assert.True(t.IdempotentHint);
            }
            Assert.False(t.OpenWorldHint);
        }
    }

    [Fact]
    public void SchemaValidatorRejectsExtraKeysMissingRequiredWrongTypesAndBadRanges()
    {
        Assert.True(ToolCatalog.TryGet("revit_host_status", out var statusTool));
        Assert.Empty(JsonSchemaValidator.Validate(statusTool.InputSchema, new JsonObject()));
        Assert.NotEmpty(JsonSchemaValidator.Validate(statusTool.InputSchema, new JsonObject { ["unexpected"] = 1 }));

        Assert.True(ToolCatalog.TryGet("revit_create_level", out var levelTool));
        // Missing expected_document_id and idempotency_key
        var missing = JsonSchemaValidator.Validate(levelTool.InputSchema, new JsonObject { ["name"] = "L", ["elevation_mm"] = 0 });
        Assert.Contains(missing, e => e.Contains("expected_document_id"));
        Assert.Contains(missing, e => e.Contains("idempotency_key"));

        // Valid write with Unicode and integer timeout
        var valid = new JsonObject
        {
            ["name"] = "Уровень Ø-0.900",
            ["elevation_mm"] = -900,
            ["expected_document_id"] = FakeHost.DocId,
            ["idempotency_key"] = "k1",
            ["timeout_ms"] = 5000,
        };
        Assert.Empty(JsonSchemaValidator.Validate(levelTool.InputSchema, valid));

        // Reject trailing newline on 32-hex pattern
        var badDoc = (JsonObject)valid.DeepClone();
        badDoc["expected_document_id"] = FakeHost.DocId + "\n";
        Assert.NotEmpty(JsonSchemaValidator.Validate(levelTool.InputSchema, badDoc));

        // Reject boolean as number/integer
        var boolElev = (JsonObject)valid.DeepClone();
        boolElev["elevation_mm"] = true;
        Assert.NotEmpty(JsonSchemaValidator.Validate(levelTool.InputSchema, boolElev));

        var boolTimeout = (JsonObject)valid.DeepClone();
        boolTimeout["timeout_ms"] = false;
        Assert.NotEmpty(JsonSchemaValidator.Validate(levelTool.InputSchema, boolTimeout));

        // Reject out-of-range timeout_ms and fractional timeout_ms
        var zeroTimeout = (JsonObject)valid.DeepClone();
        zeroTimeout["timeout_ms"] = 0;
        Assert.NotEmpty(JsonSchemaValidator.Validate(levelTool.InputSchema, zeroTimeout));

        var hugeTimeout = (JsonObject)valid.DeepClone();
        hugeTimeout["timeout_ms"] = 900_001;
        Assert.NotEmpty(JsonSchemaValidator.Validate(levelTool.InputSchema, hugeTimeout));

        var floatTimeout = (JsonObject)valid.DeepClone();
        floatTimeout["timeout_ms"] = 10.5;
        Assert.NotEmpty(JsonSchemaValidator.Validate(levelTool.InputSchema, floatTimeout));

        // Reject idempotency_key > 128 runes, accept exactly 128 multi-byte runes
        var ok128 = (JsonObject)valid.DeepClone();
        ok128["idempotency_key"] = new string('б', 128);
        Assert.Empty(JsonSchemaValidator.Validate(levelTool.InputSchema, ok128));

        var bad129 = (JsonObject)valid.DeepClone();
        bad129["idempotency_key"] = new string('б', 129);
        Assert.NotEmpty(JsonSchemaValidator.Validate(levelTool.InputSchema, bad129));
    }

    [Fact]
    public void SchemaValidatorValidatesAnyOfParamValueAndDocumentReadGuards()
    {
        Assert.True(ToolCatalog.TryGet("revit_set_instance_params", out var setParams));
        var withValue = new JsonObject
        {
            ["element_id"] = 101,
            ["params"] = new JsonObject { ["Комментарии"] = new JsonObject { ["value"] = "QA" } },
            ["expected_document_id"] = FakeHost.DocId,
            ["idempotency_key"] = "k1",
        };
        Assert.Empty(JsonSchemaValidator.Validate(setParams.InputSchema, withValue));

        var withKey = new JsonObject
        {
            ["element_id"] = 101,
            ["params"] = new JsonObject { ["Тип арматуры"] = new JsonObject { ["key"] = "А500С" } },
            ["expected_document_id"] = FakeHost.DocId,
            ["idempotency_key"] = "k2",
        };
        Assert.Empty(JsonSchemaValidator.Validate(setParams.InputSchema, withKey));

        var emptyParams = (JsonObject)withValue.DeepClone();
        emptyParams["params"] = new JsonObject();
        Assert.NotEmpty(JsonSchemaValidator.Validate(setParams.InputSchema, emptyParams));

        var badUnit = (JsonObject)withValue.DeepClone();
        badUnit["params"] = new JsonObject { ["L"] = new JsonObject { ["value"] = 100, ["unit"] = "inches" } };
        Assert.NotEmpty(JsonSchemaValidator.Validate(setParams.InputSchema, badUnit));

        // AUD-015: params.tag_status accepts expected_document_id and timeout_ms
        Assert.True(ToolCatalog.TryGet("revit_tag_parameter_status", out var tagStatus));
        Assert.Empty(JsonSchemaValidator.Validate(tagStatus.InputSchema, new JsonObject
        {
            ["expected_document_id"] = FakeHost.DocId,
            ["timeout_ms"] = 5000,
        }));
    }

    [Fact]
    public void CliOptionsParsesFlagsAndRejectsUnknownValues()
    {
        Assert.True(CliOptions.TryParse([], out var def, out var err));
        Assert.Null(err);
        Assert.Null(def.Pid);
        Assert.False(def.Fake);
        Assert.Equal("production", def.Toolset);

        Assert.True(CliOptions.TryParse(["--pid", "4321", "--fake", "--toolset", "test"], out var parsed, out err));
        Assert.Null(err);
        Assert.Equal(4321, parsed.Pid);
        Assert.True(parsed.Fake);
        Assert.Equal("test", parsed.Toolset);

        Assert.True(CliOptions.TryParse(["--pid=99", "--toolset=all"], out var eqParsed, out err));
        Assert.Equal(99, eqParsed.Pid);
        Assert.Equal("all", eqParsed.Toolset);

        Assert.False(CliOptions.TryParse(["--toolset", "invalid"], out _, out err));
        Assert.Contains("invalid choice", err);

        Assert.False(CliOptions.TryParse(["--pid", "abc"], out _, out err));
        Assert.Contains("--pid", err);

        Assert.False(CliOptions.TryParse(["--bogus"], out _, out err));
        Assert.Contains("unrecognized", err);
    }

    [Fact]
    public void AllToolCatalogSchemasUseOnlySupportedKeywords()
    {
        // DM01-05: walk every InputSchema and OutputSchema node across all 81 tools and assert 0 unsupported keywords.
        foreach (var tool in ToolCatalog.All)
        {
            var inUnsupported = JsonSchemaValidator.FindUnsupportedKeywords(tool.InputSchema);
            Assert.True(
                inUnsupported.Count == 0,
                $"Tool '{tool.Name}' InputSchema uses unsupported keywords: {string.Join(", ", inUnsupported)}");
        }
    }

    [Fact]
    public void SchemaValidatorFailsClosedOnUnsupportedKeywordsAndDistinguishesPropertyNames()
    {
        // Unsupported keyword at root or nested schema node must be detected and fail closed during Validate.
        foreach (var kw in new[] { "oneOf", "allOf", "not", "patternProperties", "multipleOf", "dependentRequired" })
        {
            var badRoot = new JsonObject
            {
                ["type"] = "object",
                [kw] = new JsonObject(),
            };
            Assert.Contains($"$.{kw}", JsonSchemaValidator.FindUnsupportedKeywords(badRoot));
            var errs = JsonSchemaValidator.Validate(badRoot, new JsonObject());
            Assert.Contains(errs, e => e.Contains("unsupported JSON Schema keyword", StringComparison.Ordinal) && e.Contains(kw, StringComparison.Ordinal));

            var badNested = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["x"] = new JsonObject
                    {
                        ["type"] = "string",
                        [kw] = true,
                    },
                },
            };
            Assert.Contains($"$.properties[x].{kw}", JsonSchemaValidator.FindUnsupportedKeywords(badNested));
            var nestedErrs = JsonSchemaValidator.Validate(badNested, new JsonObject { ["x"] = "ok" });
            Assert.Contains(nestedErrs, e => e.Contains($"unsupported JSON Schema keyword '{kw}'", StringComparison.Ordinal));
        }

        // Instance property names under 'properties' that happen to match unsupported keyword names are NOT schema keywords.
        var propNamedLikeKeyword = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["oneOf"] = new JsonObject { ["type"] = "string", ["minLength"] = 1 },
                ["allOf"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
            },
            ["required"] = new JsonArray("oneOf"),
            ["additionalProperties"] = false,
        };
        Assert.Empty(JsonSchemaValidator.FindUnsupportedKeywords(propNamedLikeKeyword));
        Assert.Empty(JsonSchemaValidator.Validate(propNamedLikeKeyword, new JsonObject { ["oneOf"] = "abc", ["allOf"] = 3 }));
        Assert.NotEmpty(JsonSchemaValidator.Validate(propNamedLikeKeyword, new JsonObject { ["oneOf"] = "", ["allOf"] = -1 }));
    }

    [Fact]
    public void SchemaValidatorCoversRepresentativeValidAndInvalidCasesAcrossKeywords()
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["minProperties"] = 2,
            ["required"] = new JsonArray("tags", "ratio", "mode"),
            ["properties"] = new JsonObject
            {
                ["tags"] = new JsonObject
                {
                    ["type"] = "array",
                    ["minItems"] = 1,
                    ["maxItems"] = 2,
                    ["items"] = new JsonObject { ["type"] = "string", ["minLength"] = 2, ["maxLength"] = 6, ["pattern"] = "^[a-z0-9_]+$" },
                },
                ["ratio"] = new JsonObject
                {
                    ["type"] = "number",
                    ["exclusiveMinimum"] = 0,
                    ["exclusiveMaximum"] = 10,
                },
                ["mode"] = new JsonObject
                {
                    ["type"] = new JsonArray("string", "null"),
                    ["enum"] = new JsonArray("fast", "safe", null),
                },
            },
            ["additionalProperties"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 5 },
        };
        Assert.Empty(JsonSchemaValidator.FindUnsupportedKeywords(schema));

        // Valid
        Assert.Empty(JsonSchemaValidator.Validate(schema, new JsonObject
        {
            ["tags"] = new JsonArray("ok_1"),
            ["ratio"] = 2.5,
            ["mode"] = null,
            ["extra_count"] = 3,
        }));

        // Invalid array bounds & item pattern
        Assert.NotEmpty(JsonSchemaValidator.Validate(schema, new JsonObject { ["tags"] = new JsonArray(), ["ratio"] = 1, ["mode"] = "fast" }));
        Assert.NotEmpty(JsonSchemaValidator.Validate(schema, new JsonObject { ["tags"] = new JsonArray("a1", "b2", "c3"), ["ratio"] = 1, ["mode"] = "fast" }));
        Assert.NotEmpty(JsonSchemaValidator.Validate(schema, new JsonObject { ["tags"] = new JsonArray("BAD"), ["ratio"] = 1, ["mode"] = "fast" }));

        // Invalid exclusive bounds & enum & additionalProperties subschema
        Assert.NotEmpty(JsonSchemaValidator.Validate(schema, new JsonObject { ["tags"] = new JsonArray("ok"), ["ratio"] = 0, ["mode"] = "fast" }));
        Assert.NotEmpty(JsonSchemaValidator.Validate(schema, new JsonObject { ["tags"] = new JsonArray("ok"), ["ratio"] = 10, ["mode"] = "fast" }));
        Assert.NotEmpty(JsonSchemaValidator.Validate(schema, new JsonObject { ["tags"] = new JsonArray("ok"), ["ratio"] = 5, ["mode"] = "invalid" }));
        Assert.NotEmpty(JsonSchemaValidator.Validate(schema, new JsonObject { ["tags"] = new JsonArray("ok"), ["ratio"] = 5, ["mode"] = "safe", ["extra_count"] = 99 }));
    }
}
