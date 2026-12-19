using System.Text.Json.Nodes;
using System.Xml.Linq;
using CadMcp.Validation.Common;
using CadMcp.Validation.Footing;
using CadMcp.Validation.TagParams;
using Xunit;

namespace CadMcp.Validation.Tests;

/// <summary>
/// Structural and assembly-level proof that <c>CadMcp.Validation</c> enforces the DM-03 independence boundary:
/// zero compile-time or runtime references to <c>CadMcp.Engineering</c>, <c>CadMcp.Server</c>,
/// <c>ModelContextProtocol.Core</c>, <c>RevitAPI</c>, or any PDF library; zero external NuGet packages;
/// and direct reuse of <c>CadMcp.Host.Core.OwnershipStamp</c>.
/// </summary>
public sealed class IndependenceBoundaryTests
{
    private static readonly string[] ForbiddenAssemblies =
    [
        "CadMcp.Engineering",
        "CadMcp.Server",
        "CadMcp.RevitHost",
        "ModelContextProtocol",
        "RevitAPI",
        "RevitAPIUI",
        "PdfPig",
        "UglyToad",
        "SkiaSharp",
        "PDFium",
        "PdfSharp",
        "iText",
    ];

    [Fact]
    public void ValidationAssembly_ReferencesOnlyHostCoreAndBcl()
    {
        var asm = typeof(KzhPadFootingValidator).Assembly;
        var refs = asm.GetReferencedAssemblies().Select(a => a.Name ?? "").ToList();

        Assert.Contains("CadMcp.Host.Core", refs, StringComparer.Ordinal);
        foreach (var r in refs)
        {
            Assert.True(
                r == "CadMcp.Host.Core" ||
                r == "System.Runtime" ||
                r.StartsWith("System.", StringComparison.Ordinal) ||
                r == "netstandard",
                $"Unexpected dependency in CadMcp.Validation: {r}");

            foreach (var bad in ForbiddenAssemblies)
            {
                Assert.DoesNotContain(bad, r, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void ValidationTestsAssembly_DoesNotReferenceEngineeringOrServer()
    {
        var asm = typeof(IndependenceBoundaryTests).Assembly;
        var refs = asm.GetReferencedAssemblies().Select(a => a.Name ?? "").ToList();
        Assert.DoesNotContain("CadMcp.Engineering", refs, StringComparer.Ordinal);
        Assert.DoesNotContain("CadMcp.Server", refs, StringComparer.Ordinal);
    }

    [Fact]
    public void ValidationCsproj_HasZeroNuGetPackagesAndZeroEngineeringReference()
    {
        var csprojPath = TestPaths.PathFromRoot("src", "CadMcp.Validation", "CadMcp.Validation.csproj");
        var doc = XDocument.Load(csprojPath);
        Assert.Empty(doc.Descendants("PackageReference"));
        var projRefs = doc.Descendants("ProjectReference")
            .Select(e => e.Attribute("Include")?.Value ?? "")
            .ToList();
        Assert.Single(projRefs);
        Assert.Contains("CadMcp.Host.Core.csproj", projRefs[0], StringComparison.Ordinal);
        Assert.DoesNotContain(projRefs, p => p.Contains("CadMcp.Engineering", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(projRefs, p => p.Contains("CadMcp.Server", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ValidateCli_DoesNotImportCadMcpEngineering()
    {
        var cliPath = TestPaths.PathFromRoot("src", "CadMcp.Server", "ValidateCli.cs");
        var usingLines = File.ReadAllLines(cliPath)
            .Select(l => l.Trim())
            .Where(l => l.StartsWith("using ", StringComparison.Ordinal))
            .ToList();
        Assert.Contains(usingLines, l => l.StartsWith("using CadMcp.Validation.", StringComparison.Ordinal));
        Assert.DoesNotContain(usingLines, l => l.Contains("CadMcp.Engineering", StringComparison.Ordinal));
    }

    [Fact]
    public void Gost34028Reference_MatchesSteelDensityCrossCheck()
    {
        Assert.Contains("ГОСТ 34028-2016", Gost34028Reference.Edition, StringComparison.Ordinal);
        Assert.Equal(29, Gost34028Reference.Table1.Count);
        Assert.Equal(29, Gost34028Reference.A500CAssortmentMm.Count);
        foreach (var (d, (area, tableKg)) in Gost34028Reference.Table1)
        {
            Assert.True(Math.Abs(area - Math.PI * d * d / 4.0) <= 0.06, $"d={d}: area={area}");
            var diff = Math.Min(Math.Abs(tableKg - Gost34028Reference.TheoreticalKgPerM(d)), Math.Abs(tableKg - area * 7.85e-3));
            Assert.True(diff <= 5.5e-4, $"d={d}: table={tableKg}");
        }
        Assert.Equal(0.888, Gost34028Reference.LinearMassKgPerM(12));
        Assert.Null(Gost34028Reference.LinearMassKgPerM(21));
    }
}
