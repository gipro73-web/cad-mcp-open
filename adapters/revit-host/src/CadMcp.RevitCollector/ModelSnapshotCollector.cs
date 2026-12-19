using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using CadMcp.Host.Core.Collector;
using static CadMcp.RevitCollector.CollectorHelpers;

namespace CadMcp.RevitCollector;

/// <summary>
/// Strictly read-only native C# Revit 2027 port of <c>research/revit-mcp-external/claude/scripts/collector.py</c>
/// (DM-05 Part B). Produces the exact independent model/drawing/schedule/geometry JSON snapshot consumed by
/// <c>kzh-pad-footing</c>, <c>kzh-pad-footing-drawing</c>, <c>vrs-completeness</c>, <c>kzh-footing</c>,
/// and <c>kzh-drawing</c> without Python or pyRevit.
/// </summary>
internal static class ModelSnapshotCollector
{
    public const string SnapshotVersion = "cadmcp-model-snapshot-v1";
    private const double CubicFeetToCubicMeters = 0.0283168466;
    private static readonly Guid ClassCodeGuid = new("32a47c7f-e91d-4a8e-bf24-927cb679b4d1");

    private static readonly string[] RebarNamedParams =
    [
        "ADSK_Позиция",
        "Арм.Группа ВРС",
        "Расч_Метка основы",
    ];

    private const string LinearMassParam = "ADSK_Масса на единицу длины";

    private static readonly string[] BarTypeTextParams =
    [
        "ADSK_Наименование",
        "ADSK_Обозначение",
    ];

    private static readonly string[] MaterialAdskParams =
    [
        "ADSK_Класс бетона",
        "ADSK_Марка материала",
        "ADSK_Материал наименование",
        "ADSK_Материал обозначение",
    ];

    private static readonly string[] FoundationDimParams =
    [
        "Уступ 1_Длина",
        "Уступ 1_Ширина",
        "Уступ 1_Высота",
        "Подколонник_Длина",
        "Подколонник_Ширина",
        "Подколонник_Высота",
    ];

    private static readonly string[] TitleBlockIntParams =
    [
        "Формат А",
        "Кратность",
        "Книжная ориентация",
    ];

    public static JsonObject Collect(Document doc, CollectorRequest req)
    {
        var include = req.EffectiveInclude;
        bool Incl(string? name) =>
            !string.IsNullOrEmpty(name) && include.Any(k => name.Contains(k, StringComparison.Ordinal));

        var res = new JsonObject
        {
            ["title"] = doc.Title,
            ["path_name"] = Path.GetFileName(doc.PathName ?? ""),
            ["project_name"] = doc.ProjectInformation?.Name,
            ["project_number"] = doc.ProjectInformation?.Number,
            ["is_workshared"] = doc.IsWorkshared,
        };

        // 1. Levels
        var levels = new JsonArray();
        foreach (var lvl in new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>())
        {
            levels.Add(new JsonObject
            {
                ["id"] = Idv(lvl.Id),
                ["name"] = SafeName(lvl),
                ["elevation_mm"] = Mm3(lvl.Elevation),
            });
        }
        res["levels"] = levels;

        // 2. Grids (with view-specific extents/bubbles on matching plan-like views)
        var allViews = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate).ToList();
        var planLikeViews = allViews.Where(v => IsPlanLike(v) && Incl(SafeName(v))).ToList();
        var floorPlans = allViews.Where(v => v.ViewType is ViewType.FloorPlan or ViewType.EngineeringPlan && Incl(SafeName(v))).ToList();

        var grids = new JsonArray();
        foreach (var g in new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>())
        {
            var curve = g.Curve;
            var inViews = new JsonArray();
            foreach (var v in planLikeViews)
            {
                try
                {
                    var curves = g.GetCurvesInView(DatumExtentType.ViewSpecific, v);
                    if (curves is null || curves.Count == 0) continue;
                    inViews.Add(new JsonObject
                    {
                        ["view"] = SafeName(v),
                        ["start"] = Pt(curves[0].GetEndPoint(0)),
                        ["end"] = Pt(curves[0].GetEndPoint(1)),
                        ["head_start"] = g.IsBubbleVisibleInView(DatumEnds.End0, v),
                        ["head_end"] = g.IsBubbleVisibleInView(DatumEnds.End1, v),
                        ["hidden"] = g.IsHidden(v),
                    });
                }
                catch (Exception ex)
                {
                    inViews.Add(new JsonObject { ["view"] = SafeName(v), ["error"] = ex.Message });
                }
            }
            grids.Add(new JsonObject
            {
                ["id"] = Idv(g.Id),
                ["name"] = SafeName(g),
                ["start"] = Pt(curve.GetEndPoint(0)),
                ["end"] = Pt(curve.GetEndPoint(1)),
                ["in_views"] = inViews,
            });
        }
        res["grids"] = grids;

