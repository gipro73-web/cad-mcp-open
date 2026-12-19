using System.Text.Json.Nodes;
using CadMcp.Engineering.Plans;
using CadMcp.Engineering.Standards;
using CadMcp.Server.Catalog;
using Xunit;

namespace CadMcp.Engineering.Tests;

public sealed class RebarAssortmentTests
{

    private static JsonObject BarType(string name, double d, double classCode, string material) =>
        new()
        {
            ["name"] = name,
            ["material"] = material,
            ["class_code"] = classCode,
            ["nominal_diameter_mm"] = d,
            ["model_diameter_mm"] = d,
            ["linear_mass_kg_m"] = Gost34028.LinearMassKgPerM(d),
        };

    private static JsonObject Source(double d) =>
        BarType($"А500 Ø{RebarAssortment.FormatDiameter(d)}", d, 500, "ADSK_Арматура_А500");

    private static JsonObject Target(double d) =>
        BarType($"А500С Ø{RebarAssortment.FormatDiameter(d)}", d, 500.3, "ADSK_Арматура_А500С");

    [Fact]
    public void ReclassReplacesOnlyStandaloneClassToken()
    {
        Assert.Equal(
            "А500С / А500С / А5000 / 4,5 А500С",
            RebarAssortment.Reclass("А500 / А500С / А5000 / 4,5 А500", "А500", "А500С"));
        Assert.Null(RebarAssortment.Reclass(null, "А500", "А500С"));
    }
}
