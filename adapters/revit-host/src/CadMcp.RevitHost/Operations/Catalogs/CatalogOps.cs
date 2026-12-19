using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using CadMcp.Host.Core;
using static CadMcp.RevitHost.CatalogJson;

namespace CadMcp.RevitHost;

/// <summary>
/// Catalogs (STABILIZATION-01 S3 domain module): read-only listings of the document's types and resources — family types,
/// materials, rebar bar types, cover types and shapes, levels, key schedules, view, viewport and annotation types,
/// dimension styles, schedules, floor types. No transaction, nothing is changed.
///  - catalog.dimension_styles: dimension types and multi-rebar annotation types with text size, text background and the
///    dimension style an MRA type uses (B2.2);
///  - catalog.floor_types: floor / foundation slab types with total thickness and compound layers.
/// Formerly in Ops, OpsDoc, OpsDoc22, OpsAnnotTypes, OpsKr and OpsModelKr.
/// </summary>
internal static class CatalogOps
{
    public static readonly Dictionary<string, Func<OpContext, JsonNode>> Table = new(StringComparer.Ordinal)
    {
        ["catalog.family_types"] = CatalogFamilyTypes,
        ["catalog.materials"] = CatalogMaterials,
        ["catalog.rebar_bar_types"] = CatalogBarTypes,
        ["catalog.rebar_cover_types"] = CatalogCoverTypes,
        ["catalog.levels"] = CatalogLevels,
        ["catalog.key_schedules"] = CatalogKeySchedules,
        ["catalog.dimension_styles"] = AnnotationTypes,
        ["catalog.view_types"] = CatalogViewTypes,
        ["catalog.annotation_types"] = CatalogAnnotationTypes,
        ["catalog.schedules"] = CatalogSchedules,
        ["catalog.viewport_types"] = ViewportTypes,
        ["catalog.rebar_shapes"] = RebarShapes,
        ["catalog.floor_types"] = FloorTypes,
    };

    private static JsonNode CatalogFamilyTypes(OpContext ctx)
    {
        var cat = Resolve.Category(Json.Str(ctx.Args, "category", true));
        var family = Json.Str(ctx.Args, "family", false);
        var items = new FilteredElementCollector(ctx.Doc).OfCategory(cat).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>()
            .Where(s => family == null || s.Family.Name == family)
            .OrderBy(s => s.Family.Name, StringComparer.Ordinal).ThenBy(s => s.Name, StringComparer.Ordinal)
            .Select(s => (JsonNode)new JsonObject { ["type_id"] = s.Id.Value, ["family"] = s.Family.Name, ["type"] = s.Name, ["owned"] = Ownership.HasStamp(s) });
        return new JsonObject { ["category"] = (string?)ctx.Args["category"], ["types"] = new JsonArray(items.ToArray()) };
    }

    private static JsonNode CatalogMaterials(OpContext ctx)
    {
        var contains = Json.Str(ctx.Args, "name_contains", false);
        var items = new FilteredElementCollector(ctx.Doc).OfClass(typeof(Material)).Cast<Material>()
            .Where(m => contains == null || m.Name.Contains(contains, StringComparison.Ordinal))
            .OrderBy(m => m.Name, StringComparer.Ordinal).Select(m => (JsonNode)MaterialJson(ctx.Doc, m));
        return new JsonObject { ["materials"] = new JsonArray(items.ToArray()) };
    }

