using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using CadMcp.Host.Core.Collector;

namespace CadMcp.RevitCollector;

/// <summary>
/// Strictly read-only native C# port of <c>tools/inventory/adsk_kzh_inventory.py</c>
/// (<c>cadmcp-adsk-kzh-inventory-v1</c>).
/// </summary>
internal static class AdskKzhInventoryCollector
{
    public const string InventoryVersion = "cadmcp-adsk-kzh-inventory-v1";

    private static readonly string[] InterestingMaterials =
    [
        "А500", "А400", "А240", "В500", "A500", "A400", "A240", "B500", "Арм", "арм", "Сталь", "сталь",
    ];

    private static readonly string[] SharedParamKeywords =
    [
        "Код", "Класс", "класс", "Марка стали", "Масса", "ГОСТ", "Обозначение", "Наименование", "Ключ", "ключ",
    ];

    public static JsonObject Collect(Document doc, CollectorRequest req)
    {
        var data = new JsonObject { ["title"] = doc.Title };
        var extraSchedules = new HashSet<string>(req.ScheduleNames, StringComparer.Ordinal);
        var ostRebar = (long)BuiltInCategory.OST_Rebar;

        var allSchedules = new FilteredElementCollector(doc).OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>().ToList();
        var schedulesArr = new JsonArray();
        foreach (var vs in allSchedules)
        {
            if (vs.IsTemplate) continue;
            var sd = vs.Definition;
            if (sd.IsKeySchedule || extraSchedules.Contains(vs.Name) || CollectorHelpers.Idv(sd.CategoryId) == ostRebar)
                schedulesArr.Add(ScheduleInfo(doc, vs));
        }
        data["schedules"] = schedulesArr;

        var schedNamesAll = new JsonArray();
        foreach (var name in allSchedules.Select(s => s.Name).OrderBy(s => s, StringComparer.Ordinal))
            schedNamesAll.Add(name);
        data["schedule_names_all"] = schedNamesAll;

        if (req.Full)
            data["full"] = FullResources(doc, allSchedules);

        if (req.ViewNames.Count > 0)
            data["view_filters"] = ViewFilters(doc, new HashSet<string>(req.ViewNames, StringComparer.Ordinal));

        var btsArr = new JsonArray();
        var matsUsed = new HashSet<long>();
        foreach (var bt in new FilteredElementCollector(doc).OfClass(typeof(RebarBarType)).Cast<RebarBarType>())
        {
            var mid = bt.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM)?.AsElementId() ?? ElementId.InvalidElementId;
            var midVal = CollectorHelpers.Idv(mid);
            matsUsed.Add(midVal);
            var matEl = midVal > 0 ? doc.GetElement(mid) : null;
            btsArr.Add(new JsonObject
            {
                ["id"] = CollectorHelpers.Idv(bt.Id),
                ["name"] = CollectorHelpers.SafeName(bt),
                ["bar_nominal_diameter_mm"] = Math.Round(bt.BarNominalDiameter * CollectorHelpers.FeetToMm, 3, MidpointRounding.ToEven),
                ["bar_model_diameter_mm"] = Math.Round(bt.BarModelDiameter * CollectorHelpers.FeetToMm, 3, MidpointRounding.ToEven),
                ["material_id"] = midVal,
                ["material"] = CollectorHelpers.SafeName(matEl),
                ["params"] = AllParams(doc, bt),
            });
        }
        data["rebar_bar_types"] = btsArr;

        var matsArr = new JsonArray();
        foreach (var m in new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>())
        {
            var n = m.Name ?? "";
            var mid = CollectorHelpers.Idv(m.Id);
            if (!matsUsed.Contains(mid) && !InterestingMaterials.Any(k => n.Contains(k, StringComparison.Ordinal)))
                continue;
            var saId = CollectorHelpers.Idv(m.StructuralAssetId);
            var sa = saId > 0 ? doc.GetElement(m.StructuralAssetId) : null;
            matsArr.Add(new JsonObject
            {
                ["id"] = mid,
                ["name"] = n,
                ["class"] = m.MaterialClass,
                ["category"] = m.MaterialCategory,
                ["used_by_bar_types"] = matsUsed.Contains(mid),
                ["structural_asset"] = CollectorHelpers.SafeName(sa),
                ["structural_asset_id"] = saId,
                ["params"] = AllParams(doc, m),
            });
        }
        data["materials"] = matsArr;

