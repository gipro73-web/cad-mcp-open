using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace CadMcp.RevitCollector;

/// <summary>
/// Strictly read-only native C# port of <c>tools/inventory/kzh_drafting_inventory.py</c>
/// (<c>kzh-drafting-inventory-v1</c>).
/// </summary>
internal static class KzhDraftingInventoryCollector
{
    public const string InventoryVersion = "kzh-drafting-inventory-v1";

    private static readonly BuiltInCategory[] KeyCats =
    [
        BuiltInCategory.OST_StructuralFoundation,
        BuiltInCategory.OST_StructuralColumns,
        BuiltInCategory.OST_StructuralFraming,
        BuiltInCategory.OST_Floors,
        BuiltInCategory.OST_Walls,
        BuiltInCategory.OST_Rebar,
        BuiltInCategory.OST_Grids,
        BuiltInCategory.OST_Dimensions,
        BuiltInCategory.OST_RebarTags,
        BuiltInCategory.OST_MultiReferenceAnnotations,
        BuiltInCategory.OST_SpotElevations,
        BuiltInCategory.OST_Sections,
        BuiltInCategory.OST_TextNotes,
    ];

    private static readonly BuiltInCategory[] AnnotationCats =
    [
        BuiltInCategory.OST_RebarTags,
        BuiltInCategory.OST_StructuralFoundationTags,
        BuiltInCategory.OST_StructuralColumnTags,
        BuiltInCategory.OST_StructuralFramingTags,
        BuiltInCategory.OST_MultiCategoryTags,
        BuiltInCategory.OST_FloorTags,
        BuiltInCategory.OST_WallTags,
        BuiltInCategory.OST_GenericAnnotation,
        BuiltInCategory.OST_DetailComponents,
        BuiltInCategory.OST_SpotElevSymbols,
        BuiltInCategory.OST_SectionHeads,
        BuiltInCategory.OST_CalloutHeads,
        BuiltInCategory.OST_LevelHeads,
        BuiltInCategory.OST_GridHeads,
        BuiltInCategory.OST_TitleBlocks,
        BuiltInCategory.OST_ViewportLabel,
    ];

