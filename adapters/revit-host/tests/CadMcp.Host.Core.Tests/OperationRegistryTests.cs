using System.Text.Json.Nodes;
using CadMcp.Host.Core;
using Xunit;

namespace CadMcp.Host.Core.Tests;

/// <summary>STABILIZATION-01 S2 (AUD-012/013/025): catalog metadata, build profiles and the single dispatch registry.</summary>
public class OperationRegistryTests
{
    private static readonly string[] TestOnly = { "schedule.probe_formula_api", "test.foreign_edit", "test.tag_param_updater" };
    private static readonly string[] Experimental = { "model.extend_rebar_assortment" };
    private static readonly string[] Runtime = { "session.open", "host.status", "op.status" };
    private static readonly BuildProfile TestBuild = new(true, false);

    private static IEnumerable<KeyValuePair<string, IReadOnlyDictionary<string, string>>> Modules(BuildProfile p, params string[] extra)
    {
        var a = new Dictionary<string, string>(StringComparer.Ordinal);
        var b = new Dictionary<string, string>(StringComparer.Ordinal);
        var i = 0;
        foreach (var o in OperationCatalog.All.Where(p.Exposes).Where(o => !Runtime.Contains(o.Name)))
            (i++ % 2 == 0 ? a : b)[o.Name] = "h:" + o.Name;
        foreach (var x in extra) b[x] = "h:" + x;
        return new[] { KeyValuePair.Create("A", (IReadOnlyDictionary<string, string>)a), KeyValuePair.Create("B", (IReadOnlyDictionary<string, string>)b) };
    }

    private static IReadOnlyList<string> Problems(Action build) => Assert.Throws<OperationRegistryException>(build).Problems;