        // 3. Foundations (solids, triangulated solid_mesh, materials, dimensions, cover, visible_curves_by_view)
        var opts = new Options { DetailLevel = ViewDetailLevel.Fine, ComputeReferences = false };
        var foundations = new JsonArray();
        foreach (var f in new FilteredElementCollector(doc)
                     .OfCategory(BuiltInCategory.OST_StructuralFoundation)
                     .WhereElementIsNotElementType())
        {
            var sym = doc.GetElement(f.GetTypeId()) as FamilySymbol;
            var typeEl = doc.GetElement(f.GetTypeId());
            var d = new JsonObject
            {
                ["id"] = Idv(f.Id),
                ["unique_id"] = f.UniqueId,
                ["family"] = sym is not null ? SafeName(sym.Family) : null,
                ["type"] = SafeName(typeEl),
                ["type_id"] = Idv(f.GetTypeId()),
                ["mark"] = PVal(f, BuiltInParameter.ALL_MODEL_MARK),
                ["level"] = PVal(f, BuiltInParameter.FAMILY_LEVEL_PARAM),
                ["bbox_with_nested"] = BBox(f, null),
                ["location"] = f.Location is LocationPoint lp ? Pt(lp.Point) : null,
            };

            var volParam = PNum(f, BuiltInParameter.HOST_VOLUME_COMPUTED);
            d["volume_param_m3"] = volParam.HasValue ? RoundEven(volParam.Value * CubicFeetToCubicMeters, 4) : null;

            var solidList = ExtractSolids(f, opts);
            d["solid_count"] = solidList.Count;
            d["solid_volume_m3"] = RoundEven(solidList.Sum(s => s.Volume) * CubicFeetToCubicMeters, 4);

            if (solidList.Count > 0)
            {
                var pts = new List<XYZ>();
                var matIds = new SortedSet<long>();
                var verts = new JsonArray();
                var tris = new JsonArray();
                var vIndex = new Dictionary<(double X, double Y, double Z), int>();

                foreach (var s in solidList)
                {
                    foreach (Edge edge in s.Edges)
                    {
                        foreach (var p in edge.Tessellate())
                            pts.Add(p);
                    }
                    foreach (Face face in s.Faces)
                    {
                        matIds.Add(Idv(face.MaterialElementId));
                        var mesh = face.Triangulate();
                        if (mesh is null) continue;
                        for (var ti = 0; ti < mesh.NumTriangles; ti++)
                        {
                            var tr = mesh.get_Triangle(ti);
                            var triIds = new JsonArray();
                            for (var k = 0; k < 3; k++)
                            {
                                var v = tr.get_Vertex(k);
                                var key = (X: Mm3(v.X), Y: Mm3(v.Y), Z: Mm3(v.Z));
                                if (!vIndex.TryGetValue(key, out var idx))
                                {
                                    idx = verts.Count;
                                    vIndex[key] = idx;
                                    verts.Add(new JsonArray { key.X, key.Y, key.Z });
                                }
                                triIds.Add(idx);
                            }
                            tris.Add(triIds);
                        }
                    }
                }

                if (pts.Count > 0)
                {
                    d["solid_extent"] = new JsonObject
                    {
                        ["min"] = new JsonArray { Mm3(pts.Min(p => p.X)), Mm3(pts.Min(p => p.Y)), Mm3(pts.Min(p => p.Z)) },
                        ["max"] = new JsonArray { Mm3(pts.Max(p => p.X)), Mm3(pts.Max(p => p.Y)), Mm3(pts.Max(p => p.Z)) },
                    };
                }
                var smArr = new JsonArray();
                foreach (var mid in matIds) smArr.Add(mid);
                d["solid_materials"] = smArr;
                d["solid_mesh"] = new JsonObject
                {
                    ["vertices_mm"] = verts,
                    ["triangles"] = tris,
                    ["source"] = "Face.Triangulate() of the instance solids",
                };
            }

            var mats = new JsonArray();
            foreach (var mid in f.GetMaterialIds(false))
            {
                var mi = MaterialInfo(doc, mid);
                if (mi is not null)
                {
                    mi["volume_m3"] = RoundEven(f.GetMaterialVolume(mid) * CubicFeetToCubicMeters, 4);
                    mats.Add(mi);
                }
            }
            d["materials"] = mats;

            if (typeEl is not null)
            {
                var sm = typeEl.get_Parameter(BuiltInParameter.STRUCTURAL_MATERIAL_PARAM);
                d["type_structural_material"] = sm is not null ? MaterialInfo(doc, sm.AsElementId()) : null;
                var dims = new JsonObject();
                foreach (var pn in FoundationDimParams)
                {
                    var p = typeEl.LookupParameter(pn);
                    if (p is not null && p.StorageType == StorageType.Double)
                        dims[pn] = Mm3(p.AsDouble());
                }
                d["type_dimensions_mm"] = dims;
            }

            d["cover"] = new JsonObject
            {
                ["top"] = PVal(f, BuiltInParameter.CLEAR_COVER_TOP),
                ["bottom"] = PVal(f, BuiltInParameter.CLEAR_COVER_BOTTOM),
                ["other"] = PVal(f, BuiltInParameter.CLEAR_COVER_OTHER),
            };

            if (f is FamilyInstance fi)
            {
                try
                {
                    var subs = new JsonArray();
                    foreach (var sid in fi.GetSubComponentIds()) subs.Add(Idv(sid));
                    d["sub_components"] = subs;
                }
                catch { }
            }

            var visCurves = new JsonObject();
            foreach (var pv in floorPlans)
            {
                var pvName = SafeName(pv) ?? "";
                try
                {
                    var o2 = new Options { View = pv, ComputeReferences = false };
                    var segs = new JsonArray();
                    WalkViewCurves(doc, f.get_Geometry(o2), segs);
                    visCurves[pvName] = segs;
                }
                catch (Exception ex)
                {
                    visCurves[pvName] = "ERR " + ex.Message;
                }
            }
            d["visible_curves_by_view"] = visCurves;
            foundations.Add(d);
        }
        res["foundations"] = foundations;

