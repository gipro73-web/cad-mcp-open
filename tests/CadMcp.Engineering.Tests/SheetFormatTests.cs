using System.Text.Json.Nodes;
using CadMcp.Engineering.Drawing;
using CadMcp.Engineering.Plans;
using CadMcp.Host.Core;
using Xunit;

namespace CadMcp.Engineering.Tests;

public sealed class SheetFormatTests
{

    [Theory]
    [InlineData(2, 1, false, 594, 420)]
    [InlineData(1, 1, false, 841, 594)]
    [InlineData(3, 1, true, 297, 420)]
    [InlineData(4, 1, true, 210, 297)]
    [InlineData(4, 3, false, 630, 297)]
    [InlineData(3, 3, false, 891, 420)]
    [InlineData(0, 1, false, 1189, 841)]
    public void FrameSizeMatchesGost2301(int a, int mult, bool portrait, double expectedW, double expectedH)
    {
        var (w, h) = SheetFormat.FrameSize(a, mult, portrait);
        Assert.Equal(expectedW, w);
        Assert.Equal(expectedH, h);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(5)]
    public void UnknownFormatIsRejected(int a)
    {
        Assert.Throws<ArgumentException>(() => SheetFormat.FrameSize(a));
    }
}