        var rebArr = new JsonArray();
        foreach (var r in new FilteredElementCollector(doc).OfClass(typeof(Rebar)).Cast<Rebar>())
        {
            var bt = doc.GetElement(r.GetTypeId());
            rebArr.Add(new JsonObject
            {
                ["id"] = CollectorHelpers.Idv(r.Id),
                ["type"] = CollectorHelpers.SafeName(bt),
                ["params"] = AllParams(doc, r),
            });
        }
        data["rebar_instances"] = rebArr;
        data["rebar_category_bindings"] = RebarBindings(doc);

        var speList = new List<(string Name, string Guid, long Id)>();
        foreach (var s in new FilteredElementCollector(doc).OfClass(typeof(SharedParameterElement)).Cast<SharedParameterElement>())
        {
            var n = s.Name ?? "";
            if (SharedParamKeywords.Any(k => n.Contains(k, StringComparison.Ordinal)))
                speList.Add((n, s.GuidValue.ToString("D"), CollectorHelpers.Idv(s.Id)));
        }
        speList.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        var speArr = new JsonArray();
        foreach (var s in speList)
            speArr.Add(new JsonObject { ["name"] = s.Name, ["guid"] = s.Guid, ["id"] = s.Id });
        data["shared_parameters_subset"] = speArr;

