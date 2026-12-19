using System.Text.Json.Nodes;
using CadMcp.Host.Core;
using Xunit;

namespace CadMcp.Host.Core.Tests;

/// <summary>STABILIZATION-01 S1 AUD-003/010: provenance of derived tag parameter values (no Revit needed).</summary>
public class TagValuePolicyTests
{
    private static readonly TagValue E = TagValue.Empty;
    private static TagValue V(double d) => TagValue.Of(d);

    [Fact]
    public void Equal_to_native_is_unchanged_whatever_the_history()
    {
        Assert.Equal(TagDecision.Unchanged, TagValuePolicy.Decide(V(1), V(1), null, false, false));
        Assert.Equal(TagDecision.Unchanged, TagValuePolicy.Decide(V(1), V(1 + 5e-10), V(7), true, false));
        Assert.Equal(TagDecision.Unchanged, TagValuePolicy.Decide(E, E, null, false, false));
    }

    [Fact]
    public void Native_change_with_the_value_the_host_wrote_last_is_written()
    {
        // the bar layout changed: the stored value is still exactly what the host wrote before
        Assert.Equal(TagDecision.Write, TagValuePolicy.Decide(V(0.82), V(0.65), V(0.82), false, false));
        // a native value disappeared (single bar): clear
        Assert.Equal(TagDecision.Write, TagValuePolicy.Decide(V(0.82), E, V(0.82), false, false));
    }

    [Fact]
    public void Edit_without_scope_or_with_the_add_in_unloaded_is_a_manual_edit()
    {
        // the engineer typed 999 while nobody recorded it: differs from the host's last write -> kept
        Assert.Equal(TagDecision.KeepManualEdit, TagValuePolicy.Decide(V(3.27), V(0.82), V(0.82), false, false));
        // ... even when the native value changed at the same time
        Assert.Equal(TagDecision.KeepManualEdit, TagValuePolicy.Decide(V(3.27), V(0.65), V(0.82), false, false));
    }

    [Fact]
    public void Manual_clear_of_a_host_write_is_kept_policy_A()
    {
        // POST-STAB-FIX-01 REAUD-004 (owner decision, policy A; replaces the S1 rule "an empty value is always written",
        // ADR-S1-5): the engineer cleared a value the host wrote while nothing recorded it (add-in unloaded, updater
        // suspended, no write scope) -> a manual edit, kept. The S1 checkpoint case (binding removed and re-created by the
        // host) is covered by the ledger being forgotten on re-creation: see the lifecycle test below.
        Assert.Equal(TagDecision.KeepManualEdit, TagValuePolicy.Decide(E, V(0.82), V(0.82), false, false));
        Assert.Equal(TagDecision.KeepManualEdit, TagValuePolicy.Decide(E, V(0.65), V(0.82), false, false));   // native changed too
        Assert.Equal(TagDecision.KeepManualEdit, TagValuePolicy.Decide(TagValue.OfText(""), TagValue.OfText("Ø12"), TagValue.OfText("Ø12"), false, false));
        // a cleared value the updater recorded as a direct edit stays an override until reset_overrides
        Assert.Equal(TagDecision.KeepOverride, TagValuePolicy.Decide(E, V(0.82), V(0.82), true, false));
        Assert.Equal(TagDecision.Write, TagValuePolicy.Decide(E, V(0.82), V(0.82), true, true));
        Assert.Equal(TagDecision.Write, TagValuePolicy.Decide(E, V(0.82), V(0.82), false, true));
        Assert.True(TagValuePolicy.IsManualClear(E, V(0.82)));
        Assert.False(TagValuePolicy.IsManualClear(E, null));
        Assert.False(TagValuePolicy.IsManualClear(V(0.82), V(0.65)));
    }

    [Fact]
    public void Empty_value_without_a_ledger_record_is_filled()
    {
        // newly bound parameter, map migrated from schema /2, binding re-created or re-bound by the host (ledger forgotten),
        // a value the host cleared itself (the ledger keeps no empty values)
        Assert.Equal(TagDecision.Write, TagValuePolicy.Decide(E, V(0.82), null, false, false));
        Assert.Equal(TagDecision.Write, TagValuePolicy.Decide(E, TagValue.OfText("Ø12"), null, false, false));
        // zero, false (0) and text are values, not absence
        Assert.Equal(TagDecision.KeepManualEdit, TagValuePolicy.Decide(V(0), V(0.82), V(0.82), false, false));
        Assert.Equal(TagDecision.KeepUnknownProvenance, TagValuePolicy.Decide(V(0), V(1), null, false, false));
        Assert.Equal(TagDecision.Unchanged, TagValuePolicy.Decide(V(0), V(0), null, false, false));
        Assert.False(V(0).Same(E));
    }

