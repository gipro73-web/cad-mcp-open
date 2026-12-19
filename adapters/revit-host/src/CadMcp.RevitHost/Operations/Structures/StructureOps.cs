using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using CadMcp.Host.Core;
using static CadMcp.RevitHost.CatalogJson;

namespace CadMcp.RevitHost;

/// <summary>
/// Structures (STABILIZATION-01 S3 domain module): levels, grids, copies of family, floor and material types, isolated
/// foundations, floors, structural columns and beams, type and instance parameters. Exact names, no substitutions; source
/// types are never modified (owned copies are made).
///  - model.duplicate_floor_type: an owned copy of an exact floor or foundation slab type whose structural layer gets the
///    requested width (total thickness checked) and an exact material;
///  - model.place_structural_column: an exact structural column type placed at a point between a base and a top level with
///    offsets (mm); postcondition on the resulting bottom/top elevations;
///  - model.place_beam: the minimal RC beam probe of KR-02/03 (structural framing).
/// Formerly in Ops, OpsDoc22, OpsKr and OpsModelKr.
/// </summary>
internal static class StructureOps
{
    public static readonly Dictionary<string, Func<OpContext, JsonNode>> Table = new(StringComparer.Ordinal)
    {
        ["model.duplicate_material"] = DuplicateMaterial,
        ["model.create_level"] = CreateLevel,
        ["model.create_grid"] = CreateGrid,
        ["model.duplicate_family_type"] = DuplicateFamilyType,
        ["model.place_isolated_foundation"] = PlaceIsolatedFoundation,
        ["model.set_type_material"] = SetTypeMaterial,
        ["model.set_type_params"] = SetTypeParams,
        ["model.set_instance_params"] = SetInstanceParams,
        ["model.create_floor"] = CreateFloor,
        ["model.place_beam"] = PlaceBeam,
        ["model.duplicate_floor_type"] = DuplicateFloorType,
        ["model.place_structural_column"] = PlaceColumn,
    };

    private static void RequireUniqueName<T>(Document doc, string name, string what) where T : Element
    {
        if (new FilteredElementCollector(doc).OfClass(typeof(T)).Any(e => e.Name == name))
            throw new HostError(ErrorCodes.NameConflict, $"{what} '{name}' already exists; nothing was created.");
    }

    /// <summary>
    /// Material.Duplicate shares the source's appearance/structural/thermal assets (nothing physical is changed or invented;
    /// physical verification stays a separate UNKNOWN). Postcondition: the source material digest is unchanged.
    /// </summary>
    private static JsonNode DuplicateMaterial(OpContext ctx)
    {
        var src = Resolve.Material(ctx.Doc, Json.Obj(ctx.Args, "source", true));
        var newName = Json.Str(ctx.Args, "new_name", true)!;
        var spec = ctx.Args["params"] as JsonObject;
        var existing = new FilteredElementCollector(ctx.Doc).OfClass(typeof(Material)).Cast<Material>().Where(m => m.Name == newName).ToList();
        if (existing.Count > 0)
        {
            if (Json.Str(ctx.Args, "on_existing", false) != "verify")
                throw new HostError(ErrorCodes.NameConflict, $"Material '{newName}' already exists; nothing was created.");
            var ex = existing[0];
            var bad = Params.Mismatches(ex, spec);
            if (bad.Count > 0)
                throw new HostError(ErrorCodes.PostconditionFailed, $"Existing material '{newName}' differs from the requested parameters.", new JsonObject { ["mismatches"] = bad });
            return new JsonObject
            {
                ["existing"] = true, ["verified"] = true, ["material"] = MaterialJson(ctx.Doc, ex), ["owned"] = Ownership.HasStamp(ex),
                ["structural_asset_shared_with_source"] = ex.StructuralAssetId == src.StructuralAssetId,
            };
        }
        var srcDigest = Ownership.Digest(src);
        return ctx.Tx("duplicate material", () =>
        {
            var dup = src.Duplicate(newName) ?? throw new HostError(ErrorCodes.RevitApiError, "Material.Duplicate returned null.");
            var set = Params.SetAll(dup, spec);
            ctx.Doc.Regenerate();
            if (Ownership.Digest(src) != srcDigest)
                throw new HostError(ErrorCodes.PostconditionFailed, $"Source material '{src.Name}' changed during duplication. Rolled back.");
            Ownership.Stamp(dup, ctx.RequestId, "material");
            return (JsonNode)new JsonObject
            {
                ["material"] = MaterialJson(ctx.Doc, dup), ["source_material"] = MaterialJson(ctx.Doc, src),
                ["structural_asset_shared_with_source"] = dup.StructuralAssetId == src.StructuralAssetId,
                ["parameters"] = set,
            };
        });
    }

