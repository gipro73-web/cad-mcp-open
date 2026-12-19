using System.Text.Json.Nodes;
using CadMcp.Host.Core;
using CadMcp.Server.Transport;
using Xunit;

namespace CadMcp.Server.Tests;

public sealed class FakeHostTests
{
    private static JsonObject SetParamsArgs(int eid, string comment) => new()
    {
        ["element_id"] = eid,
        ["params"] = new JsonObject
        {
            ["Комментарии"] = new JsonObject { ["value"] = comment },
        },
    };

    [Fact]
    public void FakeHostImplementsCatalogOperationsOnlyAndCoversAllKinds()
    {
        var catalogByName = OperationCatalog.All.ToDictionary(o => o.Name, StringComparer.Ordinal);
        Assert.Subset(catalogByName.Keys.ToHashSet(StringComparer.Ordinal), FakeHost.Implemented.ToHashSet(StringComparer.Ordinal));

        var kinds = FakeHost.Implemented.Select(o => catalogByName[o].Kind.ToString().ToLowerInvariant()).ToHashSet();
        var effects = FakeHost.Implemented
            .Where(o => catalogByName[o].Kind == OpKind.Write)
            .Select(o => catalogByName[o].Effect.ToString())
            .ToHashSet();
        Assert.Contains("read", kinds);
        Assert.Contains("write", kinds);
        Assert.Contains("Additive", effects);
        Assert.Contains("Modifying", effects);
    }

    [Fact]
    public void TemplateElementIsRefusedAndLeftUnchanged()
    {
        using var host = new FakeHost();
        var before = host.GetElementParam(FakeHost.TemplateLevelId, "Комментарии")!.GetValue<string>();
        var r = host.Request("model.set_instance_params", SetParamsArgs(FakeHost.TemplateLevelId, "QA"),
            idempotencyKey: "k1", expectedDocumentId: FakeHost.DocId);

        Assert.False(r["ok"]!.GetValue<bool>());
        Assert.Equal("NOT_OWNED", (string?)r["error"]!["code"]);
        Assert.Equal(FakeHost.TemplateLevelId, r["error"]!["details"]!["element_id"]!.GetValue<int>());
        Assert.Equal("none", (string?)r["error"]!["details"]!["task_area"]);
        Assert.Equal(before, host.GetElementParam(FakeHost.TemplateLevelId, "Комментарии")!.GetValue<string>());
    }

    [Fact]
    public void TaskAreaAdmitsEngineersElementWithoutTakingItOver()
    {
        using var host = new FakeHost(taskArea: [FakeHost.TemplateLevelId]);
        var r = host.Request("model.set_instance_params", SetParamsArgs(FakeHost.TemplateLevelId, "QA"),
            idempotencyKey: "k1", expectedDocumentId: FakeHost.DocId);
        var g = host.Request("element.get", new JsonObject { ["ids"] = new JsonArray(FakeHost.TemplateLevelId) },
            expectedDocumentId: FakeHost.DocId);

        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.True(r["result"]!["changed_through_area"]!.GetValue<bool>());
        var el = (JsonObject)g["result"]!["elements"]![0]!;
        Assert.Equal("QA", (string?)el["params"]!["Комментарии"]);
        Assert.False(el["owned"]!.GetValue<bool>());

        using var other = new FakeHost(taskArea: [999]);
        var r2 = other.Request("model.set_instance_params", SetParamsArgs(FakeHost.TemplateLevelId, "QA"),
            idempotencyKey: "k1", expectedDocumentId: FakeHost.DocId);
        Assert.Equal("NOT_OWNED", (string?)r2["error"]!["code"]);
        Assert.Equal("outside", (string?)r2["error"]!["details"]!["task_area"]);
    }

    [Fact]
    public void HostElementIsModifiableUntilEngineerEditsIt()
    {
        using var host = new FakeHost();
        var c = host.Request("model.create_level", new JsonObject { ["name"] = "QA +3.000", ["elevation_mm"] = 3000 },
            idempotencyKey: "c1", expectedDocumentId: FakeHost.DocId);
        var lid = c["result"]!["level_id"]!.GetValue<int>();

        var ok = host.Request("model.set_instance_params", SetParamsArgs(lid, "v1"),
            idempotencyKey: "s1", expectedDocumentId: FakeHost.DocId);
        Assert.True(ok["ok"]!.GetValue<bool>());
        Assert.False(ok["result"]!["changed_through_area"]!.GetValue<bool>());

        host.ManualEdit(lid, new Dictionary<string, JsonNode?> { ["Комментарии"] = JsonValue.Create("ручная правка") });
        var refused = host.Request("model.set_instance_params", SetParamsArgs(lid, "v2"),
            idempotencyKey: "s2", expectedDocumentId: FakeHost.DocId);
        Assert.Equal("MANUAL_EDIT_DETECTED", (string?)refused["error"]!["code"]);
        Assert.Equal("ручная правка", host.GetElementParam(lid, "Комментарии")!.GetValue<string>());
    }