    public static JsonObject Collect(Document doc)
    {
        var res = new JsonObject();

        // 1. Rebar shapes
        var shapesArr = new JsonArray();
        foreach (var s in new FilteredElementCollector(doc).OfClass(typeof(RebarShape)).Cast<RebarShape>())
        {
            var d = new JsonObject
            {
                ["name"] = CollectorHelpers.SafeName(s),
                ["style"] = s.RebarStyle.ToString(),
            };
            try { d["attachment"] = s.StirrupTieAttachment.ToString(); } catch { }
            try
            {
                var sd = s.GetRebarShapeDefinition();
                if (sd is RebarShapeDefinitionBySegments bySeg)
                {
                    d["segments"] = bySeg.NumberOfSegments;
                    d["vertices"] = bySeg.NumberOfVertices;
                }
                var spNames = sd.GetParameters()
                    .Select(pid => CollectorHelpers.SafeName(doc.GetElement(pid)) ?? CollectorHelpers.Idv(pid).ToString())
                    .OrderBy(x => x, StringComparer.Ordinal)
                    .ToList();
                var spArr = new JsonArray();
                foreach (var n in spNames) spArr.Add(n);
                d["shape_params"] = spArr;
            }
            catch { }
            d["params"] = DisplayParams(s, 40);
            shapesArr.Add(d);
        }
        res["rebar_shapes"] = shapesArr;

        // 2. Hook types
        var hooksArr = new JsonArray();
        foreach (var h in new FilteredElementCollector(doc).OfClass(typeof(RebarHookType)).Cast<RebarHookType>())
        {
            hooksArr.Add(new JsonObject
            {
                ["name"] = CollectorHelpers.SafeName(h),
                ["style"] = h.Style.ToString(),
                ["angle_deg"] = Math.Round(h.HookAngle * 57.29577951308232, 3, MidpointRounding.ToEven),
                ["multiplier"] = h.StraightLineMultiplier,
            });
        }
        res["hook_types"] = hooksArr;

        // 3. MRA types
        var mrasArr = new JsonArray();
        foreach (var t in new FilteredElementCollector(doc).OfClass(typeof(MultiReferenceAnnotationType)).Cast<MultiReferenceAnnotationType>())
        {
            mrasArr.Add(new JsonObject
            {
                ["name"] = CollectorHelpers.SafeName(t),
                ["params"] = DisplayParams(t, 40),
            });
        }
        res["mra_types"] = mrasArr;

        // 4. Annotation types
        var annArr = new JsonArray();
        foreach (var bic in AnnotationCats)
        {
            var catLabel = bic.ToString().Replace("OST_", "", StringComparison.Ordinal);
            foreach (var t in new FilteredElementCollector(doc).OfCategory(bic).WhereElementIsElementType())
            {
                string? fam = null;
                try { fam = (t as ElementType)?.FamilyName; } catch { }
                annArr.Add(new JsonObject
                {
                    ["category"] = catLabel,
                    ["family"] = fam,
                    ["type"] = CollectorHelpers.SafeName(t),
                    ["params"] = DisplayParams(t, 60),
                });
            }
        }
        res["annotation_types"] = annArr;

        // 5. Dimension, text, spot, view family types
        var dimsArr = new JsonArray();
        foreach (var t in new FilteredElementCollector(doc).OfClass(typeof(DimensionType)).Cast<DimensionType>())
        {
            dimsArr.Add(new JsonObject
            {
                ["name"] = CollectorHelpers.SafeName(t),
                ["style"] = t.StyleType.ToString(),
                ["params"] = DisplayParams(t, 70),
            });
        }
        res["dimension_types"] = dimsArr;

        var textsArr = new JsonArray();
        foreach (var t in new FilteredElementCollector(doc).OfClass(typeof(TextNoteType)).Cast<TextNoteType>())
        {
            textsArr.Add(new JsonObject
            {
                ["name"] = CollectorHelpers.SafeName(t),
                ["params"] = DisplayParams(t, 30),
            });
        }
        res["text_types"] = textsArr;

        var spotsArr = new JsonArray();
        foreach (var t in new FilteredElementCollector(doc).OfClass(typeof(SpotDimensionType)).Cast<SpotDimensionType>())
        {
            spotsArr.Add(new JsonObject
            {
                ["name"] = CollectorHelpers.SafeName(t),
                ["params"] = DisplayParams(t, 50),
            });
        }
        res["spot_types"] = spotsArr;

        var vftArr = new JsonArray();
        foreach (var t in new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>())
        {
            vftArr.Add(new JsonObject
            {
                ["name"] = CollectorHelpers.SafeName(t),
                ["family"] = t.ViewFamily.ToString(),
                ["params"] = DisplayParams(t, 30),
            });
        }
        res["view_family_types"] = vftArr;

        // 6. View templates
        var vtsArr = new JsonArray();
        foreach (var v in new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>())
        {
            if (!v.IsTemplate) continue;
            var d = new JsonObject
            {
                ["name"] = CollectorHelpers.SafeName(v),
                ["type"] = v.ViewType.ToString(),
                ["scale"] = ParamDisplay(v, BuiltInParameter.VIEW_SCALE_PULLDOWN_METRIC),
                ["detail"] = ParamDisplay(v, BuiltInParameter.VIEW_DETAIL_LEVEL),
                ["discipline"] = ParamDisplay(v, BuiltInParameter.VIEW_DISCIPLINE),
                ["display"] = ParamDisplay(v, BuiltInParameter.MODEL_GRAPHICS_STYLE),
            };
            try
            {
                var flArr = new JsonArray();
                foreach (var fid in v.GetFilters())
                {
                    var f = doc.GetElement(fid);
                    var o = v.GetFilterOverrides(fid);
                    flArr.Add(new JsonObject
                    {
                        ["filter"] = CollectorHelpers.SafeName(f),
                        ["visible"] = v.GetFilterVisibility(fid),
                        ["proj_lw"] = o.ProjectionLineWeight,
                        ["cut_lw"] = o.CutLineWeight,
                        ["halftone"] = o.Halftone,
                        ["color"] = CollectorHelpers.Rgb(o.ProjectionLineColor),
                    });
                }
                d["filters"] = flArr;
            }
            catch (Exception ex)
            {
                d["filters"] = "ERR " + ex.Message;
            }
            d["category_overrides"] = CategoryOverrides(v, doc);
            vtsArr.Add(d);
        }
        res["view_templates"] = vtsArr;

        // 7. Parameter filters
        var pfArr = new JsonArray();
        foreach (var f in new FilteredElementCollector(doc).OfClass(typeof(ParameterFilterElement)).Cast<ParameterFilterElement>())
            pfArr.Add(FilterInfo(doc, f));
        res["parameter_filters"] = pfArr;

        // 8. Object styles
        var stylesArr = new JsonArray();
        var styleCats = KeyCats.Concat([BuiltInCategory.OST_GenericAnnotation, BuiltInCategory.OST_DetailComponents, BuiltInCategory.OST_Lines]);
        foreach (var bic in styleCats)
        {
            try
            {
                var c = Category.GetCategory(doc, bic);
                if (c is null) continue;
                void AddStyle(Category cc, string parent)
                {
                    int? pw = null;
                    int? cw = null;
                    try { pw = cc.GetLineWeight(GraphicsStyleType.Projection); } catch { }
                    try { cw = cc.GetLineWeight(GraphicsStyleType.Cut); } catch { }
                    stylesArr.Add(new JsonObject
                    {
                        ["category"] = parent,
                        ["sub"] = string.Equals(parent, cc.Name, StringComparison.Ordinal) ? null : cc.Name,
                        ["proj_lw"] = pw,
                        ["cut_lw"] = cw,
                        ["color"] = CollectorHelpers.Rgb(cc.LineColor),
                    });
                }
                AddStyle(c, c.Name);
                foreach (Category sc in c.SubCategories)
                    AddStyle(sc, c.Name);
            }
            catch { }
        }
        res["object_styles"] = stylesArr;

        // 9. Line & fill patterns
        var lpArr = new JsonArray();
        foreach (var n in new FilteredElementCollector(doc).OfClass(typeof(LinePatternElement))
            .Select(CollectorHelpers.SafeName).Where(n => n is not null).OrderBy(s => s, StringComparer.Ordinal))
            lpArr.Add(n);
        res["line_patterns"] = lpArr;

        var fpArr = new JsonArray();
        foreach (var n in new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement))
            .Select(CollectorHelpers.SafeName).Where(n => n is not null).OrderBy(s => s, StringComparer.Ordinal))
            fpArr.Add(n);
        res["fill_patterns"] = fpArr;

        // 10. Families
        var famsArr = new JsonArray();
        foreach (var f in new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>())
        {
            string? cat = null;
            try { cat = f.FamilyCategory?.Name; } catch { }
            var typesArr = new JsonArray();
            var tparamsArr = new JsonArray();
            try
            {
                var ids = f.GetFamilySymbolIds().ToList();
                for (var i = 0; i < ids.Count; i++)
                {
                    var s = doc.GetElement(ids[i]);
                    typesArr.Add(CollectorHelpers.SafeName(s));
                    if (i == 0 && s is not null)
                    {
                        var pKeys = DisplayParams(s, 120).Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
                        foreach (var pk in pKeys) tparamsArr.Add(pk);
                    }
                }
            }
            catch { }
            famsArr.Add(new JsonObject
            {
                ["name"] = CollectorHelpers.SafeName(f),
                ["category"] = cat,
                ["types"] = typesArr,
                ["type_param_names"] = tparamsArr,
                ["in_place"] = f.IsInPlace,
                ["editable"] = f.IsEditable,
            });
        }
        res["families"] = famsArr;

        return res;
    }

    private static string? ParamDisplay(Element el, BuiltInParameter bip)
    {
        try
        {
            var p = el.get_Parameter(bip);
            if (p is null || !p.HasValue) return null;
            return p.StorageType switch
            {
                StorageType.ElementId => CollectorHelpers.SafeName(el.Document.GetElement(p.AsElementId())),
                StorageType.String => p.AsString(),
                _ => p.AsValueString(),
            };
        }
        catch
        {
            return null;
        }
    }

    private static JsonObject DisplayParams(Element el, int limit = 80)
    {
        var obj = new JsonObject();
        try
        {
            foreach (Parameter p in el.Parameters)
            {
                try
                {
                    var n = p.Definition?.Name;
                    if (string.IsNullOrEmpty(n)) continue;
                    string? v = p.StorageType switch
                    {
                        StorageType.ElementId => CollectorHelpers.SafeName(el.Document.GetElement(p.AsElementId())),
                        StorageType.String => p.AsString(),
                        _ => p.AsValueString(),
                    };
                    obj[n] = v;
                }
                catch { }
                if (obj.Count >= limit) break;
            }
        }
        catch { }
        return obj;
    }

    private static JsonObject CategoryOverrides(View view, Document doc)
    {
        var obj = new JsonObject();
        foreach (var bic in KeyCats)
        {
            try
            {
                var c = Category.GetCategory(doc, bic);
                if (c is null) continue;
                var o = view.GetCategoryOverrides(c.Id);
                obj[c.Name] = new JsonObject
                {
                    ["visible"] = !view.GetCategoryHidden(c.Id),
                    ["proj_lw"] = o.ProjectionLineWeight,
                    ["cut_lw"] = o.CutLineWeight,
                    ["halftone"] = o.Halftone,
                    ["detail"] = o.DetailLevel.ToString(),
                };
            }
            catch { }
        }
        return obj;
    }

    private static JsonObject FilterInfo(Document doc, ParameterFilterElement f)
    {
        var catsArr = new JsonArray();
        try
        {
            var cats = f.GetCategories()
                .Select(cid => CollectorHelpers.SafeCategoryName(Category.GetCategory(doc, cid)) ?? CollectorHelpers.Idv(cid).ToString())
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToList();
            foreach (var c in cats) catsArr.Add(c);
        }
        catch { }

        JsonNode rulesNode;
        try
        {
            var rules = new JsonArray();
            var ef = f.GetElementFilter();
            void Walk(ElementFilter? x)
            {
                if (x is ElementParameterFilter epf)
                {
                    foreach (var r in epf.GetRules())
                    {
                        try
                        {
                            var pid = r.GetRuleParameter();
                            var pe = doc.GetElement(pid);
                            rules.Add((CollectorHelpers.SafeName(pe) ?? CollectorHelpers.Idv(pid).ToString()) + " " + r.GetType().Name);
                        }
                        catch
                        {
                            rules.Add(r.GetType().Name);
                        }
                    }
                }
                else if (x is LogicalAndFilter andF)
                {
                    foreach (var y in andF.GetFilters()) Walk(y);
                }
                else if (x is LogicalOrFilter orF)
                {
                    foreach (var y in orF.GetFilters()) Walk(y);
                }
            }
            if (ef is not null) Walk(ef);
            rulesNode = rules;
        }
        catch (Exception ex)
        {
            rulesNode = "ERR " + ex.Message;
        }

        return new JsonObject
        {
            ["name"] = CollectorHelpers.SafeName(f),
            ["categories"] = catsArr,
            ["rules"] = rulesNode,
        };
    }
}
