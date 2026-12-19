using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using CadMcp.Host.Core;

namespace CadMcp.RevitHost;

/// <summary>
/// The dispatch registry of a host build (STABILIZATION-01 S2/S3): the operations HostRuntime answers itself, the build
/// profile and every operation module compiled into the build (Operations/*, plus TestHooks/ and Experimental/ in the
/// test and experimental builds).
/// </summary>
internal static class Ops
{
    /// <summary>Operations answered by <see cref="HostRuntime.Handle"/> itself (no Revit thread, no handler module).</summary>
    internal static readonly string[] RuntimeOperations = { "session.open", "host.status", "op.status" };

    /// <summary>The build profile, fixed at compile time (CadMcp.RevitHost.csproj): production unless built otherwise.</summary>
    internal static readonly BuildProfile Build = new(
#if CADMCP_TEST_BUILD
        TestHooks: true,
#else
        TestHooks: false,
#endif
#if CADMCP_EXPERIMENTAL
        Experimental: true);
#else
        Experimental: false);
#endif

    /// <summary>Every handler module compiled into this build. The registry checks the set against the catalog.</summary>
    private static IEnumerable<KeyValuePair<string, IReadOnlyDictionary<string, Func<OpContext, JsonNode>>>> Modules()
    {
        static KeyValuePair<string, IReadOnlyDictionary<string, Func<OpContext, JsonNode>>> M(string name, Dictionary<string, Func<OpContext, JsonNode>> t) =>
            KeyValuePair.Create(name, (IReadOnlyDictionary<string, Func<OpContext, JsonNode>>)t);
        yield return M(nameof(DocumentOps), DocumentOps.Table);
        yield return M(nameof(CatalogOps), CatalogOps.Table);
        yield return M(nameof(StructureOps), StructureOps.Table);
        yield return M(nameof(RebarOps), RebarOps.Table);
        yield return M(nameof(ViewOps), ViewOps.Table);
        yield return M(nameof(AnnotationOps), AnnotationOps.Table);
        yield return M(nameof(SheetOps), SheetOps.Table);
        yield return M(nameof(ScheduleOps), ScheduleOps.Table);
        yield return M(nameof(TagParamOps), TagParamOps.Table);
#if CADMCP_EXPERIMENTAL
        yield return M(nameof(AssortmentOps), AssortmentOps.Table);
#endif
#if CADMCP_TEST_BUILD
        yield return M(nameof(TestHookOps), TestHookOps.Table);
#endif
    }

    private static readonly Lazy<OperationRegistry<Func<OpContext, JsonNode>>> LazyRegistry =
        new(() => OperationRegistry<Func<OpContext, JsonNode>>.Build(Build, RuntimeOperations, Modules()));

    /// <summary>
    /// The single dispatch registry (STABILIZATION-01 S2, AUD-013). Built and verified at add-in startup (App.OnStartup):
    /// a duplicate, missing or not-allowed handler is an OperationRegistryException and the host transport does not start.
    /// </summary>
    public static OperationRegistry<Func<OpContext, JsonNode>> Registry => LazyRegistry.Value;

    public static JsonNode Run(string op, OpContext ctx) => Registry.Handler(op)(ctx);
}
