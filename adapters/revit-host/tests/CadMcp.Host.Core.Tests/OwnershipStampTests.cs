using System.Text.Json.Nodes;
using CadMcp.Host.Core;
using Xunit;

namespace CadMcp.Host.Core.Tests;

/// <summary>ADR-S2-3 (S1-L4, owner decision 04.12.2026): identity-bound stamps v4, legacy stamps protected, task areas.</summary>
public class OwnershipStampTests
{
    private const string Owner = "cad-mcp-core/revit-host";
    private const string Uid = "1b2c3d4e-0000-4000-8000-000000000001-0004d2f1";
    private const string Hash = "ab12";

    [Fact]
    public void V4StampIsBoundToTheElementItWasWrittenFor()
    {
        var stored = OwnershipStamp.Format(Uid, Hash);
        Assert.Equal("v4|" + Uid + "|" + Hash, stored);
        Assert.Equal(StampKind.Verified, OwnershipStamp.Classify(Owner, stored, Owner, Uid));
        Assert.True(OwnershipStamp.Matches(StampKind.Verified, stored, Hash));
        Assert.False(OwnershipStamp.Matches(StampKind.Verified, stored, "ff00"));   // manual edit: verified but stale
    }

    [Fact]
    public void CopyAtTheSamePlaceIsNotOwnership()
    {
        // a copy has the same user-controllable state (same digest) but another UniqueId: S1-L4
        var stored = OwnershipStamp.Format(Uid, Hash);
        var kind = OwnershipStamp.Classify(Owner, stored, Owner, "99999999-0000-4000-8000-000000000002-0004d2f2");
        Assert.Equal(StampKind.Copied, kind);
        Assert.False(OwnershipStamp.Matches(kind, stored, Hash));
    }

    [Theory]
    [InlineData("0f3c9a")]                       // v3: bare sha-256 hex
    [InlineData("")]
    [InlineData(null)]
    [InlineData("v4|")]                          // malformed v4
    [InlineData("v4|onlyuid")]
    [InlineData("v4|uid|")]
    public void LegacyOrMalformedStampsAreProtected(string? stored)
    {
        var kind = OwnershipStamp.Classify(Owner, stored, Owner, Uid);
        Assert.Equal(StampKind.Legacy, kind);
        Assert.False(OwnershipStamp.Matches(kind, stored, "0f3c9a"));
    }

    [Fact]
    public void ForeignOwnerIsNoStamp()
    {
        Assert.Equal(StampKind.None, OwnershipStamp.Classify("other-addin", OwnershipStamp.Format(Uid, Hash), Owner, Uid));
        Assert.Equal(StampKind.None, OwnershipStamp.Classify(null, null, Owner, Uid));
        Assert.Throws<ArgumentException>(() => OwnershipStamp.Format("a|b", Hash));
    }

    [Fact]
    public void TaskAreaByHostAndCategory()
    {
        var a = TaskArea.Parse(JsonNode.Parse("""{"description":"slab 1 reinforcement","host_ids":[100],"categories":["OST_Rebar"],"element_ids":[7]}"""))!;
        Assert.True(a.Contains(500, 100, "OST_Rebar"));           // engineer's bar in the slab
        Assert.False(a.Contains(501, 100, "OST_RebarTags"));      // other category on the same host
        Assert.False(a.Contains(502, 101, "OST_Rebar"));          // bar of another slab
        Assert.False(a.Contains(100, null, "OST_Floors"));        // the slab itself is not listed
        Assert.True(a.Contains(7, null, null));                   // listed explicitly
        Assert.Equal("slab 1 reinforcement", (string?)a.Summary()["description"]);
    }

