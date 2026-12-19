using System.Text.Json.Nodes;

namespace CadMcp.Host.Core;

/// <summary>
/// The operation set a host build exposes. Production: stable operations only. The profile is fixed at compile time in
/// the Revit host (CADMCP_TEST_BUILD, CADMCP_EXPERIMENTAL); nothing at run time can widen it.
/// </summary>
public sealed record BuildProfile(bool TestHooks, bool Experimental)
{
    public static readonly BuildProfile Production = new(false, false);

    public string Name => (TestHooks ? "test" : "production") + (Experimental ? "+experimental" : "");

    public bool Exposes(OpInfo op) => op.Stability switch
    {
        OpStability.Stable => true,
        OpStability.Experimental => Experimental,
        OpStability.TestOnly => TestHooks,
        _ => false,
    };

    public JsonObject ToJson() => new() { ["profile"] = Name, ["test_hooks"] = TestHooks, ["experimental"] = Experimental };
}
