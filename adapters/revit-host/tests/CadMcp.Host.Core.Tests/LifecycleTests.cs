using System.Text.Json.Nodes;
using CadMcp.Host.Core;
using Xunit;

namespace CadMcp.Host.Core.Tests;

/// <summary>A write attempt whose behaviour each test scripts (no Revit).</summary>
internal sealed class FakeAttempt : IWriteAttempt
{
    public EffectLedger Effects { get; } = new();
    public Func<FakeAttempt, JsonNode?> Body = _ => new JsonObject { ["done"] = true };
    public bool ThrowOnReceipt;
    public int Runs;

    public JsonNode? Run() { Runs++; return Body(this); }

    public JsonObject Receipt(string status, JsonNode? result)
    {
        if (ThrowOnReceipt) throw new InvalidOperationException("receipt build failed");
        return new JsonObject { ["status"] = status, ["op"] = "model.test", ["result"] = result?.DeepClone() };
    }
}

/// <summary>AUD-006: receipt lifecycle — every exception closes the key with a proven status; nothing stays "pending".</summary>
public class WriteLifecycleTests
{
    private static string NewJournal() => Path.Combine(Path.GetTempPath(), "cadmcp-lifecycle-" + Guid.NewGuid().ToString("N") + ".jsonl");
    private static JsonObject Pending(string rid, string key) => new() { ["request_id"] = rid, ["idempotency_key"] = key, ["op"] = "model.test" };

    private static (ReceiptStore Store, string Journal) Started(string key = "k", string rid = "r1")
    {
        var journal = NewJournal();
        var s = new ReceiptStore(journal, pid: 10, processStart: "P", isAlive: (p, st) => p == 10 && st == "P");
        Assert.Equal(ReceiptStore.BeginOutcome.Started, s.Begin(key, "h1", Pending(rid, key), out _));
        Assert.True(s.IsLocallyInflight(key));
        return (s, journal);
    }

    private static string Status(JsonObject resp) => (string)resp["receipt"]!["status"]!;
    private static string Code(JsonObject resp) => (string)resp["error"]!["code"]!;

    [Fact]
    public void NonHostErrorBeforeAnyCommitIsRolledBackAndReleasesTheKey()
    {
        var (s, _) = Started();
        var a = new FakeAttempt { Body = _ => throw new InvalidOperationException("Revit API refused") };
        var resp = WriteLifecycle.Execute(s, "k", "r1", "h1", a);
        Assert.False((bool)resp["ok"]!);
        Assert.Equal(ErrorCodes.RevitApiError, Code(resp));
        Assert.Equal(ReceiptStatus.RolledBack, Status(resp));
        Assert.Equal("System.InvalidOperationException", (string?)resp["error"]!["details"]!["exception_type"]);
        Assert.False(s.IsLocallyInflight("k"));
        // never OPERATION_PENDING again in this process: the key replays its closed outcome
        Assert.Equal(ReceiptStore.BeginOutcome.Replay, s.Begin("k", "h1", Pending("r2", "k"), out var rec));
        Assert.Equal(ReceiptStatus.RolledBack, (string?)rec["status"]);
    }

    [Fact]
    public void ExceptionAfterACommittedUnitIsPartiallyCommitted()
    {
        var (s, _) = Started();
        var a = new FakeAttempt { Body = x => { x.Effects.Committed("create"); throw new NullReferenceException("after commit"); } };
        var resp = WriteLifecycle.Execute(s, "k", "r1", "h1", a);
        Assert.Equal(ReceiptStatus.PartiallyCommitted, Status(resp));
        Assert.False(s.IsLocallyInflight("k"));
        Assert.Equal(ReceiptStore.BeginOutcome.Replay, s.Begin("k", "h1", Pending("r2", "k"), out var rec));
        Assert.Equal(ReceiptStatus.PartiallyCommitted, (string?)rec["status"]);
    }

    [Fact]
    public void UnprovenRollbackIsOutcomeUnknownNeverRolledBack()
    {
        var (s, _) = Started();
        var a = new FakeAttempt { Body = x => { x.Effects.Unproven("group", "rollback threw"); throw new HostError(ErrorCodes.CascadeBlocked, "cascade"); } };
        var resp = WriteLifecycle.Execute(s, "k", "r1", "h1", a);
        Assert.Equal(ErrorCodes.CascadeBlocked, Code(resp));                 // the original error is kept
        Assert.Equal(ReceiptStatus.OutcomeUnknown, Status(resp));            // but the outcome is not claimed rolled back
    }

