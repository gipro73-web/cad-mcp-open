using System.Text.Json.Nodes;
using CadMcp.Host.Core;
using Xunit;

namespace CadMcp.Host.Core.Tests;

public class CanonicalJsonTests
{
    [Fact]
    public void KeyOrderAndIntegralNumbersDoNotChangeHash()
    {
        var a = JsonNode.Parse("{\"b\":1200.0,\"a\":{\"y\":2,\"x\":\"Ø12\"}}");
        var b = JsonNode.Parse("{\"a\":{\"x\":\"Ø12\",\"y\":2},\"b\":1200}");
        Assert.Equal(CanonicalJson.Serialize(a), CanonicalJson.Serialize(b));
        Assert.Equal(CanonicalJson.IntentHash("op", a, "doc"), CanonicalJson.IntentHash("op", b, "doc"));
    }

    [Fact]
    public void TargetAndValuesChangeHash()
    {
        var a = JsonNode.Parse("{\"w\":900}");
        var b = JsonNode.Parse("{\"w\":1250}");
        Assert.NotEqual(CanonicalJson.IntentHash("op", a, "doc"), CanonicalJson.IntentHash("op", b, "doc"));
        Assert.NotEqual(CanonicalJson.IntentHash("op", a, "doc1"), CanonicalJson.IntentHash("op", a, "doc2"));
        Assert.NotEqual(CanonicalJson.IntentHash("op1", a, "doc"), CanonicalJson.IntentHash("op2", a, "doc"));
    }
}

public class NameMatchTests
{
    private static readonly string[] Materials = { "ADSK_Бетон_Железобетон_В25", "ADSK_Бетон_В7.5", "A", "A" };

    [Fact]
    public void ExactCyrillicResolves() =>
        Assert.Equal("ADSK_Бетон_Железобетон_В25", NameMatch.ResolveExact(Materials, x => x, "ADSK_Бетон_Железобетон_В25", "Material"));

    [Fact]
    public void LatinLookalikeIsReportedNeverSubstituted()
    {
        var e = Assert.Throws<HostError>(() => NameMatch.ResolveExact(Materials, x => x, "ADSK_Бетон_Железобетон_B25", "Material"));
        Assert.Equal(ErrorCodes.AlphabetMismatch, e.Code);
    }

    [Fact]
    public void MissingAndEmptyAndAmbiguous()
    {
        Assert.Equal(ErrorCodes.NotFound, Assert.Throws<HostError>(() => NameMatch.ResolveExact(Materials, x => x, "А500С Ø12", "Bar")).Code);
        Assert.Equal(ErrorCodes.BadRequest, Assert.Throws<HostError>(() => NameMatch.ResolveExact(Materials, x => x, "", "Bar")).Code);
        Assert.Equal(ErrorCodes.Ambiguous, Assert.Throws<HostError>(() => NameMatch.ResolveExact(Materials, x => x, "A", "X")).Code);
    }

    [Fact]
    public void CaseDifferenceIsNotAMatch()
    {
        var e = Assert.Throws<HostError>(() => NameMatch.ResolveExact(new[] { "А500 Ø12" }, x => x, "а500 Ø12", "Bar"));
        Assert.Equal(ErrorCodes.AlphabetMismatch, e.Code);
    }
}