    private static JsonNode CreateLevel(OpContext ctx)
    {
        var name = Json.Str(ctx.Args, "name", true)!;
        var elev = Json.Dbl(ctx.Args, "elevation_mm", true)!.Value;
        RequireUniqueName<Level>(ctx.Doc, name, "Level");
        return ctx.Tx("create level", () =>
        {
            var l = Level.Create(ctx.Doc, Units.FromMm(elev));
            l.Name = name;
            Ownership.Stamp(l, ctx.RequestId, "level");
            return (JsonNode)new JsonObject { ["level_id"] = l.Id.Value, ["name"] = l.Name, ["elevation_mm"] = Units.ToMm(l.Elevation) };
        });
    }

    private static JsonNode CreateGrid(OpContext ctx)
    {
        var name = Json.Str(ctx.Args, "name", true)!;
        var a = Units.Point(Json.Obj(ctx.Args, "start", true));
        var b = Units.Point(Json.Obj(ctx.Args, "end", true));
        RequireUniqueName<Grid>(ctx.Doc, name, "Grid");
        return ctx.Tx("create grid", () =>
        {
            var g = Grid.Create(ctx.Doc, Line.CreateBound(new XYZ(a.X, a.Y, 0), new XYZ(b.X, b.Y, 0)));
            g.Name = name;
            Ownership.Stamp(g, ctx.RequestId, "grid");
            return (JsonNode)new JsonObject { ["grid_id"] = g.Id.Value, ["name"] = g.Name };
        });
    }

    private static JsonNode DuplicateFamilyType(OpContext ctx)
    {
        var cat = Resolve.Category(Json.Str(ctx.Args, "category", true));
        var source = Resolve.FamilySymbol(ctx.Doc, cat, Json.Obj(ctx.Args, "source", true));
        var newName = Json.Str(ctx.Args, "new_type_name", true)!;
        if (source.Family.GetFamilySymbolIds().Select(i => ctx.Doc.GetElement(i)).Any(s => s.Name == newName))
            throw new HostError(ErrorCodes.NameConflict, $"Type '{newName}' already exists in family '{source.Family.Name}'.");
        var paramSpec = ctx.Args["type_params"] as JsonObject;
        ctx.AllowNonOwnedChange(source.Family);   // a new type is added to the source family (declared, not a cascade)
        return ctx.Tx("duplicate type", () =>
        {
            var dup = (FamilySymbol)source.Duplicate(newName);
            var set = Params.SetAll(dup, paramSpec);
            ctx.Doc.Regenerate();
            Ownership.Stamp(dup, ctx.RequestId, "type");
            return (JsonNode)new JsonObject
            {
                ["type_id"] = dup.Id.Value, ["family"] = dup.Family.Name, ["type"] = dup.Name,
                ["source_type_id"] = source.Id.Value, ["parameters"] = set,
            };
        });
    }

