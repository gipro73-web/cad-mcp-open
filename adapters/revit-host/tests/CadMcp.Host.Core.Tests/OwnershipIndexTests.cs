using CadMcp.Host.Core;
using Xunit;

namespace CadMcp.Host.Core.Tests;

/// <summary>STABILIZATION-01 S4 (AUD-009, ADR-S4-4): the ownership index is never returned after any change of its
/// document, after a failure (invalidate), after closing, or once the change handler has failed; the incremental merge
/// and the verify comparison are exact.</summary>
public class OwnershipIndexTests
{
    private sealed class Doc { public string Name = ""; }

    private static OwnershipIndex<Doc> New() => new((a, b) => a.Name == b.Name);
    private static Dictionary<long, bool> S(params (long, bool)[] xs) => xs.ToDictionary(x => x.Item1, x => x.Item2);

    [Fact]
    public void RecordedStateIsValidUntilTheNextChangeOfThatDocument()
    {
        var ix = New();
        var a = new Doc { Name = "a" };
        var b = new Doc { Name = "b" };
        Assert.Null(ix.Valid(a));                      // nothing recorded: full pass
        ix.Changed(a);                                 // the host's own transaction events come before Record
        ix.Record(a, S((1, true), (2, false)));
        Assert.Equal(S((1, true), (2, false)), ix.Valid(a));
        ix.Changed(b);                                 // another document changing does not matter
        Assert.NotNull(ix.Valid(new Doc { Name = "a" }));   // same document, another wrapper object
        ix.Changed(a);                                 // committed, undone, redone, rolled back: any change
        Assert.Null(ix.Valid(a));
        Assert.Null(ix.Valid(a));                      // and it stays invalid until the next record
    }

    [Fact]
    public void ReturnedStateIsACopy()
    {
        var ix = New();
        var a = new Doc { Name = "a" };
        ix.Record(a, S((1, true)));
        var s = ix.Valid(a)!;
        s[1] = false;
        s[9] = true;
        Assert.Equal(S((1, true)), ix.Valid(a));
    }

    [Fact]
    public void InvalidateForgetAndPoison()
    {
        var ix = New();
        var a = new Doc { Name = "a" };
        ix.Record(a, S((1, true)));
        ix.Invalidate(a);                              // failed host transaction
        Assert.Null(ix.Valid(a));
        ix.Record(a, S((1, true)));
        ix.Forget(a);                                  // document closing
        Assert.Null(ix.Valid(a));
        ix.Record(a, S((1, true)));
        ix.Poison("handler failed");                   // a change could not be attributed
        Assert.Null(ix.Valid(a));
        ix.Record(a, S((1, true)));
        Assert.Null(ix.Valid(a));                      // for the rest of the process
        Assert.NotNull(ix.ToJson(OwnershipIndexMode.On)["disabled_after_handler_failure"]);
    }

    [Fact]
    public void MergeRemovesGoneAndOverlaysRecomputed()
    {
        var before = S((1, true), (2, false), (3, true), (4, true));
        var after = OwnershipIndexRules.Merge(before, new long[] { 3, 99 }, S((4, false), (5, true)));
        Assert.Equal(S((1, true), (2, false), (4, false), (5, true)), after);
        Assert.Equal(4, before.Count);                 // the input is not changed
    }

    [Fact]
    public void MismatchesFindDifferentAndOneSidedIds()
    {
        Assert.Empty(OwnershipIndexRules.Mismatches(S((1, true), (2, false)), S((2, false), (1, true))));
        Assert.Equal(new long[] { 1, 3, 4 },
            OwnershipIndexRules.Mismatches(S((1, true), (2, false), (3, true)), S((1, false), (2, false), (4, true))));
    }

    [Fact]
    public void VerifyMismatchesAreCounted()
    {
        var ix = New();
        ix.NoteMismatch("after", new long[] { });
        ix.NoteMismatch("after", new long[] { 5, 6 });
        var j = ix.ToJson(OwnershipIndexMode.Verify);
        Assert.Equal("verify", (string?)j["mode"]);
        Assert.Equal(1, (long)j["verify_mismatch_passes"]!);
        Assert.Equal(2, (long)j["verify_mismatched_elements"]!);
    }

    [Theory]
    [InlineData(null, OwnershipIndexMode.On)]          // default since the S4 live proofs
    [InlineData("", OwnershipIndexMode.On)]
    [InlineData("  ", OwnershipIndexMode.On)]
    [InlineData("ON", OwnershipIndexMode.On)]
    [InlineData(" Verify ", OwnershipIndexMode.Verify)]
    [InlineData("off", OwnershipIndexMode.Off)]        // the full pass, always available
    [InlineData("yes", OwnershipIndexMode.Off)]        // mistyped: the full pass, never a guess
    [InlineData("0", OwnershipIndexMode.Off)]
    public void ModeIsOnByDefaultAndTheFullPassOnRequestOrForUnknownValues(string? value, OwnershipIndexMode mode) =>
        Assert.Equal(mode, OwnershipIndexRules.ParseMode(value));
}