    [Fact]
    public void InterruptedExternalEffectIsOutcomeUnknown()
    {
        var (s, _) = Started();
        var a = new FakeAttempt { Body = x => { x.Effects.BeginExternal("save"); throw new IOException("disk full during save"); } };
        Assert.Equal(ReceiptStatus.OutcomeUnknown, Status(WriteLifecycle.Execute(s, "k", "r1", "h1", a)));
    }

    [Fact]
    public void HostErrorWithProvenRollbackIsRolledBack()
    {
        var (s, _) = Started();
        var a = new FakeAttempt { Body = x => { x.Effects.RolledBack("group"); throw new HostError(ErrorCodes.PostconditionFailed, "bad"); } };
        var resp = WriteLifecycle.Execute(s, "k", "r1", "h1", a);
        Assert.Equal(ErrorCodes.PostconditionFailed, Code(resp));
        Assert.Equal(ReceiptStatus.RolledBack, Status(resp));
    }

    [Fact]
    public void FaultBeforeRunNeverExecutesTheOperation()
    {
        var (s, _) = Started();
        var a = new FakeAttempt();
        var resp = WriteLifecycle.Execute(s, "k", "r1", "h1", a, fault: p => { if (p == FaultPoints.BeforeRun) throw new InvalidOperationException("injected"); });
        Assert.Equal(0, a.Runs);
        Assert.Equal(ReceiptStatus.RolledBack, Status(resp));
    }

    [Fact]
    public void CommittedReceiptWriteFailureKeepsTheIntentAndReconcilesLater()
    {
        var (s, journal) = Started();
        var a = new FakeAttempt { Body = x => { x.Effects.Committed("create"); return new JsonObject { ["id"] = 7 }; } };
        var resp = WriteLifecycle.Execute(s, "k", "r1", "h1", a, fault: p => { if (p == FaultPoints.ReceiptIo) throw new IOException("injected"); });
        Assert.Equal(ErrorCodes.ReceiptWriteFailed, Code(resp));
        Assert.True((bool)resp["error"]!["details"]!["committed"]!);
        Assert.False(s.IsLocallyInflight("k"));
        Assert.DoesNotContain("\"committed\"", File.ReadAllText(journal));          // the intent is still the last record
        Assert.Equal(ReceiptStore.BeginOutcome.InDoubt, s.Begin("k", "h1", Pending("r2", "k"), out var doubt));
        Assert.Equal("r1", (string?)doubt["request_id"]);
    }

    [Fact]
    public void FailedOperationReceiptWriteFailureReportsTheUnrecordedStatus()
    {
        var (s, _) = Started();
        s.AppendFault = r => (string?)r["status"] == ReceiptStatus.RolledBack ? new IOException("journal locked") : null;
        var a = new FakeAttempt { Body = _ => throw new ArgumentException("bad argument") };
        var resp = WriteLifecycle.Execute(s, "k", "r1", "h1", a);
        Assert.Equal(ErrorCodes.ReceiptWriteFailed, Code(resp));
        Assert.Equal(ReceiptStatus.RolledBack, (string?)resp["error"]!["details"]!["status"]);
        Assert.False((bool)resp["error"]!["details"]!["committed"]!);
        Assert.False(s.IsLocallyInflight("k"));
        s.AppendFault = null;
        Assert.Equal(ReceiptStore.BeginOutcome.InDoubt, s.Begin("k", "h1", Pending("r2", "k"), out _));
    }

    [Fact]
    public void ReceiptBuildFailureStillClosesTheKeyWithTheIntentHash()
    {
        var (s, _) = Started();
        var a = new FakeAttempt { ThrowOnReceipt = true };
        var resp = WriteLifecycle.Execute(s, "k", "r1", "h1", a);
        Assert.True((bool)resp["ok"]!);
        Assert.Equal(ReceiptStore.BeginOutcome.Replay, s.Begin("k", "h1", Pending("r2", "k"), out var rec));   // not a Conflict
        Assert.Equal(ReceiptStatus.Committed, (string?)rec["status"]);
        Assert.NotNull(rec["receipt_build_error"]);
    }