public class WritePolicyTests
{
    private static string Write(string json)
    {
        var p = Path.Combine(Path.GetTempPath(), "cadmcp-policy-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(p, json);
        return p;
    }

    [Fact]
    public void AbsentPolicyIsReadOnly()
    {
        var pol = WritePolicy.Load(Path.Combine(Path.GetTempPath(), "nope-" + Guid.NewGuid()));
        Assert.Equal(ErrorCodes.WriteNotApproved,
            Assert.Throws<HostError>(() => pol.Authorize("model.create_level", @"C:\x\a.rvt", "g", DateTimeOffset.UtcNow)).Code);
    }

    [WindowsFact]
    public void ScopeMatchesPathGuidOperationAndExpiry()
    {
        var path = Write("""
        {"schema":"cadmcp-host-policy-v1","write_enabled":true,"allowed_roots":["C:\\stand"],"scopes":[
          {"document_path":"C:\\stand\\QA.rvt","creation_guid":"abc","operations":["model.*","doc.save"],"expires_utc":"2099-01-01T00:00:00Z","approved_by":"operator"}]}
        """);
        var pol = WritePolicy.Load(path, TestPaths.Lexical);   // scope logic alone; the path identity: PathIdentityTests
        Assert.Equal("operator", pol.Authorize("model.create_level", @"c:\stand\qa.rvt", "ABC", DateTimeOffset.UtcNow).ApprovedBy);
        Assert.Throws<HostError>(() => pol.Authorize("export.pdf", @"C:\stand\QA.rvt", "abc", DateTimeOffset.UtcNow));
        Assert.Throws<HostError>(() => pol.Authorize("model.create_level", @"C:\stand\Other.rvt", "abc", DateTimeOffset.UtcNow));
        Assert.Throws<HostError>(() => pol.Authorize("model.create_level", @"C:\stand\QA.rvt", "zzz", DateTimeOffset.UtcNow));
        Assert.Throws<HostError>(() => pol.Authorize("model.create_level", @"C:\stand\QA.rvt", "abc", DateTimeOffset.Parse("2100-01-01Z")));
        Assert.Throws<HostError>(() => pol.Authorize("model.create_level", "", "abc", DateTimeOffset.UtcNow));
    }

    [Fact]
    public void DisabledOrInvalidPolicyIsReadOnly()
    {
        Assert.Throws<HostError>(() => WritePolicy.Load(Write("{\"schema\":\"cadmcp-host-policy-v1\",\"write_enabled\":false,\"scopes\":[]}"))
            .Authorize("model.x", @"C:\a.rvt", "", DateTimeOffset.UtcNow));
        Assert.NotNull(WritePolicy.Load(Write("not json")).LoadError);
    }

    [Fact]
    public void PolicyExpiryParsesInvariantlyUnderNonEnglishCulture()
    {
        var prev = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("ru-RU");
            var path = Write("""
            {"schema":"cadmcp-host-policy-v1","write_enabled":true,"allowed_roots":["/tmp/stand"],"scopes":[
              {"document_path":"/tmp/stand/QA.rvt","creation_guid":"abc","operations":["doc.save"],"expires_utc":"2099-06-15T12:30:45.1234567Z","approved_by":"operator"}]}
            """);
            var pol = WritePolicy.Load(path, TestPaths.Lexical);
            Assert.Null(pol.LoadError);
            Assert.Single(pol.Scopes);
            Assert.Equal(2099, pol.Scopes[0].ExpiresUtc.Year);
            Assert.Equal(TimeSpan.Zero, pol.Scopes[0].ExpiresUtc.Offset);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = prev;
        }
    }
}

public class ReceiptStoreTests
{
    private static JsonObject Pending(string rid, string key) => new() { ["request_id"] = rid, ["idempotency_key"] = key, ["status"] = "pending", ["intent_hash"] = "h1" };

    [Fact]
    public void ReplayConflictReleaseAndJournalReload()
    {
        var journal = Path.Combine(Path.GetTempPath(), "cadmcp-receipts-" + Guid.NewGuid().ToString("N") + ".jsonl");
        var s = new ReceiptStore(journal);
        Assert.Equal(ReceiptStore.BeginOutcome.Started, s.Begin("k", "h1", Pending("r1", "k"), out _));
        Assert.Equal(ReceiptStore.BeginOutcome.Pending, s.Begin("k", "h1", Pending("r2", "k"), out _));
        s.Complete(new JsonObject { ["request_id"] = "r1", ["idempotency_key"] = "k", ["status"] = "committed", ["intent_hash"] = "h1", ["result"] = 5 });
        Assert.Equal(ReceiptStore.BeginOutcome.Replay, s.Begin("k", "h1", Pending("r3", "k"), out var rep));
        Assert.Equal(5, (int)rep["result"]!);
        Assert.Equal(ReceiptStore.BeginOutcome.Conflict, s.Begin("k", "h2", Pending("r4", "k"), out _));

        var reloaded = new ReceiptStore(journal); // survives a host restart
        Assert.Equal(ReceiptStore.BeginOutcome.Replay, reloaded.Begin("k", "h1", Pending("r5", "k"), out _));

        Assert.Equal(ReceiptStore.BeginOutcome.Started, s.Begin("q", "h", Pending("r6", "q"), out _));
        s.Release("q", "r6");
        Assert.Equal(ReceiptStore.BeginOutcome.Started, s.Begin("q", "h", Pending("r7", "q"), out _));
    }
}

public class OperationCatalogTests
{
    [Fact]
    public void AllowlistHasNoDestructiveOrCodeExecutionOperations()
    {
        foreach (var o in OperationCatalog.All)
            Assert.DoesNotContain(o.Name.ToLowerInvariant(), new[] { "delete", "purge", "exec", "code", "script", "remove" }
                .Where(w => o.Name.Contains(w)));
        Assert.Equal(ErrorCodes.UnknownOperation, Assert.Throws<HostError>(() => OperationCatalog.Get("delete_element")).Code);
    }
}