        return data;
    }

    private static JsonArray AllParams(Document doc, Element el)
    {
        var items = new List<(string Name, JsonObject Obj)>();
        foreach (Parameter p in el.Parameters)
        {
            var obj = CollectorHelpers.ReadInventoryParam(doc, p);
            items.Add((p.Definition?.Name ?? "", obj));
        }
        items.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        var arr = new JsonArray();
        foreach (var (_, o) in items) arr.Add(o);
        return arr;
    }

    private static JsonObject ScheduleInfo(Document doc, ViewSchedule vs)
    {
        var sd = vs.Definition;
        var fieldsArr = new JsonArray();
        var filtersArr = new JsonArray();
        var r = new JsonObject
        {
            ["id"] = CollectorHelpers.Idv(vs.Id),
            ["name"] = vs.Name,
            ["is_template"] = vs.IsTemplate,
            ["is_key_schedule"] = sd.IsKeySchedule,
            ["category_id"] = CollectorHelpers.Idv(sd.CategoryId),
            ["category"] = null,
            ["fields"] = fieldsArr,
            ["filters"] = filtersArr,
            ["key_parameter_name"] = null,
        };

        try
        {
            var c = Category.GetCategory(doc, sd.CategoryId);
            r["category"] = c?.Name;
        }
        catch { }

        try { r["key_parameter_name"] = vs.KeyScheduleParameterName; } catch { }

        for (var i = 0; i < sd.GetFieldCount(); i++)
        {
            var f = sd.GetField(i);
            var fi = new JsonObject
            {
                ["name"] = f.GetName(),
                ["column_heading"] = f.ColumnHeading,
                ["field_type"] = f.FieldType.ToString(),
                ["parameter_id"] = CollectorHelpers.Idv(f.ParameterId),
                ["hidden"] = f.IsHidden,
                ["shared_guid"] = null,
            };
            try { fi["calculated"] = f.IsCalculatedField; } catch { }
            try
            {
                if (doc.GetElement(f.ParameterId) is SharedParameterElement spe)
                    fi["shared_guid"] = spe.GuidValue.ToString("D");
            }
            catch { }
            fieldsArr.Add(fi);
        }

        for (var i = 0; i < sd.GetFilterCount(); i++)
        {
            var fl = sd.GetFilter(i);
            JsonNode? fv = null;
            try
            {
                if (fl.IsStringValue) fv = fl.GetStringValue();
                else if (fl.IsIntegerValue) fv = fl.GetIntegerValue();
                else if (fl.IsDoubleValue) fv = fl.GetDoubleValue();
                else if (fl.IsElementIdValue) fv = CollectorHelpers.Idv(fl.GetElementIdValue());
            }
            catch { }
            filtersArr.Add(new JsonObject
            {
                ["field"] = sd.GetField(fl.FieldId).GetName(),
                ["type"] = fl.FilterType.ToString(),
                ["value"] = fv,
            });
        }

        if (sd.IsKeySchedule)
        {
            var keysArr = new JsonArray();
            foreach (var k in new FilteredElementCollector(doc, vs.Id).WhereElementIsNotElementType().ToElements())
            {
                var vals = new JsonObject();
                foreach (Parameter p in k.Parameters)
                {
                    if (p.Definition is null) continue;
                    var vi = CollectorHelpers.ReadInventoryParam(doc, p);
                    var vNode = vi.ContainsKey("value") ? vi["value"]?.DeepClone() : vi["value_internal"]?.DeepClone();
                    vals[p.Definition.Name] = new JsonObject
                    {
                        ["v"] = vNode,
                        ["display"] = vi["display"]?.DeepClone(),
                        ["storage"] = vi["storage"]?.DeepClone(),
                        ["shared_guid"] = vi["shared_guid"]?.DeepClone(),
                    };
                }
                keysArr.Add(new JsonObject
                {
                    ["id"] = CollectorHelpers.Idv(k.Id),
                    ["name"] = CollectorHelpers.SafeName(k),
                    ["class"] = k.GetType().Name,
                    ["params"] = vals,
                });
            }
            r["keys"] = keysArr;
        }

        try
        {
            var hdr = vs.GetTableData().GetSectionData(SectionType.Header);
            var hrows = new JsonArray();
            var maxRows = Math.Min(hdr.NumberOfRows, 12);
            for (var ri = 0; ri < maxRows; ri++)
            {
                var row = new JsonArray();
                for (var ci = 0; ci < hdr.NumberOfColumns; ci++)
                    row.Add(vs.GetCellText(SectionType.Header, ri, ci));
                hrows.Add(row);
            }
            r["header_rows"] = hrows;
        }
        catch (Exception ex)
        {
            r["header_error"] = ex.Message;
        }

        try
        {
            var body = vs.GetTableData().GetSectionData(SectionType.Body);
            var brows = new JsonArray();
            var maxRows = Math.Min(body.NumberOfRows, 60);
            for (var ri = 0; ri < maxRows; ri++)
            {
                var row = new JsonArray();
                for (var ci = 0; ci < body.NumberOfColumns; ci++)
                    row.Add(vs.GetCellText(SectionType.Body, ri, ci));
                brows.Add(row);
            }
            r["body_rows"] = brows;
            r["body_row_count"] = body.NumberOfRows;
        }
        catch (Exception ex)
        {
            r["body_error"] = ex.Message;
        }

        return r;
    }

    private static JsonArray RebarBindings(Document doc)
    {
        var items = new List<(string Name, JsonObject Obj)>();
        var rebCat = Category.GetCategory(doc, BuiltInCategory.OST_Rebar);
        var rebCatId = rebCat is not null ? CollectorHelpers.Idv(rebCat.Id) : (long)BuiltInCategory.OST_Rebar;
        var it = doc.ParameterBindings.ForwardIterator();
        while (it.MoveNext())
        {
            var d = it.Key;
            var b = it.Current;
            if (b is not ElementBinding eb) continue;
            var hasRebar = false;
            foreach (Category c in eb.Categories)
            {
                if (CollectorHelpers.Idv(c.Id) == rebCatId)
                {
                    hasRebar = true;
                    break;
                }
            }
            if (!hasRebar) continue;

            string? g = null;
            if (d is InternalDefinition idef && doc.GetElement(idef.Id) is SharedParameterElement spe)
                g = spe.GuidValue.ToString("D");

            items.Add((d.Name, new JsonObject
            {
                ["name"] = d.Name,
                ["binding"] = b.GetType().Name,
                ["shared_guid"] = g,
                ["spec"] = CollectorHelpers.SafeSpec(d),
                ["group"] = CollectorHelpers.SafeGroup(d),
            }));
        }
        items.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        var arr = new JsonArray();
        foreach (var (_, o) in items) arr.Add(o);
        return arr;
    }

    private static JsonArray AllBindings(Document doc)
    {
        var items = new List<(string Name, string Guid, JsonObject Obj)>();
        var it = doc.ParameterBindings.ForwardIterator();
        while (it.MoveNext())
        {
            var d = it.Key;
            var b = it.Current;
            string? g = null;
            if (d is InternalDefinition idef && doc.GetElement(idef.Id) is SharedParameterElement spe)
                g = spe.GuidValue.ToString("D");

            var cats = new List<string>();
            if (b is ElementBinding eb)
            {
                foreach (Category c in eb.Categories) cats.Add(c.Name);
            }
            cats.Sort(StringComparer.Ordinal);
            var catsArr = new JsonArray();
            foreach (var c in cats) catsArr.Add(c);

            items.Add((d.Name, g ?? "", new JsonObject
            {
                ["name"] = d.Name,
                ["binding"] = b.GetType().Name,
                ["shared_guid"] = g,
                ["spec"] = CollectorHelpers.SafeSpec(d),
                ["group"] = CollectorHelpers.SafeGroup(d),
                ["categories"] = catsArr,
            }));
        }
        items.Sort((a, b) =>
        {
            var c = string.CompareOrdinal(a.Name, b.Name);
            return c != 0 ? c : string.CompareOrdinal(a.Guid, b.Guid);
        });
        var arr = new JsonArray();
        foreach (var (_, _, o) in items) arr.Add(o);
        return arr;
    }

    private static JsonObject FullResources(Document doc, List<ViewSchedule> allSchedules)
    {
        var spe = new List<(string Name, string Guid, string? Spec)>();
        foreach (var s in new FilteredElementCollector(doc).OfClass(typeof(SharedParameterElement)).Cast<SharedParameterElement>())
        {
            string? dt = null;
            try { dt = s.GetDefinition()?.GetDataType()?.TypeId; } catch { }
            spe.Add((s.Name, s.GuidValue.ToString("D"), dt));
        }
        spe.Sort((a, b) =>
        {
            var c = string.CompareOrdinal(a.Name, b.Name);
            return c != 0 ? c : string.CompareOrdinal(a.Guid, b.Guid);
        });
        var speArr = new JsonArray();
        foreach (var x in spe)
            speArr.Add(new JsonObject { ["name"] = x.Name, ["guid"] = x.Guid, ["spec"] = x.Spec });

        var fams = new List<(string Cat, string Name, List<string> Types)>();
        foreach (var f in new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>())
        {
            string? cat = null;
            try { cat = f.FamilyCategory?.Name; } catch { }
            var types = f.GetFamilySymbolIds()
                .Select(i => CollectorHelpers.SafeName(doc.GetElement(i)) ?? "")
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();
            fams.Add((cat ?? "", f.Name, types));
        }
        fams.Sort((a, b) =>
        {
            var c = string.CompareOrdinal(a.Cat, b.Cat);
            return c != 0 ? c : string.CompareOrdinal(a.Name, b.Name);
        });
        var famsArr = new JsonArray();
        foreach (var f in fams)
        {
            var tArr = new JsonArray();
            foreach (var t in f.Types) tArr.Add(t);
            famsArr.Add(new JsonObject { ["name"] = f.Name, ["category"] = f.Cat == "" ? null : f.Cat, ["types"] = tArr });
        }

        var vts = new JsonArray();
        foreach (var n in new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
            .Where(v => v.IsTemplate).Select(v => v.Name).OrderBy(s => s, StringComparer.Ordinal))
            vts.Add(n);

        var schedAll = new JsonArray();
        foreach (var vs in allSchedules.Where(s => !s.IsTemplate))
            schedAll.Add(ScheduleInfo(doc, vs));

        var matsAll = new JsonArray();
        foreach (var m in new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>()
            .OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            matsAll.Add(new JsonObject
            {
                ["name"] = m.Name,
                ["class"] = m.MaterialClass,
                ["category"] = m.MaterialCategory,
            });
        }

        var sheets = new JsonArray();
        foreach (var s in new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>()
            .Select(v => v.SheetNumber + " " + v.Name).OrderBy(x => x, StringComparer.Ordinal))
            sheets.Add(s);

        return new JsonObject
        {
            ["shared_parameters_all"] = speArr,
            ["bindings_all"] = AllBindings(doc),
            ["families"] = famsArr,
            ["view_templates"] = vts,
            ["schedules_all"] = schedAll,
            ["materials_all"] = matsAll,
            ["sheets"] = sheets,
        };
    }

    private static JsonNode? FilterRules(Document doc, ElementFilter? ef)
    {
        if (ef is null) return null;
        if (ef is LogicalAndFilter andF)
        {
            var items = new JsonArray();
            foreach (var x in andF.GetFilters()) items.Add(FilterRules(doc, x));
            return new JsonObject { ["op"] = "and", ["items"] = items };
        }
        if (ef is LogicalOrFilter orF)
        {
            var items = new JsonArray();
            foreach (var x in orF.GetFilters()) items.Add(FilterRules(doc, x));
            return new JsonObject { ["op"] = "or", ["items"] = items };
        }
        if (ef is ElementParameterFilter epf)
        {
            var rules = new JsonArray();
            foreach (var r in epf.GetRules())
            {
                var pid = r.GetRuleParameter();
                var pidVal = CollectorHelpers.Idv(pid);
                var pe = pidVal > 0 ? doc.GetElement(pid) : null;
                var pname = pe is not null ? CollectorHelpers.SafeName(pe) : pid.ToString();
                if (pidVal < 0)
                {
                    try { pname = LabelUtils.GetLabelFor((BuiltInParameter)pidVal); } catch { }
                }

                FilterRule inner = r;
                var inverted = false;
                if (r is FilterInverseRule inv)
                {
                    inner = inv.GetInnerRule();
                    inverted = true;
                }

                string? evalName = null;
                JsonNode? valNode = null;
                switch (inner)
                {
                    case FilterStringRule sr:
                        evalName = sr.GetEvaluator()?.GetType().Name;
                        valNode = sr.RuleString;
                        break;
                    case FilterDoubleRule dr:
                        evalName = dr.GetEvaluator()?.GetType().Name;
                        valNode = dr.RuleValue;
                        break;
                    case FilterIntegerRule ir:
                        evalName = ir.GetEvaluator()?.GetType().Name;
                        valNode = ir.RuleValue;
                        break;
                    case FilterElementIdRule er:
                        evalName = er.GetEvaluator()?.GetType().Name;
                        valNode = CollectorHelpers.Idv(er.RuleValue).ToString();
                        break;
                }

                rules.Add(new JsonObject
                {
                    ["parameter"] = pname,
                    ["parameter_id"] = pidVal,
                    ["rule"] = inner.GetType().Name,
                    ["evaluator"] = evalName,
                    ["value"] = valNode,
                    ["inverted"] = inverted,
                });
            }
            return new JsonObject { ["op"] = "rules", ["rules"] = rules };
        }
        return new JsonObject { ["op"] = ef.GetType().Name };
    }

    private static JsonArray ViewFilters(Document doc, HashSet<string> names)
    {
        var outArr = new JsonArray();
        foreach (var v in new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>())
        {
            if (v.IsTemplate || !names.Contains(v.Name)) continue;
            var items = new JsonArray();
            ICollection<ElementId> fids;
            try { fids = v.GetFilters(); } catch { fids = []; }
            foreach (var fid in fids)
            {
                var f = doc.GetElement(fid);
                var catsArr = new JsonArray();
                if (f is ParameterFilterElement pfe)
                {
                    try
                    {
                        foreach (var c in pfe.GetCategories())
                        {
                            var cat = Category.GetCategory(doc, c);
                            catsArr.Add(cat is not null ? JsonValue.Create(cat.Name) : JsonValue.Create(CollectorHelpers.Idv(c)));
                        }
                    }
                    catch { }
                }

                JsonNode? rules;
                try
                {
                    rules = f is ParameterFilterElement pf
                        ? FilterRules(doc, pf.GetElementFilter())
                        : new JsonObject { ["op"] = f?.GetType().Name };
                }
                catch (Exception ex)
                {
                    rules = new JsonObject { ["error"] = ex.Message };
                }

                items.Add(new JsonObject
                {
                    ["name"] = CollectorHelpers.SafeName(f),
                    ["id"] = CollectorHelpers.Idv(fid),
                    ["visible"] = v.GetFilterVisibility(fid),
                    ["categories"] = catsArr,
                    ["rules"] = rules,
                });
            }
            outArr.Add(new JsonObject
            {
                ["view"] = v.Name,
                ["id"] = CollectorHelpers.Idv(v.Id),
                ["filters"] = items,
            });
        }
        return outArr;
    }
}
