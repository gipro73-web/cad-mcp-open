using CadMcp.Host.Core;
using Xunit;

namespace CadMcp.Host.Core.Tests;

/// <summary>POST-STAB-FIX-01 (REAUD-006): which untouched owned elements the incremental ownership state digests again.</summary>
public class OwnershipDependencyTests
{
    private static readonly OwnedDigestKind[] All = Enum.GetValues<OwnedDigestKind>();

    [Fact]
    public void The_S5_rule_is_never_narrowed()
    {
        foreach (var k in All)
            foreach (var typeEdited in new[] { false, true })
                foreach (var settings in new[] { false, true })
                    Assert.True(OwnershipIndexRules.Dependant(k, true, typeEdited, settings), $"{k}");
    }

    [Theory]
    [InlineData(OwnedDigestKind.Viewport)]          // box centre follows the view's contents (tag, grid extent, new element)
    [InlineData(OwnedDigestKind.ScheduleInstance)]
    [InlineData(OwnedDigestKind.Grid)]              // S5 (535accf), unchanged
    public void Always_digested_again(OwnedDigestKind k) => Assert.True(OwnershipIndexRules.Dependant(k, false, false, false));

    [Fact]
    public void Views_follow_view_settings_changed_elsewhere()
    {
        Assert.False(OwnershipIndexRules.Dependant(OwnedDigestKind.View, false, false, false));
        Assert.True(OwnershipIndexRules.Dependant(OwnedDigestKind.View, false, false, true));
        Assert.False(OwnershipIndexRules.Dependant(OwnedDigestKind.View, false, true, false));   // a type edit does not reach a view digest
    }

    [Theory]
    [InlineData(OwnedDigestKind.Dimension)]
    [InlineData(OwnedDigestKind.Tag)]
    [InlineData(OwnedDigestKind.MultiReferenceAnnotation)]
    [InlineData(OwnedDigestKind.Rebar)]
    public void Annotations_and_rebar_follow_an_edited_type(OwnedDigestKind k)
    {
        Assert.False(OwnershipIndexRules.Dependant(k, false, false, false));
        Assert.True(OwnershipIndexRules.Dependant(k, false, true, false));
        Assert.False(OwnershipIndexRules.Dependant(k, false, false, true));
    }

    [Theory]
    [InlineData(OwnedDigestKind.Other)]
    [InlineData(OwnedDigestKind.Schedule)]
    public void Elements_digesting_only_their_own_state_are_not_widened(OwnedDigestKind k) =>
        Assert.False(OwnershipIndexRules.Dependant(k, false, true, true));

    [Fact]
    public void Caught_lists_widened_elements_whose_state_changed()
    {
        var before = new Dictionary<long, bool> { [1] = true, [2] = true, [3] = false, [4] = true };
        var recomputed = new Dictionary<long, bool> { [1] = false, [2] = true, [3] = true, [5] = true, [9] = false };
        // 1: matched before, now stale -> the S5 rules would have kept "true" (false refusal later)
        // 2: unchanged; 3: changed back; 4: not recomputed; 5: new in recomputed only; 9: not widened
        Assert.Equal(new long[] { 1, 3, 5 }, OwnershipIndexRules.CaughtByWiderRules(new long[] { 1, 2, 3, 4, 5 }, before, recomputed));
        Assert.Empty(OwnershipIndexRules.CaughtByWiderRules(Array.Empty<long>(), before, recomputed));
    }
}
