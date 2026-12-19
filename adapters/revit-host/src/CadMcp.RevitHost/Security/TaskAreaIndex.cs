using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using CadMcp.Host.Core;

namespace CadMcp.RevitHost;

/// <summary>
/// Members of a write scope's task area in a document (ADR-S2-3). Listed element ids (also types) are members when they
/// exist; categories and hosts select model and annotation INSTANCES only — element types are shared by the whole
/// document and enter a task area only when listed by id. Categories are BuiltInCategory names; one unknown to this
/// Revit version refuses the write (WRITE_NOT_APPROVED) instead of silently narrowing the area.
/// </summary>
internal static class TaskAreaIndex
{
    private static readonly Type[] Hosted = { typeof(Rebar), typeof(RebarInSystem), typeof(AreaReinforcement), typeof(PathReinforcement), typeof(FamilyInstance) };

    public static HashSet<long> Members(Document doc, TaskArea area)
    {
        var ids = new HashSet<long>();
        foreach (var id in area.ElementIds)
            if (doc.GetElement(new ElementId(id)) != null) ids.Add(id);
        if (area.Categories.Count == 0 && area.HostIds.Count == 0) return ids;
        PerfCounters.Count("scan.task_area");
        var collector = new FilteredElementCollector(doc).WhereElementIsNotElementType();
        if (area.Categories.Count > 0)
        {
            var cats = area.Categories.Select(c => Enum.TryParse<BuiltInCategory>(c, out var b) && Enum.IsDefined(b)
                ? b
                : throw new HostError(ErrorCodes.WriteNotApproved, $"Task area category '{c}' is not a category of this Revit version; nothing was executed.")).ToList();
            collector = collector.WherePasses(new ElementMulticategoryFilter(cats));
        }
        else
        {
            collector = collector.WherePasses(new ElementMulticlassFilter(Hosted));
        }
        foreach (var e in collector)
            if (area.Contains(e.Id.Value, HostId(e), e.Category?.BuiltInCategory.ToString())) ids.Add(e.Id.Value);
        return ids;
    }

    public static long? HostId(Element e)
    {
        var h = e switch
        {
            Rebar r => r.GetHostId(),
            RebarInSystem ris => ris.GetHostId(),
            AreaReinforcement ar => ar.GetHostId(),
            PathReinforcement pr => pr.GetHostId(),
            FamilyInstance fi => fi.Host?.Id,
            _ => null,
        };
        return h == null || h == ElementId.InvalidElementId ? null : h.Value;
    }
}
