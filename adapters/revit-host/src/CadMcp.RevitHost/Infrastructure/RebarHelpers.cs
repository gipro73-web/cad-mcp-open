using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace CadMcp.RevitHost;

/// <summary>Rebar helpers shared by production and experimental rebar operations (STABILIZATION-01 S3, AUD-024: was Ops.BarMaterial
/// and OpsAssortment.BarMaterial; the experimental copy also tested for InvalidElementId, for which GetElement returns null).</summary>
internal static class RebarHelpers
{
    internal static Material? BarMaterial(Document doc, RebarBarType b) =>
        b.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM)?.AsElementId() is { } id ? doc.GetElement(id) as Material : null;
}
