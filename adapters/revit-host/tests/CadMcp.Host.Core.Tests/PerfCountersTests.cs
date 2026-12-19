using System.Text.Json.Nodes;
using CadMcp.Host.Core;
using Xunit;

namespace CadMcp.Host.Core.Tests;

/// <summary>STABILIZATION-01 S4 (AUD-009): measurement counters count and time, and host.status can report them.</summary>
public class PerfCountersTests
{
    private static JsonObject? Cell(string name) => PerfCounters.ToJson()[name] as JsonObject;

    [Fact]
    public void CountAddsAndTimingCountsOncePerScope()
    {
        var name = "test.count." + Guid.NewGuid().ToString("N");
        PerfCounters.Count(name);
        PerfCounters.Count(name, 4);
        Assert.Equal(5, (long)Cell(name)!["count"]!);
        Assert.Null(Cell(name)!["ms"]);   // untimed counter: no duration

        var timed = "test.time." + Guid.NewGuid().ToString("N");
        using (PerfCounters.Time(timed)) Thread.Sleep(5);
        using (PerfCounters.Time(timed)) { }
        Assert.Equal(2, (long)Cell(timed)!["count"]!);
        Assert.True((double)Cell(timed)!["ms"]! >= 4.0);
    }

    [Fact]
    public void ConcurrentCountsAreNotLost()
    {
        var name = "test.parallel." + Guid.NewGuid().ToString("N");
        Parallel.For(0, 10_000, _ => PerfCounters.Count(name));
        Assert.Equal(10_000, (long)Cell(name)!["count"]!);
    }

    [Fact]
    public void WritePolicyLoadIsCounted()
    {
        var before = (long?)Cell("write_policy.load")?["count"] ?? 0;
        WritePolicy.Load(Path.Combine(Path.GetTempPath(), "cadmcp-absent-" + Guid.NewGuid().ToString("N") + ".json"));
        Assert.True(((long?)Cell("write_policy.load")?["count"] ?? 0) >= before + 1);
    }

    [Fact]
    public void StatusJsonReportsCountersAndMemory()
    {
        var s = PerfCounters.StatusJson();
        Assert.IsType<JsonObject>(s["counters"]);
        Assert.True((long)s["managed_heap_bytes"]! > 0);
        Assert.True((long)s["working_set_bytes"]! > 0);
        Assert.Equal(3, s["gc_collections"]!.AsArray().Count);
    }
}
