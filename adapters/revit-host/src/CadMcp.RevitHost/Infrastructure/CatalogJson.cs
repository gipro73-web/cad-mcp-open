using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using CadMcp.Host.Core;

namespace CadMcp.RevitHost;

/// <summary>
/// JSON shapes shared by the catalog operations and the operations that create or change the same types (STABILIZATION-01
/// S3): a material with its structural asset, a floor type with its compound layers, the text background of an
/// annotation type.
/// </summary>
internal static class CatalogJson
{
    internal static JsonObject MaterialJson(Document doc, Material m)
    {
        var o = new JsonObject { ["id"] = m.Id.Value, ["name"] = m.Name, ["class"] = m.MaterialClass, ["category"] = m.MaterialCategory };
        if (doc.GetElement(m.StructuralAssetId) is PropertySetElement pse)
        {
            var sa = pse.GetStructuralAsset();
            var asset = new JsonObject { ["id"] = pse.Id.Value, ["name"] = sa.Name, ["class"] = sa.StructuralAssetClass.ToString() };
            if (sa.StructuralAssetClass == StructuralAssetClass.Concrete)
                asset["concrete_compression_mpa"] = Math.Round(UnitUtils.ConvertFromInternalUnits(sa.ConcreteCompression, UnitTypeId.Megapascals), 4);
            var users = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().Count(x => x.StructuralAssetId == m.StructuralAssetId);
            asset["shared_by_materials"] = users;
            o["structural_asset"] = asset;
        }
        else o["structural_asset"] = null;
        return o;
    }

    internal static int? Background(Element t) => t.get_Parameter(BuiltInParameter.DIM_TEXT_BACKGROUND)?.AsInteger();

    internal static JsonObject Layers(Document doc, FloorType t)
    {
        var cs = t.GetCompoundStructure();
        var arr = new JsonArray();
        if (cs != null)
            for (var i = 0; i < cs.LayerCount; i++)
                arr.Add(new JsonObject
                {
                    ["index"] = i, ["function"] = cs.GetLayerFunction(i).ToString(), ["width_mm"] = Units.ToMm(cs.GetLayerWidth(i)),
                    ["material"] = doc.GetElement(cs.GetMaterialId(i))?.Name,
                });
        return new JsonObject
        {
            ["id"] = t.Id.Value, ["name"] = t.Name, ["family"] = t.FamilyName, ["foundation_slab"] = t.IsFoundationSlab,
            ["thickness_mm"] = cs == null ? null : Units.ToMm(cs.GetWidth()), ["layers"] = arr,
            ["owned"] = Ownership.IsHostCreated(t),
        };
    }
}
