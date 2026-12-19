using CadMcp.Host.Core;
using Xunit;

namespace CadMcp.Host.Core.Tests;

/// <summary>POST-STAB-FIX-01 (REAUD-007): what a cascade deletion or a lost dimension reference means.</summary>
public class CascadeRulesTests
{
    private static string? Deleted(bool area = false, bool stale = false, bool owned = false, bool model = false, bool drawing = false, bool guard = true)
        => CascadeRules.Deleted(area, stale, owned, model, drawing, guard);

    [Fact]
    public void Engineer_annotation_deleted_by_a_cascade_is_a_violation()
        => Assert.Equal(CascadeRules.DeletedNonOwnedAnnotation, Deleted(drawing: true));

    [Fact]
    public void Before_the_fix_the_same_deletion_passed_unnoticed()
        => Assert.Null(Deleted(drawing: true, guard: false));   // the test fault annotation_guard_off reproduces exactly this

    [Fact]
    public void Task_area_listing_is_the_explicit_authorization()
    {
        Assert.Null(Deleted(area: true, drawing: true));
        Assert.Null(Deleted(area: true, model: true));
        Assert.Null(Deleted(area: true, stale: true, owned: true, drawing: true));
    }

    [Fact]
    public void The_hosts_own_unedited_annotation_may_be_regenerated_away()
        => Assert.Null(Deleted(owned: true, drawing: true));

    [Fact]
    public void An_edited_owned_annotation_stays_protected_as_before()
        => Assert.Equal(CascadeRules.DeletedManuallyEditedOwned, Deleted(stale: true, owned: true, drawing: true));

    [Fact]
    public void Model_rules_are_unchanged()
    {
        Assert.Equal(CascadeRules.DeletedNonOwnedModel, Deleted(model: true));
        Assert.Equal(CascadeRules.DeletedNonOwnedModel, Deleted(model: true, guard: false));   // the test fault never touches model protection
        Assert.Null(Deleted(owned: true, model: true));
        Assert.Equal(CascadeRules.DeletedManuallyEditedOwned, Deleted(stale: true, owned: true, model: true));
    }

    [Fact]
    public void Elements_outside_both_sets_are_not_judged()   // e.g. a view's crop region, an internal sub-element
        => Assert.Null(Deleted());

    [Theory]
    [InlineData(3, 3, false)]   // passive regeneration: values change, segments stay
    [InlineData(3, 4, false)]
    [InlineData(3, 2, true)]    // a bar reference dropped from the engineer's chain
    [InlineData(2, 1, true)]    // two segments -> single segment
    [InlineData(1, 1, false)]
    [InlineData(0, 0, false)]   // not a dimension
    public void Lost_references(int before, int after, bool lost) => Assert.Equal(lost, CascadeRules.LostReferences(before, after));

    [Theory]
    [InlineData(0, 1)]   // Revit reports 0 segments for a single-segment dimension
    [InlineData(1, 1)]
    [InlineData(4, 4)]
    public void Segments_of_a_single_segment_dimension_count_as_one(int reported, int counted)
        => Assert.Equal(counted, CascadeRules.Segments(reported));
}
