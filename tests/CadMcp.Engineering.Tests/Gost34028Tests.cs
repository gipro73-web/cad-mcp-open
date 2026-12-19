using CadMcp.Engineering.Standards;
using Xunit;

namespace CadMcp.Engineering.Tests;

public sealed class Gost34028Tests
{
    [Fact]
    public void Table1Has29DiametersConsistentWithTheoreticalBasis()
    {
        Assert.Equal(29, Gost34028.Table1.Count);
        Assert.Equal(29, Gost34028.A500CAssortmentMm.Count);
        Assert.Equal(14, Gost34028.A500CMainSeriesMm.Count);
        Assert.Equal(4.0, Gost34028.A500CAssortmentMm[0]);
        Assert.Equal(40.0, Gost34028.A500CAssortmentMm[^1]);

        foreach (var (d, (area, kg)) in Gost34028.Table1)
        {
            var exactArea = Math.PI * d * d / 4.0;
            Assert.True(Math.Abs(area - exactArea) <= 0.06, $"Area mismatch for d={d}: table={area}, exact={exactArea}");
            var diffExact = Math.Abs(kg - Gost34028.TheoreticalKgPerM(d));
            var diffArea = Math.Abs(kg - area * 7.85e-3);
            Assert.True(Math.Min(diffExact, diffArea) <= 5.5e-4, $"Mass mismatch for d={d}: table={kg}");
        }
    }

    [Theory]
    [InlineData(4.0, 0.099)]
    [InlineData(4.5, 0.125)]
    [InlineData(6.0, 0.222)]
    [InlineData(10.0, 0.617)]
    [InlineData(12.0, 0.888)]
    [InlineData(16.0, 1.578)]
    [InlineData(20.0, 2.466)]
    [InlineData(25.0, 3.853)]
    [InlineData(32.0, 6.313)]
    [InlineData(40.0, 9.865)]
    public void LinearMassReturnsExactUnroundedTable1Value(double diameterMm, double expectedKgPerM)
    {
        Assert.Equal(expectedKgPerM, Gost34028.LinearMassKgPerM(diameterMm));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(3.5)]
    [InlineData(4.54)]
    [InlineData(6.04)]
    [InlineData(10.049)]
    [InlineData(12.01)]
    [InlineData(12.04)]
    [InlineData(12.5)]
    [InlineData(21.0)]
    [InlineData(45.0)]
    [InlineData(-10.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void UnsupportedAndNonSeriesFractionalDiametersReturnNull(double diameterMm)
    {
        Assert.Null(Gost34028.LinearMassKgPerM(diameterMm));
    }

    [Fact]
    public void IeeeFloatFuzzWithinToleranceStillMatchesExactTable1Entry()
    {
        Assert.Equal(0.888, Gost34028.LinearMassKgPerM(12.0 + 1e-12));
        Assert.Equal(0.125, Gost34028.LinearMassKgPerM(4.5 - 1e-12));
    }

    [Fact]
    public void MainSeriesIsStrictSubsetOfFullAssortment()
    {
        var full = new HashSet<double>(Gost34028.A500CAssortmentMm);
        foreach (var d in Gost34028.A500CMainSeriesMm)
            Assert.Contains(d, full);
    }
}