        // 4. RebarBarTypes
        var barTypes = new JsonArray();
        foreach (var bt in new FilteredElementCollector(doc).OfClass(typeof(RebarBarType)).Cast<RebarBarType>())
        {
            var btObj = new JsonObject
            {
                ["id"] = Idv(bt.Id),
                ["name"] = SafeName(bt),
                ["nominal_diameter_mm"] = SafeMm3(() => bt.BarNominalDiameter),
                ["model_diameter_mm"] = SafeMm3(() => bt.BarModelDiameter),
                ["class_code"] = SharedNum(bt, ClassCodeGuid),
                ["material"] = BarMaterialName(doc, bt),
            };

            try
            {
                var lp = bt.LookupParameter(LinearMassParam);
                if (lp is not null && lp.HasValue)
                {
                    var v = lp.AsDouble();
                    try
                    {
                        if (lp.Definition?.GetDataType() == SpecTypeId.MassPerUnitLength)
                            v = UnitUtils.ConvertFromInternalUnits(v, UnitTypeId.KilogramsPerMeter);
                    }
                    catch { }
                    btObj["linear_mass_kg_m"] = v;
                }
            }
            catch (Exception ex)
            {
                btObj["linear_mass_kg_m"] = "ERR " + ex.Message;
            }

            var tParams = new JsonObject();
            foreach (var n in BarTypeTextParams)
                tParams[n] = NamedVal(bt, n);
            tParams["Description"] = PVal(bt, BuiltInParameter.ALL_MODEL_DESCRIPTION);
            btObj["params"] = tParams;

            var allP = new JsonObject();
            foreach (Parameter prm in bt.Parameters)
            {
                try
                {
                    var key = (prm.Definition?.Name ?? "") + "#" + Idv(prm.Id);
                    allP[key] = prm.StorageType != StorageType.String ? prm.AsValueString() : prm.AsString();
                }
                catch { }
            }
            btObj["all_params"] = allP;
            barTypes.Add(btObj);
        }
        res["bar_types"] = barTypes;

        // 5. Rebar instances
        var allRebar = new FilteredElementCollector(doc).OfClass(typeof(Rebar)).Cast<Rebar>().ToList();
        var rebars = new JsonArray();
        foreach (var r in allRebar)
        {
            var bt = doc.GetElement(r.GetTypeId()) as RebarBarType;
            var layoutStr = r.LayoutRule.ToString();
            var named = new JsonObject();
            foreach (var n in RebarNamedParams)
                named[n] = NamedVal(r, n);

            var positions = new JsonArray();
            for (var i = 0; i < r.NumberOfBarPositions; i++)
            {
                try
                {
                    var curves = r.GetTransformedCenterlineCurves(false, true, true, MultiplanarOption.IncludeOnlyPlanarCurves, i);
                    var barSegs = new JsonArray();
                    foreach (var c in curves)
                        barSegs.Add(new JsonArray { Pt(c.GetEndPoint(0)), Pt(c.GetEndPoint(1)) });
                    positions.Add(barSegs);
                }
                catch (Exception ex)
                {
                    positions.Add("ERR " + ex.Message);
                }
            }

            JsonNode constraintsNode;
            try
            {
                var mgr = r.GetRebarConstraintsManager();
                var cons = new JsonArray();
                foreach (var h in mgr.GetAllHandles())
                {
                    try
                    {
                        var cc = mgr.GetCurrentConstraintOnHandle(h);
                        cons.Add(new JsonObject
                        {
                            ["handle"] = h.GetHandleType().ToString(),
                            ["constraint"] = cc?.GetConstraintType().ToString(),
                            ["cover_type"] = null,
                        });
                    }
                    catch (Exception ex)
                    {
                        cons.Add(new JsonObject { ["handle"] = "ERR " + ex.Message });
                    }
                }
                constraintsNode = cons;
            }
            catch (Exception ex)
            {
                constraintsNode = "ERR " + ex.Message;
            }

            string? shapeName = null;
            try { shapeName = SafeName(doc.GetElement(r.GetShapeId())); } catch { }

            rebars.Add(new JsonObject
            {
                ["id"] = Idv(r.Id),
                ["host_id"] = Idv(r.GetHostId()),
                ["bar_type"] = SafeName(bt),
                ["bar_type_id"] = Idv(r.GetTypeId()),
                ["model_bar_diameter_mm"] = bt is not null ? SafeMm3(() => bt.BarModelDiameter) : null,
                ["nominal_diameter_mm"] = bt is not null ? SafeMm3(() => bt.BarNominalDiameter) : null,
                ["bar_material"] = MaterialInfo(doc, BarMaterialId(bt)),
                ["layout_rule"] = layoutStr,
                ["quantity"] = r.Quantity,
                ["num_positions"] = r.NumberOfBarPositions,
                ["max_spacing_mm"] = layoutStr != "Single" ? SafeMm3(() => r.MaxSpacing) : null,
                ["array_length_mm"] = layoutStr != "Single" ? SafeMm3(() => r.IsRebarShapeDriven() ? r.GetShapeDrivenAccessor().ArrayLength : 0.0) : null,
                ["bar_length_mm"] = PNumMm3(r, BuiltInParameter.REBAR_ELEM_LENGTH),
                ["total_length_mm"] = PNumMm3(r, BuiltInParameter.REBAR_ELEM_TOTAL_LENGTH),
                ["mark"] = PVal(r, BuiltInParameter.ALL_MODEL_MARK),
                ["partition"] = PVal(r, BuiltInParameter.NUMBER_PARTITION_PARAM),
                ["host_mark"] = PVal(r, BuiltInParameter.REBAR_ELEM_HOST_MARK),
                ["type_class_code"] = bt is not null ? SharedNum(bt, ClassCodeGuid) : null,
                ["named_params"] = named,
                ["shape"] = shapeName,
                ["positions"] = positions,
                ["constraints"] = constraintsNode,
            });
        }
        res["rebar"] = rebars;