    [Fact]
    public void SuccessCommitsOnceAndReplaysWithoutReexecution()
    {
        var (s, _) = Started();
        var a = new FakeAttempt();
        Assert.True((bool)WriteLifecycle.Execute(s, "k", "r1", "h1", a)["ok"]!);
        Assert.Equal(ReceiptStore.BeginOutcome.Replay, s.Begin("k", "h1", Pending("r2", "k"), out var rec));
        Assert.Equal(ReceiptStatus.Committed, (string?)rec["status"]);
        Assert.Equal(1, a.Runs);
    }

    [Fact]
    public void OnlyTheHoldingRequestCanDropTheLocalMark()
    {
        var (s, _) = Started();
        s.Abandon("k", "someone-else");
        Assert.True(s.IsLocallyInflight("k"));
        Assert.Equal(ReceiptStore.BeginOutcome.Pending, s.Begin("k", "h1", Pending("r2", "k"), out _));
        s.Abandon("k", "r1");
        Assert.False(s.IsLocallyInflight("k"));
    }

    [Fact]
    public void LedgerStatusTable()
    {
        Assert.Equal(ReceiptStatus.RolledBack, new EffectLedger().StatusAfterFailure());
        var c = new EffectLedger(); c.Committed("a"); c.RolledBack("b");
        Assert.Equal(ReceiptStatus.PartiallyCommitted, c.StatusAfterFailure());
        var u = new EffectLedger(); u.Committed("a"); u.Unproven("b", "x");
        Assert.Equal(ReceiptStatus.OutcomeUnknown, u.StatusAfterFailure());
        var e = new EffectLedger(); e.BeginExternal("pdf"); e.EndExternal("pdf", applied: false);
        Assert.Equal(ReceiptStatus.RolledBack, e.StatusAfterFailure());
        var f = new EffectLedger(); f.BeginExternal("pdf"); f.EndExternal("pdf", applied: true);
        Assert.Equal(ReceiptStatus.PartiallyCommitted, f.StatusAfterFailure());
        Assert.Throws<InvalidOperationException>(() => new EffectLedger().EndExternal("save", true));
    }
}

/// <summary>AUD-014 + process restart: an in-doubt key is reconciled only by the operation's declared policy.</summary>
public class ReconciliationTests
{
    private static OpInfo Op(ReconcilePolicy p) => new("model.test", OpKind.Write, true, "test", p);
    private static JsonObject Pending(string rid, string key) => new() { ["request_id"] = rid, ["idempotency_key"] = key, ["document_fingerprint"] = "F" };

    /// <summary>Process A journals the intent and dies (no receipt); process B sees the key in doubt.</summary>
    private static (ReceiptStore B, JsonObject Doubt) Crashed()
    {
        var journal = Path.Combine(Path.GetTempPath(), "cadmcp-reconcile-" + Guid.NewGuid().ToString("N") + ".jsonl");
        var a = new ReceiptStore(journal, pid: 1, processStart: "A", isAlive: (_, _) => false);
        Assert.Equal(ReceiptStore.BeginOutcome.Started, a.Begin("k", "h1", Pending("rA", "k"), out _));
        var b = new ReceiptStore(journal, pid: 2, processStart: "B", isAlive: (_, _) => false);
        Assert.Equal(ReceiptStore.BeginOutcome.InDoubt, b.Begin("k", "h1", Pending("rB", "k"), out var doubt));
        return (b, doubt);
    }