    [Fact]
    public void Unknown_history_is_not_a_permission_to_overwrite()
    {
        // migrated map (no ledger) or a copied element: a non-empty value that differs is kept
        Assert.Equal(TagDecision.KeepUnknownProvenance, TagValuePolicy.Decide(V(3.27), V(0.82), null, false, false));
        Assert.Equal(TagDecision.KeepUnknownProvenance, TagValuePolicy.Decide(TagValue.OfText("x"), E, null, false, false));
        // an empty value destroys nothing: filled
        Assert.Equal(TagDecision.Write, TagValuePolicy.Decide(E, V(0.82), null, false, false));
    }

    [Fact]
    public void Recorded_override_is_kept_and_reset_is_explicit()
    {
        Assert.Equal(TagDecision.KeepOverride, TagValuePolicy.Decide(V(3.27), V(0.82), V(0.82), true, false));
        Assert.Equal(TagDecision.KeepOverride, TagValuePolicy.Decide(V(3.27), V(0.82), null, true, false));
        Assert.Equal(TagDecision.Write, TagValuePolicy.Decide(V(3.27), V(0.82), V(0.82), true, true));
        Assert.Equal(TagDecision.Write, TagValuePolicy.Decide(V(3.27), V(0.82), null, false, true));
    }

    [Fact]
    public void Numerical_tolerance_is_in_internal_units()
    {
        Assert.True(V(1).Same(V(1 + TagValuePolicy.Tolerance / 2)));
        Assert.False(V(1).Same(V(1 + 1e-6)));
        Assert.False(V(1).Same(TagValue.OfText("1")));
        Assert.True(TagValue.OfText("").Same(E));
    }

    [Fact]
    public void Ledger_after_each_decision()
    {
        Assert.Equal(V(1), TagValuePolicy.LedgerAfter(TagDecision.Unchanged, V(1), V(1), null, false));
        Assert.Null(TagValuePolicy.LedgerAfter(TagDecision.Unchanged, E, E, V(2), false));
        Assert.Equal(V(5), TagValuePolicy.LedgerAfter(TagDecision.Write, V(1), V(5), V(1), true));
        Assert.Null(TagValuePolicy.LedgerAfter(TagDecision.Write, V(1), E, V(1), true));
        Assert.Equal(V(1), TagValuePolicy.LedgerAfter(TagDecision.Write, V(1), V(5), V(1), false));   // failed write: unchanged
        Assert.Equal(V(1), TagValuePolicy.LedgerAfter(TagDecision.KeepManualEdit, V(9), V(5), V(1), false));
        Assert.Null(TagValuePolicy.LedgerAfter(TagDecision.KeepUnknownProvenance, V(9), V(5), null, false));
    }
}

/// <summary>
/// POST-STAB-FIX-01 REAUD-004 (policy A): the ledger lifecycle across the regression list of the task. <see cref="Sim"/>
/// re-states, without Revit, what TagParamCompute.ApplyOne does in write mode with the decision (ledger update after
/// Unchanged / Write, an override recorded for KeepManualEdit, overrides dropped by reset) and what the updater does on a
/// direct edit (override "updater_direct_edit"); bind / rebind call TagWriteLedger.Forget for the GUID. The Revit code
/// itself is checked live (F6).
/// </summary>
public class TagLedgerLifecycleTests
{
    private static readonly Guid G = Guid.Parse("5d7cb726-ac59-4f05-a902-8fdffa796d15");
    private static readonly TagValue E = TagValue.Empty;
    private static TagValue V(double d) => TagValue.Of(d);

    private sealed class Sim
    {
        public TagWriteLedger Ledger = new();
        public HashSet<long> Overrides = new();
        public Dictionary<long, TagValue> Stored = new();

        public TagDecision Sync(long id, TagValue expected, bool reset = false)
        {
            if (reset) Overrides.Clear();                      // Sync: reset_overrides drops every override first
            var cur = Stored.GetValueOrDefault(id);
            var last = Ledger.Get(G, id);
            var d = TagValuePolicy.Decide(cur, expected, last, Overrides.Contains(id), reset);
            switch (d)
            {
                case TagDecision.Unchanged:
                    Ledger.Put(G, id, TagValuePolicy.LedgerAfter(d, cur, expected, last, false));
                    break;
                case TagDecision.KeepManualEdit:
                    Overrides.Add(id);                          // "differs_from_last_host_write"
                    break;
                case TagDecision.Write:
                    Stored[id] = expected;
                    Ledger.Put(G, id, TagValuePolicy.LedgerAfter(d, cur, expected, last, true));
                    break;
            }
            return d;
        }