        string? ViewName(ElementId vid) => SafeName(doc.GetElement(vid));

        // 6. Dimensions (excluding SpotDimension)
        var dimsArr = new JsonArray();
        foreach (var dm in new FilteredElementCollector(doc).OfClass(typeof(Dimension)).Cast<Dimension>())
        {
            if (dm is SpotDimension) continue;
            JsonNode refsNode;
            try
            {
                var rArr = new JsonArray();
                foreach (Reference rf in dm.References)
                {
                    var rr = new JsonObject
                    {
                        ["element_id"] = Idv(rf.ElementId),
                        ["ref_type"] = rf.ElementReferenceType.ToString(),
                    };
                    try { rr["stable"] = rf.ConvertToStableRepresentation(doc); } catch { }
                    rArr.Add(rr);
                }
                refsNode = rArr;
            }
            catch (Exception ex)
            {
                refsNode = "ERR " + ex.Message;
            }

            JsonNode? valNode = null;
            try
            {
                if (dm.Value.HasValue)
                {
                    valNode = Mm3(dm.Value.Value);
                }
                else
                {
                    var segVals = new JsonArray();
                    foreach (DimensionSegment seg in dm.Segments)
                        segVals.Add(seg.Value.HasValue ? JsonValue.Create(Mm3(seg.Value.Value)) : null);
                    valNode = segVals;
                }
            }
            catch { }

            JsonArray? dirNode = null;
            try
            {
                if (dm.Curve is Line ln)
                    dirNode = new JsonArray { RoundEven(ln.Direction.X, 6), RoundEven(ln.Direction.Y, 6), RoundEven(ln.Direction.Z, 6) };
            }
            catch { }

            JsonArray? textsNode = null;
            try
            {
                textsNode = new JsonArray();
                if (dm.NumberOfSegments > 0)
                {
                    foreach (DimensionSegment seg in dm.Segments)
                        textsNode.Add(seg.ValueString);
                }
                else
                {
                    textsNode.Add(dm.ValueString);
                }
            }
            catch { }

            var ov = doc.GetElement(dm.OwnerViewId) as View;
            dimsArr.Add(new JsonObject
            {
                ["id"] = Idv(dm.Id),
                ["type"] = SafeName(doc.GetElement(dm.GetTypeId())),
                ["view"] = ViewName(dm.OwnerViewId),
                ["value_mm"] = valNode,
                ["references"] = refsNode,
                ["direction"] = dirNode,
                ["value_text"] = textsNode,
                ["bbox_view"] = ov is not null ? BBox(dm, ov) : null,
            });
        }
        res["dimensions"] = dimsArr;

        // 7. SpotDimensions
        var spotsArr = new JsonArray();
        foreach (var s in new FilteredElementCollector(doc).OfClass(typeof(SpotDimension)).Cast<SpotDimension>())
        {
            var item = new JsonObject
            {
                ["id"] = Idv(s.Id),
                ["view"] = ViewName(s.OwnerViewId),
                ["category"] = SafeCategoryName(s.Category),
                ["type"] = SafeName(doc.GetElement(s.GetTypeId())),
            };
            try { item["value_text"] = s.ValueString; } catch { item["value_text"] = null; }
            try { item["value_m"] = s.Value.HasValue ? RoundEven(s.Value.Value * 0.3048, 6) : null; } catch { item["value_m"] = null; }
            try { item["origin"] = Pt(s.Origin); } catch { item["origin"] = null; }
            try
            {
                var lp = s.get_Parameter(BuiltInParameter.SPOT_DIM_LEADER);
                item["has_leader"] = lp is not null ? lp.AsInteger() != 0 : null;
            }
            catch { item["has_leader"] = null; }
            try { item["leader_end"] = Pt(s.LeaderEndPosition); } catch { item["leader_end"] = null; }
            try { item["leader_shoulder"] = Pt(s.LeaderShoulderPosition); } catch { item["leader_shoulder"] = null; }
            try { item["text_position"] = Pt(s.TextPosition); } catch { item["text_position"] = null; }

            var refs = new JsonArray();
            try
            {
                foreach (Reference rf in s.References)
                {
                    refs.Add(new JsonObject
                    {
                        ["element_id"] = Idv(rf.ElementId),
                        ["stable"] = rf.ConvertToStableRepresentation(doc),
                    });
                }
            }
            catch { }
            item["references"] = refs;
            spotsArr.Add(item);
        }
        res["spot_dimensions"] = spotsArr;