    [Fact]
    public void FailedOutcomeIsReplayedNotReExecuted()
    {
        using var host = new FakeHost();
        var a = host.Request("model.set_instance_params", SetParamsArgs(FakeHost.TemplateLevelId, "QA"),
            idempotencyKey: "k1", expectedDocumentId: FakeHost.DocId);
        var b = host.Request("model.set_instance_params", SetParamsArgs(FakeHost.TemplateLevelId, "QA"),
            idempotencyKey: "k1", expectedDocumentId: FakeHost.DocId);

        Assert.Equal("NOT_OWNED", (string?)a["error"]!["code"]);
        Assert.Equal("NOT_OWNED", (string?)b["error"]!["code"]);
        Assert.True(b["receipt"]!["replayed"]!.GetValue<bool>());
        Assert.Equal("failed", (string?)b["receipt"]!["status"]);
    }

    [Fact]
    public void PendingWriteIsResolvedThroughOpStatusAndCanonicalNumericsMatch()
    {
        using var host = new FakeHost();
        var createInt = new JsonObject { ["name"] = "SLOW", ["elevation_mm"] = 0 };
        var createFloat = new JsonObject { ["name"] = "SLOW", ["elevation_mm"] = 0.0 };
        var statusArgs = new JsonObject { ["idempotency_key"] = "slow-1" };

        var p = host.Request("model.create_level", createInt, idempotencyKey: "slow-1", expectedDocumentId: FakeHost.DocId);
        var again = host.Request("model.create_level", createFloat, idempotencyKey: "slow-1", expectedDocumentId: FakeHost.DocId);
        var s1 = host.Request("op.status", statusArgs);

        Assert.Equal("OPERATION_PENDING", (string?)p["error"]!["code"]);
        Assert.Equal("pending", (string?)p["receipt"]!["status"]);
        Assert.Equal("OPERATION_PENDING", (string?)again["error"]!["code"]);
        Assert.True(s1["ok"]!.GetValue<bool>());
        Assert.Equal("pending", (string?)s1["result"]!["status"]);
        Assert.False(host.Levels.ContainsKey("SLOW"));

        host.CompletePending();
        var s2 = host.Request("op.status", statusArgs);
        var replay = host.Request("model.create_level", createFloat, idempotencyKey: "slow-1", expectedDocumentId: FakeHost.DocId);
        var conflict = host.Request("model.create_level", new JsonObject { ["name"] = "SLOW", ["elevation_mm"] = 100 },
            idempotencyKey: "slow-1", expectedDocumentId: FakeHost.DocId);

        Assert.Equal("committed", (string?)s2["result"]!["status"]);
        Assert.Equal("SLOW", (string?)s2["result"]!["result"]!["name"]);
        Assert.True(replay["ok"]!.GetValue<bool>());
        Assert.True(replay["receipt"]!["replayed"]!.GetValue<bool>());
        Assert.Equal("IDEMPOTENCY_CONFLICT", (string?)conflict["error"]!["code"]);
    }

    [Fact]
    public void ProductionBuildRefusesTestAndExperimentalOps()
    {
        using var prodHost = new FakeHost(build: "production");
        var r1 = prodHost.Request("test.tag_param_updater", new JsonObject { ["enabled"] = false },
            idempotencyKey: "t1", expectedDocumentId: FakeHost.DocId);
        Assert.Equal("UNKNOWN_OPERATION", (string?)r1["error"]!["code"]);
        Assert.Contains("allowlist of this build (production)", (string?)r1["error"]!["message"]);

        var r2 = prodHost.Request("model.extend_rebar_assortment", new JsonObject(),
            idempotencyKey: "x", expectedDocumentId: FakeHost.DocId);
        Assert.Equal("UNKNOWN_OPERATION", (string?)r2["error"]!["code"]);

        using var testHost = new FakeHost(build: "test");
        var r3 = testHost.Request("test.tag_param_updater", new JsonObject());
        Assert.Equal("FakeHost does not implement test.tag_param_updater", (string?)r3["error"]!["message"]);
    }
}
