using Autodesk.Revit.DB;
using CadMcp.Host.Core;

namespace CadMcp.RevitHost;

/// <summary>
/// What one ownership pass reads once instead of once per element (STABILIZATION-01 S4, AUD-009): the GUIDs of derived
/// tag parameters (one DataStorage read, only when a rebar or bar type is digested), the host-stamped elements (one scan
/// of the document) and, derived from them, the owned plan views (grid digests) and the owned elements a view can hide
/// (view digests). Before S4 every rebar digest read the DataStorage and every view and grid digest scanned the document.
///
/// The values are those of the document state when they were first needed, so a context serves ONE unchanged state: a
/// pass that changes the model takes a new context afterwards. Digests computed with a context are identical to digests
/// computed one by one (same inputs in the same order; DigestVersion unchanged).
/// </summary>
internal sealed class DigestContext
{
    public readonly Document Doc;
    private HashSet<Guid>? _derived;
    private List<Element>? _owned;
    private List<View>? _planViews;
    private List<Element>? _hideable;

    public DigestContext(Document doc)
    {
        Doc = doc;
        PerfCounters.Count("ownership.digest_context");
    }

    /// <summary>GUIDs of derived tag parameters (excluded from rebar and bar type digests).</summary>
    public HashSet<Guid> Derived => _derived ??= TagParamMap.DerivedGuids(Doc);

    /// <summary>Host-stamped elements: instances, then types (the order of <see cref="Ownership.OwnedElements"/>).</summary>
    public IReadOnlyList<Element> Owned => _owned ??= Ownership.OwnedElements(Doc).ToList();

    /// <summary>Owned non-template plan views by id (grid digests).</summary>
    public IReadOnlyList<View> OwnedPlanViewsById =>
        _planViews ??= Owned.OfType<ViewPlan>().Where(v => !v.IsTemplate).OrderBy(x => x.Id.Value).Cast<View>().ToList();

    /// <summary>Owned elements that are neither views nor types, by id (elements hidden in a view, view digests).</summary>
    public IReadOnlyList<Element> OwnedHideableById =>
        _hideable ??= Owned.OrderBy(x => x.Id.Value).Where(e => e is not View && e is not ElementType).ToList();
}