        // 8. Tags, MRA, TextNotes, DetailCurves
        var tagsArr = new JsonArray();
        foreach (var t in new FilteredElementCollector(doc).OfClass(typeof(IndependentTag)).Cast<IndependentTag>())
        {
            JsonArray? tagged = null;
            try
            {
                tagged = new JsonArray();
                foreach (var tid in t.GetTaggedLocalElementIds()) tagged.Add(Idv(tid));
            }
            catch { }
            tagsArr.Add(new JsonObject
            {
                ["id"] = Idv(t.Id),
                ["view"] = ViewName(t.OwnerViewId),
                ["category"] = SafeCategoryName(t.Category),
                ["type"] = SafeName(doc.GetElement(t.GetTypeId())),
                ["tagged"] = tagged,
                ["text"] = t.TagText,
                ["has_leader"] = t.HasLeader,
            });
        }
        res["tags"] = tagsArr;

        var mraArr = new JsonArray();
        foreach (var m in new FilteredElementCollector(doc).OfClass(typeof(MultiReferenceAnnotation)).Cast<MultiReferenceAnnotation>())
        {
            mraArr.Add(new JsonObject
            {
                ["id"] = Idv(m.Id),
                ["view"] = ViewName(m.OwnerViewId),
                ["tag_id"] = Idv(m.TagId),
                ["dimension_id"] = Idv(m.DimensionId),
            });
        }
        res["multi_reference_annotations"] = mraArr;

        var notesArr = new JsonArray();
        foreach (var tn in new FilteredElementCollector(doc).OfClass(typeof(TextNote)).Cast<TextNote>())
        {
            var txt = tn.Text ?? "";
            notesArr.Add(new JsonObject
            {
                ["id"] = Idv(tn.Id),
                ["view"] = ViewName(tn.OwnerViewId),
                ["text"] = txt.Length > 80 ? txt[..80] : txt,
            });
        }
        res["text_notes"] = notesArr;

