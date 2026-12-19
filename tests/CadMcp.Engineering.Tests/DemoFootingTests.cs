using System.Text.Json.Nodes;
using CadMcp.Engineering.Plans;
using Xunit;

namespace CadMcp.Engineering.Tests;

/// <summary>The fictional footing in examples/ builds a complete plan with the neutral profile.</summary>
public sealed class DemoFootingTests
{
    private static JsonObject Build()
    {
        var input = TestPaths.LoadJsonObject("examples", "demo_footing_input.json");
        var profile = TestPaths.LoadJsonObject("profiles", "demo_neutral.json");
        return KzhPadFooting.Build(input, profile, "demo");
    }

    [Fact]
    public void PlanPlacesEveryBarOfTheInput()
    {
        var bars = Build()["calls"]!.AsArray()
            .Where(c => c!["tool"]!.GetValue<string>() == "revit_create_rebar_set")
            .Sum(c => c!["args"]!["layout"]!["count"]!.GetValue<long>());
        Assert.Equal(22 + 8 + 4, bars);
    }

    [Fact]
    public void DefaultLayoutIsReportedAsUnconfirmed()
    {
        var rules = Build()["unknowns"]!.AsArray().Select(u => u!["rule"]!.GetValue<string>()).ToList();
        Assert.Contains("LAYOUT-MESH-LAYER", rules);
        Assert.Contains("LAYOUT-TIE-LAYOUT", rules);
    }
}
