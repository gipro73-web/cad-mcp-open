using System.Text;
using System.Text.Json.Nodes;
using CadMcp.Host.Core;
using Xunit;

namespace CadMcp.Host.Core.Tests;

/// <summary>STABILIZATION-01 S4 (AUD-025): pipe lines are bounded in UTF-8 bytes; an oversized response keeps its outcome.</summary>
public class PipeFramingTests
{
    private static Stream S(string s) => new BufferedStream(new MemoryStream(Encoding.UTF8.GetBytes(s)));

    [Fact]
    public void ReadsLinesSkipsCarriageReturnAndEnds()
    {
        var s = S("{\"a\":\"б\"}\r\n\nlast");
        Assert.Equal("{\"a\":\"б\"}", PipeFraming.ReadLine(s, 100, out var o1));
        Assert.False(o1);
        Assert.Equal("", PipeFraming.ReadLine(s, 100, out _));
        Assert.Equal("last", PipeFraming.ReadLine(s, 100, out _));   // a final line without newline, as before
        Assert.Null(PipeFraming.ReadLine(s, 100, out _));
    }

    [Fact]
    public void LimitCountsUtf8BytesNotChars()
    {
        // 600 Cyrillic chars = 1200 bytes: under a 1000-char limit before S4, over a 1000-byte limit now
        var cyr = new string('Ж', 600);
        PipeFraming.ReadLine(S(cyr + "\n"), 1000, out var overflow);
        Assert.True(overflow);
        Assert.Equal(cyr, PipeFraming.ReadLine(S(cyr + "\n"), 1200, out var fits));
        Assert.False(fits);
    }

    private static JsonObject Response(bool ok, int items, string status = "committed")
    {
        var list = new JsonArray(Enumerable.Range(0, items).Select(i => (JsonNode)new JsonObject { ["id"] = i, ["name"] = "элемент " + i }).ToArray());
        var result = new JsonObject { ["elements"] = list, ["stamped"] = items, ["digest_version"] = "3", ["map"] = new JsonObject { ["a"] = 1 } };
        return new JsonObject
        {
            ["v"] = 1, ["id"] = "r1", ["ok"] = ok, ["result"] = result,
            ["receipt"] = new JsonObject { ["request_id"] = "r1", ["status"] = status, ["result"] = result.DeepClone() },
        };
    }

    [Fact]
    public void SmallResponseIsUnchanged()
    {
        var r = Response(true, 3);
        var text = PipeFraming.BoundResponse(r, 1 << 20, out var bytes, out var omitted);
        Assert.False(omitted);
        Assert.Equal(r.ToJsonString(), text);
        Assert.Equal(Encoding.UTF8.GetByteCount(text), bytes);
    }

    [Fact]
    public void OversizedResponseKeepsOutcomeAndCountsAndFitsTheLimit()
    {
        var r = Response(true, 5000);
        const int limit = 64 * 1024;
        var text = PipeFraming.BoundResponse(r, limit, out var bytes, out var omitted);
        Assert.True(omitted);
        Assert.True(bytes > limit);
        Assert.True(Encoding.UTF8.GetByteCount(text) + 1 <= limit);
        var j = JsonNode.Parse(text)!.AsObject();
        Assert.True((bool)j["ok"]!);                                        // the outcome is not changed
        Assert.Equal("committed", (string?)j["receipt"]!["status"]);
        Assert.Equal(5000, (int)j["result"]!["stamped"]!);                  // scalars kept
        Assert.Null(j["result"]!["elements"]);                              // payload dropped...
        var m = j["result"]!["result_omitted"]!;
        Assert.Equal("RESPONSE_TOO_LARGE", (string?)m["reason"]);
        Assert.Equal(bytes, (long)m["response_bytes"]!);
        Assert.Equal(5000, (int)m["omitted_fields"]!["elements"]!["count"]!);   // ...with its count
        Assert.Equal("array", (string?)m["omitted_fields"]!["elements"]!["type"]);
        Assert.Equal(1, (int)m["omitted_fields"]!["map"]!["count"]!);
        Assert.NotNull(j["receipt"]!["result"]!["result_omitted"]);
    }

    [Fact]
    public void OversizedFailureKeepsItsError()
    {
        var r = Response(false, 5000, "rolled_back");
        r["error"] = new JsonObject { ["code"] = "CASCADE_BLOCKED", ["message"] = "m" };
        var text = PipeFraming.BoundResponse(r, 64 * 1024, out _, out var omitted);
        var j = JsonNode.Parse(text)!.AsObject();
        Assert.True(omitted);
        Assert.False((bool)j["ok"]!);
        Assert.Equal("CASCADE_BLOCKED", (string?)j["error"]!["code"]);
        Assert.Equal("rolled_back", (string?)j["receipt"]!["status"]);
    }

    [Fact]
    public void HugeScalarFallsBackToEnvelopeAndReceiptScalars()
    {
        var r = new JsonObject
        {
            ["v"] = 1, ["id"] = "r2", ["ok"] = true, ["result"] = new JsonObject { ["text"] = new string('x', 200_000) },
            ["receipt"] = new JsonObject { ["request_id"] = "r2", ["status"] = "read_ok", ["blob"] = new string('y', 200_000) },
        };
        var text = PipeFraming.BoundResponse(r, 64 * 1024, out _, out var omitted);
        Assert.True(omitted);
        Assert.True(Encoding.UTF8.GetByteCount(text) + 1 <= 64 * 1024);
        var j = JsonNode.Parse(text)!.AsObject();
        Assert.True((bool)j["ok"]!);
        Assert.Equal("read_ok", (string?)j["receipt"]!["status"]);
        Assert.Null(j["receipt"]!["blob"]);
        Assert.NotNull(j["result"]!["result_omitted"]);
    }

    [Fact]
    public void ArrayResultIsDescribed()
    {
        var r = new JsonObject { ["v"] = 1, ["id"] = "r3", ["ok"] = true, ["result"] = new JsonArray(Enumerable.Range(0, 20_000).Select(i => (JsonNode)i).ToArray()) };
        var text = PipeFraming.BoundResponse(r, 16 * 1024, out _, out _);
        var m = JsonNode.Parse(text)!["result"]!["result_omitted"]!;
        Assert.Equal(20_000, (int)m["omitted_fields"]!["(result)"]!["count"]!);
    }
}