    [Theory]
    [InlineData(ReconcilePolicy.CreateOnly, true, 2, ReconcileVerdict.RecoveredCommitted)]
    [InlineData(ReconcilePolicy.CreateOnly, true, 0, ReconcileVerdict.ProvenNotApplied)]
    [InlineData(ReconcilePolicy.RepeatSafe, true, 0, ReconcileVerdict.RepeatSafe)]
    [InlineData(ReconcilePolicy.RepeatSafe, true, 1, ReconcileVerdict.UnknownStampedNotCreateOnly)]
    [InlineData(ReconcilePolicy.Block, true, 0, ReconcileVerdict.UnknownModifying)]
    [InlineData(ReconcilePolicy.Block, true, 3, ReconcileVerdict.UnknownStampedNotCreateOnly)]
    [InlineData(ReconcilePolicy.None, true, 0, ReconcileVerdict.UnknownModifying)]
    [InlineData(ReconcilePolicy.CreateOnly, false, 0, ReconcileVerdict.UnknownOtherDocument)]
    [InlineData(ReconcilePolicy.CreateOnly, false, 5, ReconcileVerdict.UnknownOtherDocument)]
    public void DecisionTable(ReconcilePolicy policy, bool sameDoc, int stamped, ReconcileVerdict expected) =>
        Assert.Equal(expected, Reconciliation.Decide(policy, sameDoc, stamped));

    [Fact]
    public void CreateOnlyWithStampsRecoversCommitted()
    {
        var (b, doubt) = Crashed();
        var resp = Reconciliation.Run(b, Op(ReconcilePolicy.CreateOnly), "k", "rB", doubt, "h1", "F", rid => rid == "rA" ? new long[] { 42 } : []);
        Assert.NotNull(resp);
        Assert.True((bool)resp!["ok"]!);
        Assert.Equal(ReceiptStatus.RecoveredCommitted, (string?)resp["receipt"]!["status"]);
        Assert.Equal(ReceiptStore.BeginOutcome.Replay, b.Begin("k", "h1", Pending("rC", "k"), out _));
    }

    [Fact]
    public void CreateOnlyWithoutStampsIsProvenNotAppliedAndMayRunAfresh()
    {
        var (b, doubt) = Crashed();
        Assert.Null(Reconciliation.Run(b, Op(ReconcilePolicy.CreateOnly), "k", "rB", doubt, "h1", "F", _ => []));
        Assert.Equal(ReceiptStatus.AbandonedNotApplied, (string?)b.Find("rA", null)!["status"]);
        Assert.Equal(ReceiptStore.BeginOutcome.Started, b.Begin("k", "h1", Pending("rB", "k"), out _));
    }

    [Fact]
    public void RepeatSafeIsSupersededNotClaimedNotApplied()
    {
        var (b, doubt) = Crashed();
        Assert.Null(Reconciliation.Run(b, Op(ReconcilePolicy.RepeatSafe), "k", "rB", doubt, "h1", "F", _ => []));
        Assert.Equal(ReceiptStatus.SupersededRepeatSafe, (string?)b.Find("rA", null)!["status"]);
        Assert.Equal(ReceiptStore.BeginOutcome.Started, b.Begin("k", "h1", Pending("rB", "k"), out _));
    }

    [Fact]
    public void ModifyingOperationStaysBlockedAcrossRestarts()
    {
        var (b, doubt) = Crashed();
        var resp = Reconciliation.Run(b, Op(ReconcilePolicy.Block), "k", "rB", doubt, "h1", "F", _ => []);
        Assert.Equal(ErrorCodes.OutcomeUnknown, (string?)resp!["error"]!["code"]);
        Assert.Equal(ReceiptStore.BeginOutcome.Replay, b.Begin("k", "h1", Pending("rC", "k"), out var rec));   // never re-executed
        Assert.Equal(ReceiptStatus.OutcomeUnknown, (string?)rec["status"]);
    }

    [Fact]
    public void StampedModifyingOperationIsUnknownWithTheStampedIds()
    {
        var (b, doubt) = Crashed();
        var resp = Reconciliation.Run(b, Op(ReconcilePolicy.Block), "k", "rB", doubt, "h1", "F", _ => new long[] { 9, 3 });
        Assert.Equal(ErrorCodes.OutcomeUnknown, (string?)resp!["error"]!["code"]);
        Assert.Equal("[3,9]", resp["receipt"]!["element_ids"]!.ToJsonString());
    }

    [Fact]
    public void OtherDocumentNeverQueriesThisDocument()
    {
        var (b, doubt) = Crashed();
        var asked = false;
        var resp = Reconciliation.Run(b, Op(ReconcilePolicy.CreateOnly), "k", "rB", doubt, "h1", "OTHER", _ => { asked = true; return []; });
        Assert.False(asked);
        Assert.Equal(ErrorCodes.OutcomeUnknown, (string?)resp!["error"]!["code"]);
    }

