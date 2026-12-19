using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace CadMcp.Host.Core;

/// <summary>
/// Process-wide measurement counters (STABILIZATION-01 S4, AUD-009): how often the host reads its DataStorage, parses
/// the tag-parameter map, computes ownership digests and scans whole documents, and how long that takes. Counting only:
/// nothing here changes what the host does. host.status reports the cumulative values; a measurement takes host.status
/// before and after a request and reads the difference (one request at a time: the host runs one request at a time on
/// the Revit UI thread).
/// </summary>
public static class PerfCounters
{
    internal sealed class Cell
    {
        public long Count;
        public long Ticks;
    }

    private static readonly ConcurrentDictionary<string, Cell> Cells = new(StringComparer.Ordinal);

    private static Cell Get(string name) => Cells.GetOrAdd(name, _ => new Cell());

    /// <summary>One more event (or <paramref name="n"/>).</summary>
    public static void Count(string name, long n = 1) => Interlocked.Add(ref Get(name).Count, n);

    /// <summary>Count one event and add its duration when the returned scope is disposed (inclusive of nested scopes).</summary>
    public static Timing Time(string name) => new(Get(name));

    public readonly struct Timing : IDisposable
    {
        private readonly Cell? _cell;
        private readonly long _start;

        internal Timing(Cell cell)
        {
            _cell = cell;
            _start = Stopwatch.GetTimestamp();
        }

        public void Dispose()
        {
            if (_cell == null) return;
            Interlocked.Increment(ref _cell.Count);
            Interlocked.Add(ref _cell.Ticks, Stopwatch.GetTimestamp() - _start);
        }
    }

    /// <summary>{name: {count, ms}} sorted by name; ms only for timed counters.</summary>
    public static JsonObject ToJson()
    {
        var j = new JsonObject();
        foreach (var kv in Cells.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var o = new JsonObject { ["count"] = Interlocked.Read(ref kv.Value.Count) };
            var ticks = Interlocked.Read(ref kv.Value.Ticks);
            if (ticks > 0) o["ms"] = Math.Round(ticks * 1000.0 / Stopwatch.Frequency, 3);
            j[kv.Key] = o;
        }
        return j;
    }

    /// <summary>Counters plus process memory, for host.status.</summary>
    public static JsonObject StatusJson()
    {
        using var p = Process.GetCurrentProcess();
        return new JsonObject
        {
            ["counters"] = ToJson(),
            ["managed_heap_bytes"] = GC.GetTotalMemory(false),
            ["gc_collections"] = new JsonArray(GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)),
            ["working_set_bytes"] = p.WorkingSet64,
            ["peak_working_set_bytes"] = p.PeakWorkingSet64,
            ["private_bytes"] = p.PrivateMemorySize64,
            ["note"] = "cumulative since the host started; a measurement reads the difference of two host.status calls",
        };
    }
}