    private static JsonNode CatalogBarTypes(OpContext ctx)
    {
        var dia = Json.Dbl(ctx.Args, "diameter_mm", false);
        var items = new FilteredElementCollector(ctx.Doc).OfClass(typeof(RebarBarType)).Cast<RebarBarType>()
            .Where(b => dia == null || Math.Abs(Units.ToMm(b.BarNominalDiameter) - dia.Value) < 1e-6)
            .OrderBy(b => b.Name, StringComparer.Ordinal)
            .Select(b =>
            {
                var mid = b.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM)?.AsElementId();
                var mat = mid != null ? ctx.Doc.GetElement(mid) as Material : null;
                return (JsonNode)new JsonObject
                {
                    ["id"] = b.Id.Value, ["name"] = b.Name,
                    ["nominal_diameter_mm"] = Units.ToMm(b.BarNominalDiameter), ["model_diameter_mm"] = Units.ToMm(b.BarModelDiameter),
                    ["material"] = mat == null ? null : new JsonObject { ["id"] = mat.Id.Value, ["name"] = mat.Name },
                    ["owned"] = Ownership.IsHostCreated(b),
                };
            });
        return new JsonObject { ["bar_types"] = new JsonArray(items.ToArray()) };
    }

    private static JsonNode CatalogCoverTypes(OpContext ctx) => new JsonObject
    {
        ["cover_types"] = new JsonArray(new FilteredElementCollector(ctx.Doc).OfClass(typeof(RebarCoverType)).Cast<RebarCoverType>()
            .OrderBy(c => c.Name, StringComparer.Ordinal)
            .Select(c => (JsonNode)new JsonObject { ["id"] = c.Id.Value, ["name"] = c.Name, ["distance_mm"] = Units.ToMm(c.CoverDistance) }).ToArray()),
    };

    private static JsonNode CatalogLevels(OpContext ctx) => new JsonObject
    {
        ["levels"] = new JsonArray(new FilteredElementCollector(ctx.Doc).OfClass(typeof(Level)).Cast<Level>()
            .OrderBy(l => l.Elevation)
            .Select(l => (JsonNode)new JsonObject { ["id"] = l.Id.Value, ["name"] = l.Name, ["elevation_mm"] = Units.ToMm(l.Elevation) }).ToArray()),
    };

    private static JsonNode CatalogKeySchedules(OpContext ctx)
    {
        var keyParam = Json.Str(ctx.Args, "key_parameter", false);
        var items = new FilteredElementCollector(ctx.Doc).OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>()
            .Where(v => !v.IsTemplate && v.Definition.IsKeySchedule && (keyParam == null || v.KeyScheduleParameterName == keyParam))
            .OrderBy(v => v.Name, StringComparer.Ordinal)
            .Select(v => (JsonNode)KeySchedules.Json(ctx.Doc, v));
        return new JsonObject { ["key_schedules"] = new JsonArray(items.ToArray()) };
    }

    private static JsonNode AnnotationTypes(OpContext ctx)
    {
        var dims = new JsonArray();
        foreach (var t in new FilteredElementCollector(ctx.Doc).OfClass(typeof(DimensionType)).Cast<DimensionType>())
        {
            if (t.StyleType is not (DimensionStyleType.Linear or DimensionStyleType.LinearFixed)) continue;
            dims.Add(new JsonObject
            {
                ["id"] = t.Id.Value, ["name"] = t.Name, ["family"] = t.FamilyName, ["style"] = t.StyleType.ToString(),
                ["text_size_mm"] = t.get_Parameter(BuiltInParameter.TEXT_SIZE) is { } ts ? Units.ToMm(ts.AsDouble()) : null,
                ["text_background"] = Background(t) switch { 0 => "opaque", 1 => "transparent", var x => x?.ToString() },
                ["owned"] = Ownership.IsHostCreated(t),
            });
        }
        var mras = new JsonArray();
        foreach (var t in new FilteredElementCollector(ctx.Doc).OfClass(typeof(MultiReferenceAnnotationType)).Cast<MultiReferenceAnnotationType>())
            mras.Add(new JsonObject
            {
                ["id"] = t.Id.Value, ["name"] = t.Name,
                ["dimension_style"] = ctx.Doc.GetElement(t.DimensionStyleId)?.Name,
                ["dimension_style_background"] = ctx.Doc.GetElement(t.DimensionStyleId) is { } ds ? Background(ds) switch { 0 => "opaque", 1 => "transparent", var x => x?.ToString() } : null,
                ["tag_type"] = ctx.Doc.GetElement(t.TagTypeId)?.Name,
            });
        return new JsonObject { ["dimension_types"] = dims, ["multi_rebar_annotation_types"] = mras };
    }

    private static JsonNode CatalogViewTypes(OpContext ctx)
    {
        var kind = Json.Str(ctx.Args, "kind", false);
        var items = new FilteredElementCollector(ctx.Doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
            .Where(v => kind == null || v.ViewFamily.ToString() == kind)
            .OrderBy(v => v.ViewFamily.ToString()).ThenBy(v => v.Name, StringComparer.Ordinal)
            .Select(v => (JsonNode)new JsonObject { ["id"] = v.Id.Value, ["name"] = v.Name, ["view_family"] = v.ViewFamily.ToString() });
        return new JsonObject { ["view_types"] = new JsonArray(items.ToArray()) };
    }

    private static JsonNode CatalogAnnotationTypes(OpContext ctx)
    {
        JsonArray Names(IEnumerable<Element> els) => new(els.OrderBy(e => e.Name, StringComparer.Ordinal)
            .Select(e => (JsonNode)new JsonObject { ["id"] = e.Id.Value, ["name"] = e.Name, ["family"] = (e as ElementType)?.FamilyName }).ToArray());
        return new JsonObject
        {
            ["multi_reference"] = Names(new FilteredElementCollector(ctx.Doc).OfClass(typeof(MultiReferenceAnnotationType)).ToElements()),
            ["spot_elevation"] = Names(new FilteredElementCollector(ctx.Doc).OfClass(typeof(SpotDimensionType)).Cast<SpotDimensionType>()
                .Where(t => t.StyleType == DimensionStyleType.SpotElevation)),
            ["linear_dimension"] = Names(new FilteredElementCollector(ctx.Doc).OfClass(typeof(DimensionType)).Cast<DimensionType>()
                .Where(t => t.StyleType == DimensionStyleType.Linear)),
        };
    }

    private static JsonNode CatalogSchedules(OpContext ctx)
    {
        var contains = Json.Str(ctx.Args, "name_contains", false);
        var items = new FilteredElementCollector(ctx.Doc).OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>()
            .Where(s => !s.IsTemplate && !s.IsTitleblockRevisionSchedule && (contains == null || s.Name.Contains(contains, StringComparison.Ordinal)))
            .OrderBy(s => s.Name, StringComparer.Ordinal)
            .Select(s => (JsonNode)new JsonObject { ["id"] = s.Id.Value, ["name"] = s.Name, ["fields"] = s.Definition.GetFieldCount(),
                ["filters"] = s.Definition.GetFilterCount(), ["owned"] = Ownership.IsHostCreated(s) });
        return new JsonObject { ["schedules"] = new JsonArray(items.ToArray()) };
    }

    private static JsonNode ViewportTypes(OpContext ctx)
    {
        var types = new FilteredElementCollector(ctx.Doc).OfClass(typeof(ElementType)).Cast<ElementType>()
            .Where(t => t.FamilyName == "Viewport" || t.FamilyName == "Видовой экран")
            .Select(t => (JsonNode)new JsonObject { ["id"] = t.Id.Value, ["name"] = t.Name, ["family"] = t.FamilyName }).ToArray();
        return new JsonObject { ["viewport_types"] = new JsonArray(types) };
    }

    /// <summary>Rebar shapes (style, stirrup attachment, hooks) and hook types of the document: what the template offers.</summary>
    private static JsonNode RebarShapes(OpContext ctx)
    {
        var shapes = new FilteredElementCollector(ctx.Doc).OfClass(typeof(RebarShape)).Cast<RebarShape>().OrderBy(x => x.Name, StringComparer.Ordinal)
            .Select(x =>
            {
                var o = new JsonObject { ["name"] = x.Name, ["id"] = x.Id.Value, ["style"] = x.RebarStyle.ToString() };
                try { o["stirrup_attachment"] = x.StirrupTieAttachment.ToString(); } catch { }
                return (JsonNode)o;
            }).ToArray();
        var hooks = new FilteredElementCollector(ctx.Doc).OfClass(typeof(RebarHookType)).Cast<RebarHookType>().OrderBy(x => x.Name, StringComparer.Ordinal)
            .Select(h => (JsonNode)new JsonObject
            {
                ["name"] = h.Name, ["id"] = h.Id.Value, ["style"] = h.Style.ToString(),
                ["angle_deg"] = Math.Round(h.HookAngle * 180 / Math.PI, 3), ["straight_multiplier"] = h.StraightLineMultiplier,
            }).ToArray();
        return new JsonObject { ["shapes"] = new JsonArray(shapes), ["hook_types"] = new JsonArray(hooks), ["shape_count"] = shapes.Length, ["hook_type_count"] = hooks.Length };
    }

    private static JsonNode FloorTypes(OpContext ctx) => new JsonObject
    {
        ["floor_types"] = new JsonArray(new FilteredElementCollector(ctx.Doc).OfClass(typeof(FloorType)).Cast<FloorType>()
            .OrderBy(t => t.Name).Select(t => (JsonNode)Layers(ctx.Doc, t)).ToArray()),
    };
}