    [Fact]
    public void UnwritableJournalDuringReconciliationExecutesNothing()
    {
        var (b, doubt) = Crashed();
        b.AppendFault = _ => new IOException("journal locked");
        var e = Assert.Throws<HostError>(() => Reconciliation.Run(b, Op(ReconcilePolicy.CreateOnly), "k", "rB", doubt, "h1", "F", _ => []));
        Assert.Equal(ErrorCodes.ReceiptWriteFailed, e.Code);
        Assert.True(e.Retryable);
        b.AppendFault = null;
        Assert.Equal(ReceiptStore.BeginOutcome.InDoubt, b.Begin("k", "h1", Pending("rB", "k"), out _));   // still in doubt, not started
    }
}

/// <summary>AUD-014: every write operation declares its reconcile policy; modifying operations never re-execute.</summary>
public class ReconcilePolicyCatalogTests
{
    private static readonly string[] CreateOnly =
    {
        "model.duplicate_material", "model.derive_rebar_bar_type", "model.create_level", "model.create_grid", "model.duplicate_family_type",
        "model.place_isolated_foundation", "model.create_rebar_set", "model.duplicate_floor_type", "model.place_structural_column",
        "view.create_plan", "view.create_section", "annot.dimension_faces", "annot.spot_elevation", "annot.tag", "annot.multi_rebar",
        "sheet.create", "sheet.place_view", "sheet.place_schedule", "sheet.place_views", "schedule.duplicate", "annot.dimension_rebar_extents",
        "model.create_floor", "model.place_beam", "model.create_stirrup_set", "view.create_drafting", "annot.place_detail_item", "annot.text_note",
    };

    [Fact]
    public void EveryWriteDeclaresAPolicyAndReadsDeclareNone()
    {
        foreach (var o in OperationCatalog.All)
        {
            if (o.Kind == OpKind.Write) Assert.True(o.Reconcile != ReconcilePolicy.None, o.Name + " has no reconcile policy");
            else Assert.Equal(ReconcilePolicy.None, o.Reconcile);
        }
    }

    [Fact]
    public void CreateOnlyAndRepeatSafeSetsAreExactlyTheVerifiedOnes()
    {
        Assert.Equal(CreateOnly.OrderBy(x => x, StringComparer.Ordinal),
            OperationCatalog.All.Where(o => o.Reconcile == ReconcilePolicy.CreateOnly).Select(o => o.Name).OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(new[] { "doc.save", "export.pdf" },
            OperationCatalog.All.Where(o => o.Reconcile == ReconcilePolicy.RepeatSafe).Select(o => o.Name).OrderBy(x => x, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("annot.adjust_dimension_text")]
    [InlineData("annot.place_tag_clear")]
    [InlineData("annot.set_mra_text_background")]
    [InlineData("model.bind_tag_parameters")]
    [InlineData("model.sync_tag_parameters")]
    [InlineData("schedule.copy_from_document")]
    public void ModifyingOrUnprovableOperationsBlock(string op) => Assert.Equal(ReconcilePolicy.Block, OperationCatalog.Get(op).Reconcile);

    [Fact]
    public void NoNameShapedModifierIsReexecutable()
    {
        string[] modifying = { ".set_", "adjust", "hide", "sync", "bind", "ungroup", "adopt", "probe", "clear", "extend", "test." };
        foreach (var o in OperationCatalog.All.Where(o => o.Reconcile is ReconcilePolicy.CreateOnly or ReconcilePolicy.RepeatSafe))
            Assert.DoesNotContain(modifying, m => o.Name.Contains(m, StringComparison.Ordinal));
    }

    [Fact]
    public void CatalogJsonExposesThePolicyOfWrites()
    {
        var j = OperationCatalog.ToJson().Select(n => n!.AsObject()).ToDictionary(o => (string)o["name"]!);
        Assert.Equal("Block", (string?)j["annot.place_tag_clear"]["reconcile"]);
        Assert.Equal("CreateOnly", (string?)j["annot.tag"]["reconcile"]);
        Assert.Null(j["element.get"]["reconcile"]);
    }
}
