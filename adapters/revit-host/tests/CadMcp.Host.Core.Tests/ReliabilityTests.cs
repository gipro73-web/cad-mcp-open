using System.Text.Json.Nodes;
using CadMcp.Host.Core;
using Xunit;

namespace CadMcp.Host.Core.Tests;

/// <summary>Audit IA-04: write boundary — scopes need path AND creation GUID, documents must lie under allowed roots.</summary>
public class WriteBoundaryTests
{
    private static string Write(string json)
    {
        var p = Path.Combine(Path.GetTempPath(), "cadmcp-policy-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(p, json);
        return p;
    }

    private static JsonObject Policy(string docPath, string guid, bool withRoot)
    {
        var o = new JsonObject
        {
            ["schema"] = WritePolicy.Schema, ["write_enabled"] = true,
            ["scopes"] = new JsonArray(new JsonObject
            {
                ["document_path"] = docPath, ["creation_guid"] = guid, ["operations"] = new JsonArray("model.*"),
                ["expires_utc"] = "2099-01-01T00:00:00Z", ["approved_by"] = "operator",
            }),
        };
        if (withRoot) o["allowed_roots"] = new JsonArray(@"C:\stand");
        return o;
    }

    [Fact]
    public void ScopeWithoutCreationGuidAuthorizesNothing()
    {
        var pol = WritePolicy.Load(Write(Policy(@"C:\stand\QA.rvt", "", true).ToJsonString()), TestPaths.Lexical);
        Assert.Equal(ErrorCodes.WriteNotApproved,
            Assert.Throws<HostError>(() => pol.Authorize("model.create_level", @"C:\stand\QA.rvt", "abc", DateTimeOffset.UtcNow)).Code);
    }

    [WindowsFact]
    public void DocumentOutsideAllowedRootsIsRefusedEvenIfScoped()
    {
        var withRoot = WritePolicy.Load(Write(Policy(@"C:\customer\Project.rvt", "abc", true).ToJsonString()), TestPaths.Lexical);
        var noRoot = WritePolicy.Load(Write(Policy(@"C:\customer\Project.rvt", "abc", false).ToJsonString()), TestPaths.Lexical);
        Assert.Throws<HostError>(() => withRoot.Authorize("model.create_level", @"C:\customer\Project.rvt", "abc", DateTimeOffset.UtcNow));
        Assert.Throws<HostError>(() => noRoot.Authorize("model.create_level", @"C:\customer\Project.rvt", "abc", DateTimeOffset.UtcNow));
        var ok = WritePolicy.Load(Write(Policy(@"C:\stand\fixtures\QA.rvt", "abc", true).ToJsonString()), TestPaths.Lexical);
        Assert.Equal("operator", ok.Authorize("model.create_level", @"C:\stand\fixtures\QA.rvt", "ABC", DateTimeOffset.UtcNow).ApprovedBy);
    }

    [WindowsFact]
    public void AllowedRootIsComponentWiseNotPrefix()
    {
        Assert.False(WritePolicy.IsUnder(@"C:\standalone\x.rvt", @"C:\stand"));
        Assert.True(WritePolicy.IsUnder(@"C:\stand\fixtures\x.rvt", @"c:\STAND\"));
        Assert.False(WritePolicy.IsUnder(@"C:\stand\..\customer\x.rvt", @"C:\stand"));
    }
}

/// <summary>Audit IA-06: durable intents, crash in doubt, several Revit processes on one journal.</summary>
public class ReceiptRecoveryTests
{
    private static JsonObject Pending(string rid, string key) => new() { ["request_id"] = rid, ["idempotency_key"] = key, ["status"] = "pending", ["intent_hash"] = "h1" };
    private static string NewJournal() => Path.Combine(Path.GetTempPath(), "cadmcp-receipts-" + Guid.NewGuid().ToString("N") + ".jsonl");

    [Fact]
    public void IntentIsDurableAndACrashedOwnerLeavesTheKeyInDoubt()
    {
        var journal = NewJournal();
        var a = new ReceiptStore(journal, pid: 4242, processStart: "A", isAlive: (_, _) => false);
        Assert.Equal(ReceiptStore.BeginOutcome.Started, a.Begin("k", "h1", Pending("rA", "k"), out _));
        Assert.Contains("\"status\":\"pending\"", File.ReadAllText(journal));          // on disk before the transaction

        var b = new ReceiptStore(journal, pid: 77, processStart: "B", isAlive: (_, _) => false);
        Assert.Equal(ReceiptStore.BeginOutcome.InDoubt, b.Begin("k", "h1", Pending("rB", "k"), out var doubt));
        Assert.Equal("rA", (string?)doubt["request_id"]);
        Assert.Equal(4242, (int?)doubt["owner_pid"]);
        Assert.Equal(ReceiptStore.BeginOutcome.Conflict, b.Begin("k", "other", Pending("rC", "k"), out _));

        b.Complete(new JsonObject { ["request_id"] = "rA", ["idempotency_key"] = "k", ["status"] = "recovered_committed", ["intent_hash"] = "h1" });
        Assert.Equal(ReceiptStore.BeginOutcome.Replay, new ReceiptStore(journal).Begin("k", "h1", Pending("rD", "k"), out var rec));
        Assert.Equal("recovered_committed", (string?)rec["status"]);
    }

    [Fact]
    public void SecondProcessSeesIntentsAndReceiptsOfTheFirst()
    {
        var journal = NewJournal();
        var a = new ReceiptStore(journal, pid: 1, processStart: "A", isAlive: (p, _) => p == 1);
        var b = new ReceiptStore(journal, pid: 2, processStart: "B", isAlive: (p, _) => p == 1);
        Assert.Equal(ReceiptStore.BeginOutcome.Started, a.Begin("k", "h1", Pending("r1", "k"), out _));
        Assert.Equal(ReceiptStore.BeginOutcome.Pending, b.Begin("k", "h1", Pending("r2", "k"), out _));
        a.Complete(new JsonObject { ["request_id"] = "r1", ["idempotency_key"] = "k", ["status"] = "committed", ["intent_hash"] = "h1" });
        Assert.Equal(ReceiptStore.BeginOutcome.Replay, b.Begin("k", "h1", Pending("r3", "k"), out _));   // no duplicate in B
        Assert.NotNull(b.Find("r1", null));
    }

    [Fact]
    public void ConcurrentWritersNeverLoseOrDuplicateKeys()
    {
        var journal = NewJournal();
        var stores = Enumerable.Range(0, 4).Select(i => new ReceiptStore(journal, pid: 100 + i, processStart: "S" + i, isAlive: (_, _) => true)).ToArray();
        var started = 0;
        Parallel.For(0, 200, i =>
        {
            var s = stores[i % stores.Length];
            var key = "key-" + (i % 50);
            if (s.Begin(key, "h1", Pending("r" + i, key), out _) == ReceiptStore.BeginOutcome.Started) Interlocked.Increment(ref started);
        });
        Assert.Equal(50, started);          // each key started exactly once across "processes"
    }

    [Fact]
    public void SameProcessNotExecutingAnymoreIsInDoubt()
    {
        var s = new ReceiptStore(NewJournal());
        Assert.Equal(ReceiptStore.BeginOutcome.Started, s.Begin("k", "h1", Pending("r1", "k"), out _));
        s.Abandon("k", "r1");
        Assert.Equal(ReceiptStore.BeginOutcome.InDoubt, s.Begin("k", "h1", Pending("r2", "k"), out _));
    }

    [Fact]
    public void TornLastLineIsIgnored()
    {
        var journal = NewJournal();
        var s = new ReceiptStore(journal);
        s.Begin("k", "h1", Pending("r1", "k"), out _);
        s.Complete(new JsonObject { ["request_id"] = "r1", ["idempotency_key"] = "k", ["status"] = "committed", ["intent_hash"] = "h1" });
        File.AppendAllText(journal, "{\"request_id\":\"r9\",\"idempot");
        var t = new ReceiptStore(journal);
        Assert.Equal(ReceiptStore.BeginOutcome.Replay, t.Begin("k", "h1", Pending("r2", "k"), out _));
        Assert.Equal(ReceiptStore.BeginOutcome.Started, t.Begin("n", "h", Pending("r3", "n"), out _));
    }
}