        public void OnlineEdit(long id, TagValue v) { Stored[id] = v; Overrides.Add(id); }   // updater_direct_edit
        public void OfflineEdit(long id, TagValue v) => Stored[id] = v;                      // nothing recorded

        /// <summary>Saved and reopened (the ledger's own JSON), or the state an Undo returns to (one transaction).</summary>
        public Sim Copy() => new()
        {
            Ledger = TagWriteLedger.FromJson(JsonNode.Parse(Ledger.ToJson().ToJsonString())),
            Overrides = new HashSet<long>(Overrides),
            Stored = new Dictionary<long, TagValue>(Stored),
        };
    }

    [Fact]
    public void Offline_clear_is_kept_across_repeat_syncs_reopen_and_native_changes_until_reset()
    {
        var s = new Sim();
        Assert.Equal(TagDecision.Write, s.Sync(1, V(0.82)));                 // first sync: empty, no record -> filled
        s.OfflineEdit(1, E);                                                  // add-in unloaded: the engineer clears it
        Assert.Equal(TagDecision.KeepManualEdit, s.Sync(1, V(0.82)));
        Assert.True(s.Stored[1].Same(E) && s.Overrides.Contains(1));
        Assert.Equal(TagDecision.KeepOverride, s.Sync(1, V(0.82)));          // repeat sync
        var r = s.Copy();                                                     // saved and reopened
        Assert.Equal(TagDecision.KeepOverride, r.Sync(1, V(0.65)));          // the native value changed
        Assert.True(r.Stored[1].Same(E));
        Assert.Equal(TagDecision.Write, r.Sync(1, V(0.65), reset: true));    // explicit reset_overrides only
        Assert.True(r.Stored[1].Same(V(0.65)) && r.Overrides.Count == 0 && r.Ledger.Get(G, 1)!.Value.Same(V(0.65)));
    }

    [Fact]
    public void Offline_clear_found_before_any_sync_after_reopen()
    {
        var s = new Sim();
        s.Sync(1, V(0.82));
        var r = s.Copy();                                                     // saved; reopened without the add-in
        r.OfflineEdit(1, E);
        var r2 = r.Copy();                                                    // saved again; reopened with the add-in
        Assert.Equal(TagDecision.KeepManualEdit, r2.Sync(1, V(0.82)));
    }

    [Fact]
    public void Online_clear_is_an_override_and_prior_nonempty_edits_are_unchanged()
    {
        var s = new Sim();
        s.Sync(1, V(0.82));
        s.Sync(2, V(0.82));
        s.OnlineEdit(1, E);                                                   // updater saw the direct edit
        Assert.Equal(TagDecision.KeepOverride, s.Sync(1, V(0.82)));
        s.OfflineEdit(2, V(3.27));                                            // offline edit to another value
        Assert.Equal(TagDecision.KeepManualEdit, s.Sync(2, V(0.82)));
        Assert.Equal(TagDecision.KeepOverride, s.Sync(2, V(0.65)));
        Assert.True(s.Stored[2].Same(V(3.27)));
    }

    [Fact]
    public void New_binding_migration_and_host_recreated_binding_fill_empty_values()
    {
        var s = new Sim();
        Assert.Equal(TagDecision.Write, s.Sync(1, V(0.82)));                 // newly bound blank
        var migrated = new Sim { Stored = new() { [2] = E, [3] = V(3.27) } };  // schema /2 map: the ledger starts empty
        Assert.Equal(TagDecision.Write, migrated.Sync(2, V(0.82)));
        Assert.Equal(TagDecision.KeepUnknownProvenance, migrated.Sync(3, V(0.82)));   // a value of unknown history is kept
        // the binding is removed and the host re-creates it (model.bind_tag_parameters "binding_recreated") or re-binds it
        // (RebindWhereClearImpossible): the values went with the binding, the GUID's ledger and overrides are forgotten
        s.Sync(4, V(0.5));
        s.Stored[1] = E;
        s.Stored[4] = E;
        s.Ledger.Forget(G);
        s.Overrides.Clear();
        Assert.Equal(TagDecision.Write, s.Sync(1, V(0.82)));
        Assert.Equal(TagDecision.Write, s.Sync(4, V(0.5)));
        Assert.True(s.Stored[1].Same(V(0.82)) && s.Stored[4].Same(V(0.5)));
    }