    [Fact]
    public void StabilitiesAreExactlyTheReviewedOnes()
    {
        Assert.Equal(TestOnly, OperationCatalog.All.Where(o => o.Stability == OpStability.TestOnly).Select(o => o.Name).OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(Experimental, OperationCatalog.All.Where(o => o.Stability == OpStability.Experimental).Select(o => o.Name));
        Assert.All(OperationCatalog.All.Where(o => o.Name.StartsWith("test.", StringComparison.Ordinal) || o.Name.Contains("probe", StringComparison.Ordinal)),
            o => Assert.Equal(OpStability.TestOnly, o.Stability));
    }

    [Fact]
    public void EffectFollowsKindAndPolicy()
    {
        foreach (var o in OperationCatalog.All)
        {
            if (o.Kind == OpKind.Read) { Assert.Equal(OpEffect.None, o.Effect); Assert.Null(o.DeclaredEffect); continue; }
            Assert.NotEqual(OpEffect.None, o.Effect);
            // an explicit effect only where the policy cannot tell (save / export); create-only is additive, block modifies
            if (o.DeclaredEffect != null) Assert.Equal(ReconcilePolicy.RepeatSafe, o.Reconcile);
            if (o.Reconcile == ReconcilePolicy.Block) Assert.Equal(OpEffect.Modifying, o.Effect);
        }
        Assert.Equal(OpEffect.Additive, OperationCatalog.Get("export.pdf").Effect);
        Assert.Equal(OpEffect.Modifying, OperationCatalog.Get("doc.save").Effect);
        Assert.Equal(OpEffect.Additive, OperationCatalog.Get("annot.tag").Effect);
        Assert.Equal(OpEffect.Modifying, OperationCatalog.Get("model.sync_tag_parameters").Effect);
    }

    [Fact]
    public void ProductionExposesOnlyStableOperations()
    {
        var p = BuildProfile.Production;
        Assert.Equal("production", p.Name);
        Assert.All(TestOnly.Concat(Experimental), n => Assert.False(p.Exposes(OperationCatalog.Get(n)), n));
        Assert.Equal(OperationCatalog.All.Count - TestOnly.Length - Experimental.Length, OperationCatalog.All.Count(p.Exposes));
        Assert.Equal("test", TestBuild.Name);
        Assert.All(TestOnly, n => Assert.True(TestBuild.Exposes(OperationCatalog.Get(n)), n));
        Assert.All(Experimental, n => Assert.False(TestBuild.Exposes(OperationCatalog.Get(n)), n));
        Assert.True(new BuildProfile(false, true).Exposes(OperationCatalog.Get("model.extend_rebar_assortment")));
        Assert.Equal("production+experimental", new BuildProfile(false, true).Name);
    }

    [Fact]
    public void CompleteRegistryBuildsAndRefusesWhatTheBuildDoesNotExpose()
    {
        var r = OperationRegistry<string>.Build(BuildProfile.Production, Runtime, Modules(BuildProfile.Production));
        Assert.Equal(OperationCatalog.All.Count(BuildProfile.Production.Exposes), r.Operations.Count);
        Assert.Equal("h:annot.tag", r.Handler("annot.tag"));
        Assert.True(r.IsRuntime("op.status"));
        Assert.Equal(ErrorCodes.UnknownOperation, Assert.Throws<HostError>(() => r.Get("test.foreign_edit")).Code);
        Assert.Equal(ErrorCodes.UnknownOperation, Assert.Throws<HostError>(() => r.Get("model.extend_rebar_assortment")).Code);
        Assert.Equal(ErrorCodes.UnknownOperation, Assert.Throws<HostError>(() => r.Get("delete_element")).Code);
        Assert.Equal(ErrorCodes.UnknownOperation, Assert.Throws<HostError>(() => r.Handler("host.status")).Code);
        var names = r.ToJson().Select(n => (string)n!["name"]!).ToHashSet();
        Assert.DoesNotContain("test.tag_param_updater", names);
        Assert.Contains("annot.tag", names);

        var t = OperationRegistry<string>.Build(TestBuild, Runtime, Modules(TestBuild));
        Assert.Equal("TestOnly", (string?)t.ToJson().Single(n => (string)n!["name"]! == "test.foreign_edit")!["stability"]);
    }

    [Fact]
    public void TestHookCompiledIntoProductionIsAStartupFailure()
    {
        var p = Problems(() => OperationRegistry<string>.Build(BuildProfile.Production, Runtime, Modules(BuildProfile.Production, "test.foreign_edit")));
        Assert.Contains(p, x => x.Contains("'test.foreign_edit'", StringComparison.Ordinal) && x.Contains("must not expose", StringComparison.Ordinal));
    }

    [Fact]
    public void DuplicateUnknownAndMissingHandlersAreStartupFailures()
    {
        var dup = Problems(() => OperationRegistry<string>.Build(BuildProfile.Production, Runtime, Modules(BuildProfile.Production, "annot.tag")));
        Assert.Contains(dup, x => x.Contains("'annot.tag' implemented twice", StringComparison.Ordinal));
        var runtimeDup = Problems(() => OperationRegistry<string>.Build(BuildProfile.Production, Runtime, Modules(BuildProfile.Production, "host.status")));
        Assert.Contains(runtimeDup, x => x.Contains("'host.status' implemented twice (runtime, B)", StringComparison.Ordinal));
        var unknown = Problems(() => OperationRegistry<string>.Build(BuildProfile.Production, Runtime, Modules(BuildProfile.Production, "model.delete_everything")));
        Assert.Contains(unknown, x => x.Contains("not in the operation catalog", StringComparison.Ordinal));
        var missing = Problems(() => OperationRegistry<string>.Build(BuildProfile.Production, new[] { "session.open", "host.status" }, Modules(BuildProfile.Production)));
        Assert.Contains(missing, x => x.Contains("'op.status' is exposed", StringComparison.Ordinal));
        var testMissing = Problems(() => OperationRegistry<string>.Build(TestBuild, Runtime, Modules(BuildProfile.Production)));
        Assert.Equal(TestOnly.Length, testMissing.Count);
    }

    [Fact]
    public void DuplicateCatalogEntryIsAFailure()
    {
        var cat = OperationCatalog.All.Append(OperationCatalog.Get("annot.tag")).ToList();
        var p = Problems(() => OperationRegistry<string>.Build(BuildProfile.Production, Runtime, Modules(BuildProfile.Production), cat));
        Assert.Contains("duplicate catalog entry 'annot.tag'", p);
    }

    [Fact]
    public void CatalogJsonCarriesStabilityAndEffect()
    {
        var j = OperationCatalog.ToJson().Select(n => n!.AsObject()).ToDictionary(o => (string)o["name"]!);
        Assert.Equal("Stable", (string?)j["annot.tag"]["stability"]);
        Assert.Equal("Additive", (string?)j["annot.tag"]["effect"]);
        Assert.Equal("Experimental", (string?)j["model.extend_rebar_assortment"]["stability"]);
        Assert.Equal("None", (string?)j["element.get"]["effect"]);
    }

    /// <summary>
    /// core/cadmcp/operation_catalog.json is generated from this catalog and is what the Python facade reads; a stale file
    /// fails here. Regenerate: CADMCP_UPDATE_CATALOG=1 dotnet test (then commit the file).
    /// </summary>
    [Fact]
    public void GeneratedCatalogFileIsCurrent()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "core", "cadmcp"))) dir = dir.Parent;
        Assert.True(dir != null, "repository root with core/cadmcp not found above " + AppContext.BaseDirectory);
        var path = Path.Combine(dir!.FullName, "core", "cadmcp", "operation_catalog.json");
        var want = OperationCatalog.ExportJson();
        if (Environment.GetEnvironmentVariable("CADMCP_UPDATE_CATALOG") == "1") File.WriteAllText(path, want);
        Assert.True(File.Exists(path), path + " is missing; run CADMCP_UPDATE_CATALOG=1 dotnet test");
        var have = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.True(have == want, "operation_catalog.json is stale; run CADMCP_UPDATE_CATALOG=1 dotnet test and commit it");
        var parsed = JsonNode.Parse(have)!;
        Assert.Equal(OperationCatalog.ExportSchema, (string?)parsed["schema"]);
        Assert.Equal(OperationCatalog.All.Count, parsed["operations"]!.AsArray().Count);
    }
}