    private static JsonNode PlaceIsolatedFoundation(OpContext ctx)
    {
        var sym = Resolve.FamilySymbol(ctx.Doc, BuiltInCategory.OST_StructuralFoundation, Json.Obj(ctx.Args, "type", true));
        var level = Resolve.Level(ctx.Doc, Json.Str(ctx.Args, "level", true));
        var p = Units.Point(Json.Obj(ctx.Args, "point", true));
        var instParams = ctx.Args["instance_params"] as JsonObject;
        return ctx.Tx("place isolated foundation", () =>
        {
            if (!sym.IsActive) sym.Activate();
            // point.z is an offset from the level (Revit interprets Z this way for level-based placement;
            // passing an absolute elevation double-counted the level in B1a run 1 and was caught by the validator).
            var fi = ctx.Doc.Create.NewFamilyInstance(new XYZ(p.X, p.Y, p.Z), sym, level, StructuralType.Footing);
            ctx.Doc.Regenerate();
            var placedZ = (fi.Location as LocationPoint)?.Point.Z;
            if (placedZ == null || Math.Abs(placedZ.Value - (level.Elevation + p.Z)) > Units.FromMm(0.5))
                throw new HostError(ErrorCodes.RevitApiError,
                    $"Postcondition failed: insertion elevation {(placedZ == null ? "?" : Units.ToMm(placedZ.Value))} mm, expected {Units.ToMm(level.Elevation + p.Z)} mm. Rolled back.");
            var rot = Json.Dbl(ctx.Args, "rotation_deg", false);
            if (rot is { } r && Math.Abs(r) > 1e-9)
                ElementTransformUtils.RotateElement(ctx.Doc, fi.Id, Line.CreateBound(new XYZ(p.X, p.Y, 0), new XYZ(p.X, p.Y, 1)),
                    UnitUtils.ConvertToInternalUnits(r, UnitTypeId.Degrees));
            var set = Params.SetAll(fi, instParams);
            ctx.Doc.Regenerate();
            Ownership.Stamp(fi, ctx.RequestId, "isolated_foundation");
            var bb = fi.get_BoundingBox(null);
            return (JsonNode)new JsonObject
            {
                ["element_id"] = fi.Id.Value, ["type_id"] = sym.Id.Value, ["family"] = sym.Family.Name, ["type"] = sym.Name,
                ["level"] = level.Name, ["parameters"] = set,
                ["sub_components"] = new JsonArray(fi.GetSubComponentIds().Select(i => (JsonNode)JsonValue.Create(i.Value)!).ToArray()),
                ["bbox_with_nested_mm"] = bb == null ? null : new JsonObject { ["min"] = Units.PointJson(bb.Min), ["max"] = Units.PointJson(bb.Max) },
            };
        });
    }

    private static JsonNode SetTypeMaterial(OpContext ctx)
    {
        var type = Resolve.Element<ElementType>(ctx.Doc, Json.Long(ctx.Args, "type_id", true), "Type");
        ctx.RequireModifiable(type, "Type");
        var mat = Resolve.Material(ctx.Doc, Json.Obj(ctx.Args, "material", true));
        var which = Json.Str(ctx.Args, "parameter", true);
        if (which != "structural_material")
            throw new HostError(ErrorCodes.Unsupported, "Only parameter='structural_material' is supported in v0.");
        return ctx.Tx("set type material", () =>
        {
            var p = type.get_Parameter(BuiltInParameter.STRUCTURAL_MATERIAL_PARAM)
                ?? throw new HostError(ErrorCodes.NotFound, "Type has no Structural Material parameter.");
            if (p.IsReadOnly) throw new HostError(ErrorCodes.ParameterReadOnly, "Structural Material is read-only for this type.");
            var before = p.AsElementId().Value;
            if (!p.Set(mat.Id)) throw new HostError(ErrorCodes.RevitApiError, "Revit refused the material.");
            Ownership.Refresh(type);
            return (JsonNode)new JsonObject
            {
                ["type_id"] = type.Id.Value, ["before_material_id"] = before,
                ["material"] = MaterialJson(ctx.Doc, mat),
            };
        });
    }