        var detailCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var ce in new FilteredElementCollector(doc).OfClass(typeof(CurveElement)).Cast<CurveElement>())
        {
            try
            {
                if (!ce.ViewSpecific) continue;
                var vn = ViewName(ce.OwnerViewId) ?? "";
                detailCounts[vn] = detailCounts.GetValueOrDefault(vn) + 1;
            }
            catch { }
        }
        var detailObj = new JsonObject();
        foreach (var (k, v) in detailCounts) detailObj[k] = v;
        res["detail_curves_by_view"] = detailObj;

        // 9. Views
        var viewsArr = new JsonArray();
        foreach (var v in allViews)
        {
            if (v.ViewType is not (ViewType.FloorPlan or ViewType.EngineeringPlan or ViewType.Section or ViewType.Detail
                or ViewType.ThreeD or ViewType.Elevation or ViewType.CeilingPlan))
                continue;
            var vName = SafeName(v);
            if (!(Incl(vName) || v.ViewType is ViewType.Section or ViewType.Detail))
                continue;

            var item = new JsonObject
            {
                ["id"] = Idv(v.Id),
                ["name"] = vName,
                ["type"] = v.ViewType.ToString(),
                ["scale"] = v.Scale,
                ["crop_active"] = v.CropBoxActive,
                ["template_id"] = Idv(v.ViewTemplateId),
            };
            try
            {
                var cb = v.CropBox;
                item["crop_min"] = Pt(cb.Min);
                item["crop_max"] = Pt(cb.Max);
                var vd = v.ViewDirection;
                item["view_direction"] = new JsonArray { RoundEven(vd.X, 6), RoundEven(vd.Y, 6), RoundEven(vd.Z, 6) };
                if (v.ViewType == ViewType.Section)
                {
                    var toward = cb.Transform.BasisZ.DotProduct(vd) > 0;
                    item["cut_point"] = Pt(cb.Transform.OfPoint(new XYZ(0, 0, toward ? cb.Max.Z : cb.Min.Z)));
                    item["far_point"] = Pt(cb.Transform.OfPoint(new XYZ(0, 0, toward ? cb.Min.Z : cb.Max.Z)));
                }
            }
            catch { }
            try { item["level"] = SafeName(v.GenLevel); } catch { }
            try
            {
                item["detail_level"] = v.DetailLevel.ToString();
                var flt = new JsonArray();
                foreach (var fid in v.GetFilters())
                {
                    var fe = doc.GetElement(fid);
                    var o = v.GetFilterOverrides(fid);
                    flt.Add(new JsonObject
                    {
                        ["name"] = SafeName(fe),
                        ["visible"] = v.GetFilterVisibility(fid),
                        ["proj_w"] = o.ProjectionLineWeight,
                        ["cut_w"] = o.CutLineWeight,
                        ["color"] = Rgb(o.ProjectionLineColor),
                    });
                }
                item["filters"] = flt;

                var cats = new JsonObject();
                foreach (var (key, bic) in new[]
                {
                    ("rebar", BuiltInCategory.OST_Rebar),
                    ("structural_foundations", BuiltInCategory.OST_StructuralFoundation),
                    ("dimensions", BuiltInCategory.OST_Dimensions),
                    ("grids", BuiltInCategory.OST_Grids),
                })
                {
                    var o = v.GetCategoryOverrides(new ElementId(bic));
                    cats[key] = new JsonObject
                    {
                        ["proj_w"] = o.ProjectionLineWeight,
                        ["cut_w"] = o.CutLineWeight,
                        ["detail"] = o.DetailLevel.ToString(),
                    };
                }
                item["category_overrides"] = cats;

                var hiddenRebar = new JsonArray();
                foreach (var rr in allRebar)
                {
                    if (rr.IsHidden(v)) hiddenRebar.Add(Idv(rr.Id));
                }
                item["hidden_rebar_ids"] = hiddenRebar;
            }
            catch (Exception ex)
            {
                item["filters_error"] = ex.Message;
            }
            viewsArr.Add(item);
        }
        res["views"] = viewsArr;

        // 10. Schedules (QA schedules matching collector.py)
        var schedsArr = new JsonArray();
        foreach (var s in new FilteredElementCollector(doc).OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>())
        {
            if (s.IsTemplate || s.IsTitleblockRevisionSchedule) continue;
            var sName = SafeName(s) ?? "";
            if (!sName.Contains("QA", StringComparison.Ordinal)) continue;

            var dfn = s.Definition;
            var fields = new JsonArray();
            for (var i = 0; i < dfn.GetFieldCount(); i++)
            {
                var fl = dfn.GetField(i);
                fields.Add(new JsonObject
                {
                    ["name"] = fl.GetName(),
                    ["heading"] = fl.ColumnHeading,
                    ["hidden"] = fl.IsHidden,
                });
            }

            var filters = new JsonArray();
            for (var i = 0; i < dfn.GetFilterCount(); i++)
            {
                var ff = dfn.GetFilter(i);
                JsonNode? fv = null;
                try
                {
                    if (ff.IsStringValue) fv = ff.GetStringValue();
                    else if (ff.IsDoubleValue) fv = ff.GetDoubleValue();
                    else if (ff.IsElementIdValue) fv = Idv(ff.GetElementIdValue());
                    else if (ff.IsIntegerValue) fv = ff.GetIntegerValue();
                }
                catch { }
                filters.Add(new JsonObject
                {
                    ["field"] = dfn.GetField(ff.FieldId).GetName(),
                    ["type"] = ff.FilterType.ToString(),
                    ["value"] = fv,
                });
            }

            var sorts = new JsonArray();
            for (var i = 0; i < dfn.GetSortGroupFieldCount(); i++)
            {
                var sg = dfn.GetSortGroupField(i);
                sorts.Add(new JsonObject
                {
                    ["field"] = dfn.GetField(sg.FieldId).GetName(),
                    ["order"] = sg.SortOrder.ToString(),
                    ["header"] = sg.ShowHeader,
                    ["footer"] = sg.ShowFooter,
                });
            }

            JsonNode bodyRowsNode;
            try
            {
                var rows = new JsonArray();
                var td = s.GetTableData().GetSectionData(SectionType.Body);
                var maxRows = Math.Min(td.NumberOfRows, 60);
                for (var rIdx = 0; rIdx < maxRows; rIdx++)
                {
                    var row = new JsonArray();
                    for (var cIdx = 0; cIdx < td.NumberOfColumns; cIdx++)
                        row.Add(s.GetCellText(SectionType.Body, rIdx, cIdx));
                    rows.Add(row);
                }
                bodyRowsNode = rows;
            }
            catch (Exception ex)
            {
                bodyRowsNode = "ERR " + ex.Message;
            }

            schedsArr.Add(new JsonObject
            {
                ["id"] = Idv(s.Id),
                ["name"] = sName,
                ["category"] = Idv(dfn.CategoryId),
                ["itemized"] = dfn.IsItemized,
                ["fields"] = fields,
                ["filters"] = filters,
                ["sort_group"] = sorts,
                ["body_rows"] = bodyRowsNode,
            });
        }
        res["schedules"] = schedsArr;

        // 11. Sheets
        var sheetsArr = new JsonArray();
        foreach (var sh in new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>())
        {
            var shName = SafeName(sh);
            if (!(Incl(sh.SheetNumber) || Incl(shName))) continue;

            var tbs = new FilteredElementCollector(doc, sh.Id)
                .OfCategory(BuiltInCategory.OST_TitleBlocks)
                .ToElementIds()
                .Select(id => doc.GetElement(id))
                .Where(e => e is not null)
                .ToList();

            var vps = new JsonArray();
            foreach (var vid in sh.GetAllViewports())
            {
                if (doc.GetElement(vid) is not Viewport vp) continue;
                var vv = doc.GetElement(vp.ViewId) as View;
                var o = vp.GetBoxOutline();
                var dnp = vp.get_Parameter(BuiltInParameter.VIEWPORT_DETAIL_NUMBER);
                JsonObject? lab = null;
                try
                {
                    var lo = vp.GetLabelOutline();
                    if (lo is not null && !lo.IsEmpty)
                        lab = new JsonObject { ["min"] = Pt(lo.MinimumPoint), ["max"] = Pt(lo.MaximumPoint) };
                }
                catch { }
                var tos = vv?.get_Parameter(BuiltInParameter.VIEW_DESCRIPTION);
                vps.Add(new JsonObject
                {
                    ["view"] = SafeName(vv),
                    ["view_type"] = vv?.ViewType.ToString(),
                    ["scale"] = vv?.Scale,
                    ["center"] = Pt(vp.GetBoxCenter()),
                    ["label_outline"] = lab,
                    ["view_id"] = vv is not null ? Idv(vv.Id) : null,
                    ["viewport_type"] = SafeName(doc.GetElement(vp.GetTypeId())),
                    ["title_on_sheet"] = tos?.AsString(),
                    ["detail_number"] = dnp?.AsString(),
                    ["outline_min"] = Pt(o.MinimumPoint),
                    ["outline_max"] = Pt(o.MaximumPoint),
                });
            }

            var ssiArr = new JsonArray();
            foreach (var x in new FilteredElementCollector(doc, sh.Id).OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>())
            {
                if (x.IsTitleblockRevisionSchedule) continue;
                var vs = doc.GetElement(x.ScheduleId) as ViewSchedule;
                ssiArr.Add(new JsonObject
                {
                    ["schedule"] = SafeName(vs),
                    ["point"] = Pt(x.Point),
                    ["bbox"] = BBox(x, sh),
                    ["table_height_mm"] = TableHeightMm(vs),
                });
            }

            var tbp = new JsonObject();
            var tbNames = new JsonArray();
            var tbBboxes = new JsonArray();
            foreach (var t in tbs)
            {
                if (t is null) continue;
                foreach (var pn in TitleBlockIntParams)
                {
                    var pp = t.LookupParameter(pn);
                    if (pp is not null) tbp[pn] = pp.AsInteger();
                }
                var famName = t is FamilyInstance tfi ? SafeName(tfi.Symbol?.Family) : "";
                tbNames.Add($"{famName}: {SafeName(t)}");
                tbBboxes.Add(BBox(t, sh));
            }

            sheetsArr.Add(new JsonObject
            {
                ["id"] = Idv(sh.Id),
                ["number"] = sh.SheetNumber,
                ["name"] = shName,
                ["titleblock_params"] = tbp,
                ["titleblocks"] = tbNames,
                ["titleblock_bbox"] = tbBboxes,
                ["viewports"] = vps,
                ["schedules"] = ssiArr,
            });
        }
        res["sheets"] = sheetsArr;

        return res;
    }

    private static bool IsPlanLike(View v)
    {
        if (v.ViewType is ViewType.FloorPlan or ViewType.EngineeringPlan) return true;
        try { return v.ViewType == ViewType.Section && Math.Abs(Math.Abs(v.ViewDirection.Z) - 1.0) < 1e-6; }
        catch { return false; }
    }

    private static double RoundEven(double v, int digits) => Math.Round(v, digits, MidpointRounding.ToEven);

    private static double Mm3(double feet) => RoundEven(feet * FeetToMm, 3);

    private static double? SafeMm3(Func<double> fn)
    {
        try { return Mm3(fn()); } catch { return null; }
    }

    private static JsonArray? Pt(XYZ? p) => p is null ? null : new JsonArray { Mm3(p.X), Mm3(p.Y), Mm3(p.Z) };

    private static JsonObject? BBox(Element el, View? view)
    {
        try
        {
            var b = el.get_BoundingBox(view);
            return b is null ? null : new JsonObject { ["min"] = Pt(b.Min), ["max"] = Pt(b.Max) };
        }
        catch { return null; }
    }

    private static string? PVal(Element el, BuiltInParameter bip)
    {
        try
        {
            var p = el.get_Parameter(bip);
            if (p is null || !p.HasValue) return null;
            return p.StorageType == StorageType.Double ? p.AsValueString() : (p.AsString() ?? p.AsValueString());
        }
        catch (Exception ex) { return "ERR " + ex.Message; }
    }

    private static double? PNum(Element el, BuiltInParameter bip)
    {
        try
        {
            var p = el.get_Parameter(bip);
            return p is null || !p.HasValue ? null : p.AsDouble();
        }
        catch { return null; }
    }

    private static double? PNumMm3(Element el, BuiltInParameter bip)
    {
        var v = PNum(el, bip);
        return v.HasValue ? Mm3(v.Value) : null;
    }

    private static JsonNode? SharedNum(Element el, Guid guid)
    {
        try
        {
            var p = el.get_Parameter(guid);
            if (p is null || !p.HasValue) return null;
            return p.StorageType switch
            {
                StorageType.Double => JsonValue.Create(p.AsDouble()),
                StorageType.Integer => JsonValue.Create(p.AsInteger()),
                _ => JsonValue.Create(p.AsString()),
            };
        }
        catch (Exception ex) { return JsonValue.Create("ERR " + ex.Message); }
    }

    private static string? NamedVal(Element el, string name)
    {
        try
        {
            var p = el.LookupParameter(name);
            if (p is null || !p.HasValue) return null;
            return p.StorageType == StorageType.String ? p.AsString() : p.AsValueString();
        }
        catch (Exception ex) { return "ERR " + ex.Message; }
    }

    private static JsonObject? LookupDict(Element el, string name)
    {
        try
        {
            var p = el.LookupParameter(name);
            if (p is null) return null;
            return p.StorageType switch
            {
                StorageType.Double => new JsonObject { ["raw_ft"] = p.AsDouble(), ["display"] = p.AsValueString() },
                StorageType.ElementId => new JsonObject { ["id"] = Idv(p.AsElementId()), ["display"] = p.AsValueString() },
                StorageType.Integer => new JsonObject { ["int"] = p.AsInteger(), ["display"] = p.AsValueString() },
                _ => new JsonObject { ["str"] = p.AsString() },
            };
        }
        catch (Exception ex) { return new JsonObject { ["error"] = ex.Message }; }
    }

    private static ElementId? BarMaterialId(RebarBarType? bt)
    {
        if (bt is null) return null;
        try { return bt.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM)?.AsElementId(); }
        catch { return null; }
    }

    private static string? BarMaterialName(Document doc, RebarBarType bt)
    {
        var mid = BarMaterialId(bt);
        return mid is not null && mid != ElementId.InvalidElementId ? SafeName(doc.GetElement(mid)) : null;
    }

    private static JsonObject? MaterialInfo(Document doc, ElementId? mid)
    {
        if (mid is null || mid == ElementId.InvalidElementId) return null;
        if (doc.GetElement(mid) is not Material m) return null;
        var info = new JsonObject
        {
            ["id"] = Idv(m.Id),
            ["name"] = SafeName(m),
            ["class"] = m.MaterialClass,
            ["category"] = m.MaterialCategory,
            ["structural_asset_id"] = Idv(m.StructuralAssetId),
        };
        try
        {
            if (doc.GetElement(m.StructuralAssetId) is PropertySetElement pse)
            {
                var sa = pse.GetStructuralAsset();
                var saObj = new JsonObject
                {
                    ["name"] = sa.Name,
                    ["class"] = sa.StructuralAssetClass.ToString(),
                    ["concrete_compression_raw"] = sa.ConcreteCompression,
                    ["density_raw"] = sa.Density,
                };
                try
                {
                    saObj["concrete_compression_mpa"] = RoundEven(
                        UnitUtils.ConvertFromInternalUnits(sa.ConcreteCompression, UnitTypeId.Megapascals), 3);
                }
                catch { }
                info["structural_asset"] = saObj;
            }
        }
        catch (Exception ex)
        {
            info["structural_asset_error"] = ex.Message;
        }

        JsonObject? adsk = null;
        foreach (var pn in MaterialAdskParams)
        {
            var v = LookupDict(m, pn);
            if (v is not null)
            {
                adsk ??= new JsonObject();
                adsk[pn] = v;
            }
        }
        if (adsk is not null) info["adsk"] = adsk;
        return info;
    }

    private static List<Solid> ExtractSolids(Element el, Options opts)
    {
        var result = new List<Solid>();
        var geo = el.get_Geometry(opts);
        if (geo is null) return result;
        foreach (var g in geo)
        {
            if (g is Solid s && s.Volume > 1e-9)
                result.Add(s);
            else if (g is GeometryInstance gi)
            {
                foreach (var inner in gi.GetInstanceGeometry())
                {
                    if (inner is Solid si && si.Volume > 1e-9)
                        result.Add(si);
                }
            }
        }
        return result;
    }

    private static void WalkViewCurves(Document doc, GeometryElement? geo, JsonArray segs)
    {
        if (geo is null) return;
        foreach (var g in geo)
        {
            if (g is GeometryInstance gi)
            {
                WalkViewCurves(doc, gi.GetInstanceGeometry(), segs);
                continue;
            }
            if (g is Curve curve)
            {
                var st = g.GraphicsStyleId != ElementId.InvalidElementId
                    ? doc.GetElement(g.GraphicsStyleId) as GraphicsStyle
                    : null;
                var cat = st?.GraphicsStyleCategory;
                var styleName = (cat?.Parent is not null ? cat.Parent.Name + " / " : "") + (cat?.Name ?? "(none)");
                segs.Add(new JsonObject
                {
                    ["style"] = styleName,
                    ["a"] = Pt(curve.GetEndPoint(0)),
                    ["b"] = Pt(curve.GetEndPoint(1)),
                });
            }
        }
    }

    private static double? TableHeightMm(ViewSchedule? vs)
    {
        if (vs is null) return null;
        try
        {
            var td = vs.GetTableData();
            var h = 0.0;
            foreach (var st in new[] { SectionType.Header, SectionType.Body })
            {
                var sd = td.GetSectionData(st);
                if (sd is null || sd.HideSection) continue;
                for (var r = sd.FirstRowNumber; r <= sd.LastRowNumber; r++)
                    h += sd.GetRowHeight(r);
            }
            return Mm3(h);
        }
        catch { return null; }
    }
}
