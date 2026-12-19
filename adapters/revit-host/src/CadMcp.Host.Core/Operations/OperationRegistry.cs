using System.Text.Json.Nodes;

namespace CadMcp.Host.Core;

/// <summary>Problems found while assembling a host's operation registry; the host refuses to start its transport.</summary>
public sealed class OperationRegistryException(IReadOnlyList<string> problems)
    : Exception("Operation registry is inconsistent: " + string.Join("; ", problems))
{
    public IReadOnlyList<string> Problems { get; } = problems;
}

/// <summary>
/// The single dispatch registry of a host build (STABILIZATION-01 S2, AUD-013): every handler module and the operations the
/// runtime answers itself, checked once at startup against the catalog and the build profile —
///  - an operation implemented twice (two modules, or a module and the runtime);
///  - a handler for an operation that is not in the catalog;
///  - a handler compiled into a build that must not expose it (e.g. a test hook in production);
///  - an exposed operation without a handler.
/// Any problem throws <see cref="OperationRegistryException"/>: the host does not serve a partial or wider contract.
/// </summary>
public sealed class OperationRegistry<THandler> where THandler : class
{
    private readonly Dictionary<string, OpInfo> _ops;
    private readonly Dictionary<string, THandler> _handlers;
    private readonly HashSet<string> _runtime;

    public BuildProfile Profile { get; }
    public IReadOnlyList<OpInfo> Operations { get; }

    private OperationRegistry(BuildProfile profile, List<OpInfo> ops, Dictionary<string, THandler> handlers, HashSet<string> runtime)
    {
        Profile = profile;
        Operations = ops;
        _ops = ops.ToDictionary(o => o.Name, StringComparer.Ordinal);
        _handlers = handlers;
        _runtime = runtime;
    }

    public static OperationRegistry<THandler> Build(BuildProfile profile, IEnumerable<string> runtimeOps,
        IEnumerable<KeyValuePair<string, IReadOnlyDictionary<string, THandler>>> modules, IReadOnlyList<OpInfo>? catalog = null)
    {
        catalog ??= OperationCatalog.All;
        var problems = new List<string>();
        var byName = new Dictionary<string, OpInfo>(StringComparer.Ordinal);
        foreach (var o in catalog)
            if (!byName.TryAdd(o.Name, o)) problems.Add($"duplicate catalog entry '{o.Name}'");
        var where = new Dictionary<string, string>(StringComparer.Ordinal);
        var handlers = new Dictionary<string, THandler>(StringComparer.Ordinal);
        var runtime = new HashSet<string>(StringComparer.Ordinal);

        void Claim(string op, string owner)
        {
            if (where.TryGetValue(op, out var first)) { problems.Add($"'{op}' implemented twice ({first}, {owner})"); return; }
            where[op] = owner;
            if (!byName.TryGetValue(op, out var info)) problems.Add($"'{op}' ({owner}) is not in the operation catalog");
            else if (!profile.Exposes(info)) problems.Add($"'{op}' ({owner}, {info.Stability}) is compiled into a {profile.Name} build that must not expose it");
        }

        foreach (var op in runtimeOps) { Claim(op, "runtime"); runtime.Add(op); }
        foreach (var (module, table) in modules)
            foreach (var (op, h) in table) { Claim(op, module); handlers.TryAdd(op, h); }

        var exposed = catalog.Where(profile.Exposes).ToList();
        foreach (var o in exposed)
            if (!where.ContainsKey(o.Name)) problems.Add($"'{o.Name}' is exposed by the {profile.Name} build but has no handler");
        if (problems.Count > 0) throw new OperationRegistryException(problems);
        return new OperationRegistry<THandler>(profile, exposed, handlers, runtime);
    }

    /// <summary>The exposed operation, or UNKNOWN_OPERATION — also for catalog operations this build does not expose.</summary>
    public OpInfo Get(string? name) =>
        name != null && _ops.TryGetValue(name, out var o)
            ? o
            : throw new HostError(ErrorCodes.UnknownOperation, $"Operation '{name}' is not in the host allowlist of this build ({Profile.Name}).");

    public bool IsRuntime(string name) => _runtime.Contains(name);

    public THandler Handler(string name) =>
        _handlers.TryGetValue(name, out var h) ? h : throw new HostError(ErrorCodes.UnknownOperation, $"No implementation for '{name}'.");

    public JsonArray ToJson() => OperationCatalog.ToJson(Operations);
}