    private static JsonNode SetTypeParams(OpContext ctx)
    {
        var type = Resolve.Element<ElementType>(ctx.Doc, Json.Long(ctx.Args, "type_id", true), "Type");
        ctx.RequireModifiable(type, "Type");
        var spec = Json.Obj(ctx.Args, "params", true);
        return ctx.Tx("set type params", () =>
        {
            var set = Params.SetAll(type, spec);
            ctx.Doc.Regenerate();
            Ownership.Refresh(type);
            return (JsonNode)new JsonObject { ["type_id"] = type.Id.Value, ["parameters"] = set };
        });
    }

    private static JsonNode SetInstanceParams(OpContext ctx)
    {
        var e = Resolve.Element<Element>(ctx.Doc, Json.Long(ctx.Args, "element_id", true), "Element");
        if (e is ElementType) throw new HostError(ErrorCodes.BadRequest, "Use model.set_type_params for types.");
        ctx.RequireModifiable(e, "Element");
        var spec = Json.Obj(ctx.Args, "params", true);
        return ctx.Tx("set instance params", () =>
        {
            var set = Params.SetAll(e, spec);
            Ownership.Refresh(e);
            return (JsonNode)new JsonObject { ["element_id"] = e.Id.Value, ["parameters"] = set };
        });
    }

    /// <summary>Floor / foundation slab of an exact type on a level from a closed boundary (mm); host for slab reinforcement.</summary>
    private static JsonNode CreateFloor(OpContext ctx)
    {
        var typeName = Json.Str(ctx.Args, "floor_type", true)!;
        var types = new FilteredElementCollector(ctx.Doc).OfClass(typeof(FloorType)).Cast<FloorType>().Where(t => t.Name == typeName).ToList();
        if (types.Count != 1) throw new HostError(types.Count == 0 ? ErrorCodes.NotFound : ErrorCodes.Ambiguous, $"Floor type '{typeName}' not found exactly.");
        var level = Resolve.Level(ctx.Doc, Json.Str(ctx.Args, "level", true));
        var pts = (ctx.Args["boundary_mm"] as JsonArray ?? throw new HostError(ErrorCodes.BadRequest, "boundary_mm required"))
            .Select(n => Units.Point((JsonObject)n!)).Select(q => new XYZ(q.X, q.Y, level.Elevation)).ToList();
        if (pts.Count < 3) throw new HostError(ErrorCodes.BadRequest, "boundary_mm needs at least 3 points.");
        var loop = new CurveLoop();
        for (var i = 0; i < pts.Count; i++) loop.Append(Line.CreateBound(pts[i], pts[(i + 1) % pts.Count]));
        var structural = (bool?)ctx.Args["structural"] ?? true;
        return ctx.Tx("create floor", () =>
        {
            var f = Floor.Create(ctx.Doc, new List<CurveLoop> { loop }, types[0].Id, level.Id, structural, null, 0.0);
            if (Json.Str(ctx.Args, "mark", false) is { } mark) f.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.Set(mark);
            ctx.Doc.Regenerate();
            Ownership.Stamp(f, ctx.RequestId, "floor");
            return (JsonNode)new JsonObject { ["element_id"] = f.Id.Value, ["floor_type"] = types[0].Name, ["level"] = level.Name,
                ["thickness_mm"] = Units.ToMm(types[0].get_Parameter(BuiltInParameter.FLOOR_ATTR_DEFAULT_THICKNESS_PARAM)?.AsDouble() ?? 0) };
        });
    }