    [Fact]
    public void TaskAreaSummaryStatesTheFullHostCount()   // AUD-032 (S4): a shortened list always carries its count
    {
        var small = new TaskArea(Array.Empty<long>(), new long[] { 3, 1, 2 }, Array.Empty<string>(), "three").Summary();
        Assert.Equal(3, (int?)small["host_ids_count"]);
        Assert.False((bool?)small["host_ids_truncated"]);
        Assert.Equal(new long[] { 1, 2, 3 }, small["host_ids"]!.AsArray().Select(x => (long)x!).ToArray());
        var big = new TaskArea(Array.Empty<long>(), Enumerable.Range(1, 120).Select(i => (long)i), Array.Empty<string>(), "many").Summary();
        Assert.Equal(120, (int?)big["host_ids_count"]);
        Assert.True((bool?)big["host_ids_truncated"]);
        Assert.Equal(50, big["host_ids"]!.AsArray().Count);
    }

    [Fact]
    public void TaskAreaByHostOnlyOrCategoryOnly()
    {
        var host = TaskArea.Parse(JsonNode.Parse("""{"host_ids":[100]}"""))!;
        Assert.True(host.Contains(500, 100, "OST_Rebar") && host.Contains(501, 100, "OST_RebarTags"));
        Assert.False(host.Contains(502, null, "OST_Rebar"));
        var cat = TaskArea.Parse(JsonNode.Parse("""{"categories":["OST_Rebar"]}"""))!;
        Assert.True(cat.Contains(1, null, "OST_Rebar") && cat.Contains(2, 55, "OST_Rebar"));
        Assert.False(cat.Contains(3, null, "OST_Floors") || cat.Contains(4, null, null));
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"description":"nothing listed"}""")]
    [InlineData("""{"categories":["Rebar"]}""")]
    [InlineData("""{"categories":["OST_Re bar"]}""")]
    [InlineData("""{"element_ids":[0]}""")]
    [InlineData("""[]""")]
    public void InvalidTaskAreaIsRefused(string json) => Assert.Throws<FormatException>(() => TaskArea.Parse(JsonNode.Parse(json)));

    [WindowsFact]
    public void PolicyScopeCarriesItsTaskAreaAndAnInvalidAreaMakesThePolicyReadOnly()
    {
        static string Write(string json)
        {
            var p = Path.Combine(Path.GetTempPath(), "cadmcp-policy-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(p, json);
            return p;
        }
        var ok = WritePolicy.Load(Write("""
        {"schema":"cadmcp-host-policy-v1","write_enabled":true,"allowed_roots":["C:\\stand"],"scopes":[
          {"document_path":"C:\\stand\\QA.rvt","creation_guid":"abc","operations":["model.*"],"expires_utc":"2099-01-01T00:00:00Z",
           "approved_by":"operator","task_area":{"host_ids":[100],"categories":["OST_Rebar"]}},
          {"document_path":"C:\\stand\\QB.rvt","creation_guid":"abd","operations":["model.*"],"expires_utc":"2099-01-01T00:00:00Z"}]}
        """), TestPaths.Lexical);
        Assert.Null(ok.LoadError);
        Assert.True(ok.Authorize("model.set_instance_params", @"C:\stand\QA.rvt", "abc", DateTimeOffset.UtcNow).Area!.Contains(5, 100, "OST_Rebar"));
        Assert.Null(ok.Authorize("model.set_instance_params", @"C:\stand\QB.rvt", "abd", DateTimeOffset.UtcNow).Area);
        Assert.Equal(1, (int?)ok.Summary()["task_areas"]);
        var bad = WritePolicy.Load(Write("""
        {"schema":"cadmcp-host-policy-v1","write_enabled":true,"allowed_roots":["C:\\stand"],"scopes":[
          {"document_path":"C:\\stand\\QA.rvt","creation_guid":"abc","operations":["model.*"],"expires_utc":"2099-01-01T00:00:00Z","task_area":{}}]}
        """));
        Assert.NotNull(bad.LoadError);
        Assert.Throws<HostError>(() => bad.Authorize("model.set_instance_params", @"C:\stand\QA.rvt", "abc", DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData(ReconcilePolicy.CreateOnly, 0, 2, ReconcileVerdict.UnknownUnverifiedStamps)]   // only copies / legacy stamps
    [InlineData(ReconcilePolicy.CreateOnly, 1, 2, ReconcileVerdict.RecoveredCommitted)]        // the request's own element exists
    [InlineData(ReconcilePolicy.RepeatSafe, 0, 1, ReconcileVerdict.UnknownUnverifiedStamps)]
    [InlineData(ReconcilePolicy.Block, 0, 1, ReconcileVerdict.UnknownUnverifiedStamps)]
    [InlineData(ReconcilePolicy.CreateOnly, 0, 0, ReconcileVerdict.ProvenNotApplied)]
    public void CopiedOrLegacyStampsProveNothing(ReconcilePolicy policy, int verified, int unverified, ReconcileVerdict expected) =>
        Assert.Equal(expected, Reconciliation.Decide(policy, true, verified, unverified));

    /// <summary>POST-STAB-FIX-01 (REAUD-001): the vectors shared with the independent collector and the validator
    /// (tests/vectors/ownership_stamp_v4.json); the Python tests run the same file against their re-implementations.</summary>
    [Fact]
    public void SharedVectors()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "tests", "vectors", "ownership_stamp_v4.json"))) dir = dir.Parent;
        Assert.True(dir != null, "tests/vectors/ownership_stamp_v4.json not found above " + AppContext.BaseDirectory);
        var doc = JsonNode.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "tests", "vectors", "ownership_stamp_v4.json")))!;
        var expectedOwner = (string)doc["expected_owner"]!;
        Assert.Equal(Owner, expectedOwner);
        var cases = doc["cases"]!.AsArray();
        Assert.True(cases.Count >= 20);
        foreach (var c in cases)
        {
            var kind = OwnershipStamp.Classify((string?)c!["owner"], (string?)c["digest"], expectedOwner, (string)c["unique_id"]!);
            Assert.True(OwnershipStamp.Name(kind) == (string?)c["kind"], $"{(string?)c["id"]}: {OwnershipStamp.Name(kind)} != {(string?)c["kind"]}");
        }
    }

    [Fact]
    public void InDoubtCreateOnlyWithOnlyACopyBlocks()
    {
        var journal = Path.Combine(Path.GetTempPath(), "cadmcp-reconcile-" + Guid.NewGuid().ToString("N") + ".jsonl");
        JsonObject Pending(string rid) => new() { ["request_id"] = rid, ["idempotency_key"] = "k", ["document_fingerprint"] = "F" };
        var a = new ReceiptStore(journal, pid: 1, processStart: "A", isAlive: (_, _) => false);
        Assert.Equal(ReceiptStore.BeginOutcome.Started, a.Begin("k", "h1", Pending("rA"), out _));
        var b = new ReceiptStore(journal, pid: 2, processStart: "B", isAlive: (_, _) => false);
        Assert.Equal(ReceiptStore.BeginOutcome.InDoubt, b.Begin("k", "h1", Pending("rB"), out var doubt));
        var op = new OpInfo("model.create_level", OpKind.Write, true, "t", ReconcilePolicy.CreateOnly);
        var resp = Reconciliation.Run(b, op, "k", "rB", doubt, "h1", "F", _ => new StampedElements(Array.Empty<long>(), new long[] { 77 }));
        Assert.NotNull(resp);
        Assert.False((bool)resp!["ok"]!);
        Assert.Equal(ErrorCodes.OutcomeUnknown, (string?)resp["error"]!["code"]);
        Assert.Equal(ReceiptStatus.OutcomeUnknown, (string?)resp["receipt"]!["status"]);
        Assert.Equal(77, (long)resp["receipt"]!["unverified_stamp_element_ids"]![0]!);
        Assert.Equal("UnknownUnverifiedStamps", (string?)resp["receipt"]!["reconcile_verdict"]);
    }
}