    [Fact]
    public void Binding_removed_and_added_again_outside_the_host_is_kept_as_manual_clears()
    {
        // documented limitation of policy A: without the host re-creating the binding the ledger still holds the writes;
        // every empty value looks like a manual clear -> kept and reported (nothing is lost; resolution is explicit)
        var s = new Sim();
        s.Sync(1, V(0.82));
        s.Sync(2, V(0.5));
        s.OfflineEdit(1, E);
        s.OfflineEdit(2, E);
        Assert.Equal(TagDecision.KeepManualEdit, s.Sync(1, V(0.82)));
        Assert.Equal(TagDecision.KeepManualEdit, s.Sync(2, V(0.5)));
        Assert.Equal(TagDecision.Write, s.Sync(1, V(0.82), reset: true));
    }

    [Fact]
    public void Host_clear_then_native_value_again_is_filled_not_a_manual_clear()
    {
        var s = new Sim();
        s.Sync(1, V(0.82));
        Assert.Equal(TagDecision.Write, s.Sync(1, E));                       // native value disappeared: the host clears
        Assert.Null(s.Ledger.Get(G, 1));
        Assert.Equal(TagDecision.Write, s.Sync(1, V(0.65)));                 // and fills it again later
    }

    [Fact]
    public void Undo_and_redo_restore_values_ledger_and_overrides_together()
    {
        var s = new Sim();
        s.Sync(1, V(0.82));
        s.OfflineEdit(1, E);
        var before = s.Copy();                                                // the state Undo returns to
        Assert.Equal(TagDecision.KeepManualEdit, s.Sync(1, V(0.82)));
        var undone = before.Copy();
        Assert.DoesNotContain(1L, undone.Overrides);
        Assert.Equal(TagDecision.KeepManualEdit, undone.Sync(1, V(0.82)));   // same decision again (redo)
        Assert.True(undone.Stored[1].Same(E));
    }
}

public class TagWriteLedgerTests
{
    private static readonly Guid G1 = Guid.Parse("5d7cb726-ac59-4f05-a902-8fdffa796d15");
    private static readonly Guid G2 = Guid.Parse("9b679ab7-ea2e-49ce-90ab-0549d5aa36ff");

    [Fact]
    public void Round_trip_keeps_numbers_exactly_and_text()
    {
        var l = new TagWriteLedger();
        l.Put(G1, 827689, TagValue.Of(0.21872265966754156));
        l.Put(G2, 500, TagValue.OfText("Ø12"));
        Assert.True(l.Changed);
        var back = TagWriteLedger.FromJson(JsonNode.Parse(l.ToJson().ToJsonString()));
        Assert.Equal(0.21872265966754156, back.Get(G1, 827689)!.Value.Number);
        Assert.Equal("Ø12", back.Get(G2, 500)!.Value.Text);
        Assert.False(back.Changed);
        Assert.Equal(2, back.Count);
    }

    [Fact]
    public void Missing_ledger_of_an_older_map_is_empty()
    {
        Assert.Equal(0, TagWriteLedger.FromJson(null).Count);
        Assert.Equal(0, TagWriteLedger.FromJson(JsonValue.Create("garbage")).Count);
    }

    [Fact]
    public void Put_same_value_is_not_a_change_and_empty_removes()
    {
        var l = TagWriteLedger.FromJson(JsonNode.Parse("{\"" + G1 + "\":{\"1\":0.5}}"));
        l.Put(G1, 1, TagValue.Of(0.5));
        Assert.False(l.Changed);
        l.Put(G1, 1, TagValue.Empty);
        Assert.True(l.Changed);
        Assert.Null(l.Get(G1, 1));
        Assert.Equal(0, l.Count);
    }

    [Fact]
    public void Prune_drops_deleted_elements_and_retired_guids()
    {
        var l = new TagWriteLedger();
        l.Put(G1, 1, TagValue.Of(1));
        l.Put(G1, 2, TagValue.Of(2));
        l.Put(G2, 3, TagValue.Of(3));
        var removed = l.Prune(id => id != 2, new HashSet<Guid> { G1 });
        Assert.Equal(2, removed);
        Assert.NotNull(l.Get(G1, 1));
        Assert.Null(l.Get(G1, 2));
        Assert.Null(l.Get(G2, 3));
    }
}

public class ReportListsTests
{
    [Fact]
    public void Lists_state_their_count_and_truncation()
    {
        var o = new JsonObject();
        ReportLists.Add(o, "stale", Enumerable.Range(0, 5), i => JsonValue.Create(i)!, limit: 3);
        ReportLists.Add(o, "written", Enumerable.Range(0, 2), i => JsonValue.Create(i)!, limit: 3);
        Assert.Equal(3, ((JsonArray)o["stale"]!).Count);
        Assert.Equal(5, (int)o["stale_count"]!);
        Assert.Equal(2, (int)o["written_count"]!);
        Assert.Equal(new[] { "stale" }, ((JsonArray)o["truncated"]!).Select(x => (string)x!).ToArray());
    }
}