    /// <summary>Structural framing (beam) of an exact type along a line at a level (z = level elevation + z_offset_mm).</summary>
    private static JsonNode PlaceBeam(OpContext ctx)
    {
        var sym = Resolve.FamilySymbol(ctx.Doc, BuiltInCategory.OST_StructuralFraming, Json.Obj(ctx.Args, "type", true));
        var level = Resolve.Level(ctx.Doc, Json.Str(ctx.Args, "level", true));
        var z = level.Elevation + Units.FromMm(Json.Dbl(ctx.Args, "z_offset_mm", false) ?? 0);
        var a = Units.Point(Json.Obj(ctx.Args, "start", true));
        var b = Units.Point(Json.Obj(ctx.Args, "end", true));
        var p0 = new XYZ(a.X, a.Y, z);
        var p1 = new XYZ(b.X, b.Y, z);
        if (p0.DistanceTo(p1) < Units.FromMm(100)) throw new HostError(ErrorCodes.BadRequest, "Beam shorter than 100 mm.");
        var instParams = ctx.Args["instance_params"] as JsonObject;
        return ctx.Tx("place beam", () =>
        {
            if (!sym.IsActive) sym.Activate();
            var fi = ctx.Doc.Create.NewFamilyInstance(Line.CreateBound(p0, p1), sym, level, StructuralType.Beam);
            var set = Params.SetAll(fi, instParams);
            ctx.Doc.Regenerate();
            var bb = fi.get_BoundingBox(null) ?? throw new HostError(ErrorCodes.RevitApiError, "The beam has no bounds.");
            Ownership.Stamp(fi, ctx.RequestId, "beam");
            return (JsonNode)new JsonObject
            {
                ["element_id"] = fi.Id.Value, ["type_id"] = sym.Id.Value, ["family"] = sym.Family.Name, ["type"] = sym.Name, ["parameters"] = set,
                ["bbox_mm"] = new JsonObject { ["min"] = Units.PointJson(bb.Min), ["max"] = Units.PointJson(bb.Max) },
                ["length_mm"] = Units.ToMm(p0.DistanceTo(p1)),
            };
        });
    }

    private static JsonNode DuplicateFloorType(OpContext ctx)
    {
        var srcName = Json.Str(ctx.Args, "source", true)!;
        var newName = Json.Str(ctx.Args, "new_name", true)!;
        var thick = Units.FromMm(Json.Dbl(ctx.Args, "thickness_mm", true)!.Value);
        var all = new FilteredElementCollector(ctx.Doc).OfClass(typeof(FloorType)).Cast<FloorType>().ToList();
        // the same name may exist as a floor and as a foundation slab type (Weandrevit: 'В25 300мм'): foundation_slab selects
        var fs = (bool?)ctx.Args["foundation_slab"];
        var src = all.Where(t => t.Name == srcName && (fs == null || t.IsFoundationSlab == fs)).ToList();
        if (src.Count != 1) throw new HostError(src.Count == 0 ? ErrorCodes.NotFound : ErrorCodes.Ambiguous, $"Floor type '{srcName}' not found exactly.");
        if (all.Any(t => t.Name == newName)) throw new HostError(ErrorCodes.NameConflict, $"Floor type '{newName}' already exists.");
        Material? mat = null;
        if (Json.Str(ctx.Args, "material", false) is { } mn)
        {
            var ms = new FilteredElementCollector(ctx.Doc).OfClass(typeof(Material)).Cast<Material>().Where(m => m.Name == mn).ToList();
            if (ms.Count != 1) throw new HostError(ms.Count == 0 ? ErrorCodes.NotFound : ErrorCodes.Ambiguous, $"Material '{mn}' not found exactly.");
            mat = ms[0];
        }
        var cs0 = src[0].GetCompoundStructure() ?? throw new HostError(ErrorCodes.Unsupported, "The source type has no compound structure.");
        var structural = Enumerable.Range(0, cs0.LayerCount).Where(i => cs0.GetLayerFunction(i) == MaterialFunctionAssignment.Structure).ToList();
        if (structural.Count != 1)
            throw new HostError(ErrorCodes.Unsupported, $"The source type must have exactly one structural layer ({structural.Count}).");
        var si = structural[0];
        var others = Enumerable.Range(0, cs0.LayerCount).Where(i => i != si).Sum(i => cs0.GetLayerWidth(i));
        if (thick - others <= Units.FromMm(1))
            throw new HostError(ErrorCodes.BadRequest, $"Thickness {Units.ToMm(thick)} mm leaves no structural layer (other layers {Units.ToMm(others)} mm).");
        return ctx.Tx("duplicate floor type", () =>
        {
            var dup = (FloorType)src[0].Duplicate(newName);
            var cs = dup.GetCompoundStructure();
            cs.SetLayerWidth(si, thick - others);
            if (mat != null) cs.SetMaterialId(si, mat.Id);
            dup.SetCompoundStructure(cs);
            ctx.Doc.Regenerate();
            var now = dup.GetCompoundStructure().GetWidth();
            if (Math.Abs(now - thick) > Units.FromMm(0.01))
                throw new HostError(ErrorCodes.PostconditionFailed, $"Type thickness {Units.ToMm(now)} mm, expected {Units.ToMm(thick)} mm. Rolled back.");
            Ownership.Stamp(dup, ctx.RequestId, "floor_type");
            var res = Layers(ctx.Doc, dup);
            res["source"] = srcName;
            return (JsonNode)res;
        });
    }

