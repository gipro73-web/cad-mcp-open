using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CadMcp.Engineering.Plans;
using CadMcp.Engineering.Profiles;
using CadMcp.Engineering.Standards;
using CadMcp.Server.Catalog;
using Xunit;

namespace CadMcp.Engineering.Tests;

public sealed class ProfileSchemaTests
{

    private static Dictionary<string, JsonObject> LoadSchemas()
    {
        var dir = TestPaths.PathFromRoot("schemas");
        return Directory.GetFiles(dir, "*.schema.json")
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .ToDictionary(f => "schemas/" + Path.GetFileName(f), JsonUtil.ParseObjectFile, StringComparer.Ordinal);
    }

    [Fact]
    public void SchemasAreDraft202012WithCadMcpIdsAndZeroUnsupportedKeywords()
    {
        foreach (var (sp, s) in LoadSchemas())
        {
            Assert.Equal(ProfileSchemaValidator.Draft202012MetaSchema, s["$schema"]!.GetValue<string>());
            var expectedId = "urn:cadmcp:schema:" + Path.GetFileName(sp).Replace(".schema.json", "", StringComparison.Ordinal);
            Assert.Equal(expectedId, s["$id"]!.GetValue<string>());
            Assert.Empty(ProfileSchemaValidator.FindUnsupportedKeywords(s));
        }
    }

    [Fact]
    public void EngineeringLibraryBoundaryAndMcpToolCountAreUnchanged()
    {
        var refs = typeof(Gost34028).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("CadMcp.Host.Core", refs);
        Assert.DoesNotContain("CadMcp.Server", refs);
        Assert.DoesNotContain("ModelContextProtocol.Core", refs);
        Assert.DoesNotContain("RevitAPI", refs);
        Assert.All(refs, name => Assert.True(name == "CadMcp.Host.Core" || name.StartsWith("System.", StringComparison.Ordinal) || name == "netstandard", $"Unexpected dependency in CadMcp.Engineering: {name}"));

        // DM-02 must expose zero new MCP tools
        Assert.Equal(81, ToolCatalog.All.Count);
        Assert.Equal(77, ToolCatalog.ToolsFor("production").Count);
        Assert.Equal(80, ToolCatalog.ToolsFor("test").Count);
        Assert.Equal(78, ToolCatalog.ToolsFor("experimental").Count);
    }
}