    private static JsonNode PlaceColumn(OpContext ctx)
    {
        var sym = Resolve.FamilySymbol(ctx.Doc, BuiltInCategory.OST_StructuralColumns, Json.Obj(ctx.Args, "type", true));
        var baseLevel = Resolve.Level(ctx.Doc, Json.Str(ctx.Args, "base_level", true));
        var topLevel = Resolve.Level(ctx.Doc, Json.Str(ctx.Args, "top_level", false) ?? baseLevel.Name);
        var baseOff = Units.FromMm(Json.Dbl(ctx.Args, "base_offset_mm", false) ?? 0);
        var topOff = Units.FromMm(Json.Dbl(ctx.Args, "top_offset_mm", true)!.Value);
        var p = Units.Point(Json.Obj(ctx.Args, "point", true));
        var bottom = baseLevel.Elevation + baseOff;
        var top = topLevel.Elevation + topOff;
        if (top - bottom < Units.FromMm(10)) throw new HostError(ErrorCodes.BadRequest, "The column top must be above its bottom.");
        var instParams = ctx.Args["instance_params"] as JsonObject;
        return ctx.Tx("place structural column", () =>
        {
            if (!sym.IsActive) sym.Activate();
            var fi = ctx.Doc.Create.NewFamilyInstance(new XYZ(p.X, p.Y, baseLevel.Elevation), sym, baseLevel, StructuralType.Column);
            fi.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_PARAM)?.Set(baseLevel.Id);
            fi.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM)?.Set(baseOff);
            fi.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_PARAM)?.Set(topLevel.Id);
            fi.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM)?.Set(topOff);
            var set = Params.SetAll(fi, instParams);
            ctx.Doc.Regenerate();
            var bb = fi.get_BoundingBox(null) ?? throw new HostError(ErrorCodes.RevitApiError, "The column has no bounds.");
            if (Math.Abs(bb.Min.Z - bottom) > Units.FromMm(0.5) || Math.Abs(bb.Max.Z - top) > Units.FromMm(0.5))
                throw new HostError(ErrorCodes.PostconditionFailed,
                    $"Column spans {Units.ToMm(bb.Min.Z)}..{Units.ToMm(bb.Max.Z)} mm, expected {Units.ToMm(bottom)}..{Units.ToMm(top)} mm. Rolled back.");
            Ownership.Stamp(fi, ctx.RequestId, "structural_column");
            return (JsonNode)new JsonObject
            {
                ["element_id"] = fi.Id.Value, ["type_id"] = sym.Id.Value, ["family"] = sym.Family.Name, ["type"] = sym.Name,
                ["bottom_mm"] = Units.ToMm(bb.Min.Z), ["top_mm"] = Units.ToMm(bb.Max.Z), ["parameters"] = set,
                ["bbox_mm"] = new JsonObject { ["min"] = Units.PointJson(bb.Min), ["max"] = Units.PointJson(bb.Max) },
            };
        });
    }
}
