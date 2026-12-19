using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using Autodesk.Revit.DB.Structure;
using CadMcp.Host.Core;
using CadMcp.Host.Core.Collector;

namespace CadMcp.RevitCollector;

/// <summary>
/// Strictly read-only native C# port of <c>tools/inventory/kzh_tag_params_snapshot.py</c>
/// (<c>kzh-tag-params-snapshot-v4</c>, <c>ownership_evidence = "stamp-v4"</c>).
/// Reuses <see cref="OwnershipStamp"/> from <c>CadMcp.Host.Core</c> directly and never references
/// <c>CadMcp.RevitHost</c> or creates write transactions.
/// </summary>
internal static class TagParamsSnapshotCollector
{
    public const string SnapshotVersion = "kzh-tag-params-snapshot-v4";
    public const string OwnershipEvidence = "stamp-v4";
    public const string HostOwner = "cad-mcp-core/revit-host";

    private static readonly Guid MapSchemaGuid = new("6f0c2a8e-3b1d-4c61-9a57-cad0c0de0010");
    private static readonly Guid OwnSchemaGuid = new("6f0c2a8e-3b1d-4c61-9a57-cad0c0de0002");

    private static readonly long OstRebar = (long)BuiltInCategory.OST_Rebar;
    private static readonly long OstRebarTags = (long)BuiltInCategory.OST_RebarTags;
    private static readonly long OstMultiCategoryTags = (long)BuiltInCategory.OST_MultiCategoryTags;

    public static JsonObject Collect(Document doc, CollectorRequest req)
    {
        var mapObj = ReadMap(doc);
        var mapInner = mapObj?["map"] as JsonObject;
        var entries = (mapInner?["entries"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();

        var mapSourceGuids = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            var sg = e["source_guid"] is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : null;
            if (!string.IsNullOrEmpty(sg))
                mapSourceGuids.Add(sg);
        }

        var profileShapeGuids = new SortedSet<string>(req.ShapeParamGuids, StringComparer.Ordinal);
        var srcGuids = new SortedSet<string>(profileShapeGuids, StringComparer.Ordinal);
        foreach (var sg in mapSourceGuids) srcGuids.Add(sg);

        var interest = GuidsOfInterest(mapInner, req.ExtraGuids);
        var parsedInterest = interest.Select(g => (Text: g, Guid: Guid.Parse(g))).ToList();
        var parsedSrcGuids = srcGuids.Select(g => (Text: g, Guid: Guid.Parse(g))).ToList();

        var ownSchema = Schema.Lookup(OwnSchemaGuid);

        var rebarsArr = new JsonArray();
        var rebarIds = new HashSet<long>();
        foreach (var r in new FilteredElementCollector(doc).OfClass(typeof(Rebar)).Cast<Rebar>())
        {
            var rid = CollectorHelpers.Idv(r.Id);
            rebarIds.Add(rid);
            var typeId = r.GetTypeId();
            var t = doc.GetElement(typeId);
            var driven = r.IsRebarShapeDriven();
            Element? shape = null;
            if (driven)
            {
                try { shape = doc.GetElement(r.GetShapeId()); } catch { }
            }

            var shapeParamsObj = new JsonObject();
            foreach (var (gText, gVal) in parsedSrcGuids)
                shapeParamsObj[gText] = CollectorHelpers.NumericParamMmOrInt(r.get_Parameter(gVal));

            var nativeObj = new JsonObject
            {
                ["bar_diameter_mm"] = t is not null ? CollectorHelpers.NumericParamMmOrInt(t.get_Parameter(BuiltInParameter.REBAR_BAR_DIAMETER)) : null,
                ["bar_length_mm"] = CollectorHelpers.NumericParamMmOrInt(r.get_Parameter(BuiltInParameter.REBAR_ELEM_LENGTH)),
                ["min_length_mm"] = CollectorHelpers.NumericParamMmOrInt(r.get_Parameter(BuiltInParameter.REBAR_MIN_LENGTH)),
                ["max_length_mm"] = CollectorHelpers.NumericParamMmOrInt(r.get_Parameter(BuiltInParameter.REBAR_MAX_LENGTH)),
                ["quantity"] = CollectorHelpers.NumericParamMmOrInt(r.get_Parameter(BuiltInParameter.REBAR_ELEM_QUANTITY_OF_BARS)),
                ["spacing_mm"] = CollectorHelpers.NumericParamMmOrInt(r.get_Parameter(BuiltInParameter.REBAR_ELEM_BAR_SPACING)),
                ["layout_rule"] = r.LayoutRule.ToString(),
                ["distribution_type"] = ReadDistribution(r),
                ["distribution_type_raw"] = ReadDistributionRaw(r),
                ["is_shape_driven"] = driven,
                ["positions"] = r.NumberOfBarPositions,
                ["gaps_mm"] = ReadGapsTransform(r),
                ["gaps_centerline_mm"] = ReadGapsCenterline(r),
                ["shape"] = CollectorHelpers.SafeName(shape),
                ["shape_params"] = shapeParamsObj,
            };

            var storedObj = new JsonObject();
            foreach (var (gText, gVal) in parsedInterest)
            {
                storedObj[gText] = new JsonObject
                {
                    ["instance"] = CollectorHelpers.ReadStoredParam(r.get_Parameter(gVal)),
                    ["type"] = CollectorHelpers.ReadStoredParam(t?.get_Parameter(gVal)),
                };
            }

            var (stampObj, stampKind) = ReadStamp(r, ownSchema);
            rebarsArr.Add(new JsonObject
            {
                ["id"] = rid,
                ["unique_id"] = r.UniqueId,
                ["type"] = CollectorHelpers.SafeName(t),
                ["type_id"] = CollectorHelpers.Idv(typeId),
                ["stamp"] = stampObj,
                ["owned"] = stampKind == StampKind.Verified,
                ["native"] = nativeObj,
                ["stored"] = storedObj,
            });
        }

        var barTypesArr = new JsonArray();
        var barTypeIds = new HashSet<long>();
        foreach (var bt in new FilteredElementCollector(doc).OfClass(typeof(RebarBarType)).Cast<RebarBarType>())
        {
            var tid = CollectorHelpers.Idv(bt.Id);
            barTypeIds.Add(tid);
            var stored = new JsonObject();
            foreach (var (gText, gVal) in parsedInterest)
                stored[gText] = CollectorHelpers.ReadStoredParam(bt.get_Parameter(gVal));

            barTypesArr.Add(new JsonObject
            {
                ["id"] = tid,
                ["name"] = CollectorHelpers.SafeName(bt),
                ["diameter_mm"] = CollectorHelpers.NumericParamMmOrInt(bt.get_Parameter(BuiltInParameter.REBAR_BAR_DIAMETER)),
                ["stored"] = stored,
            });
        }

        var presentGuids = parsedInterest
            .Where(x => SharedParameterElement.Lookup(doc, x.Guid) is not null)
            .ToList();
        var othersArr = new JsonArray();
        if (presentGuids.Count > 0)
        {
            foreach (var e in new FilteredElementCollector(doc).WhereElementIsNotElementType())
            {
                if (rebarIds.Contains(CollectorHelpers.Idv(e.Id))) continue;
                AddOtherCategoryValues(othersArr, e, presentGuids, isType: false, ownSchema);
            }
            foreach (var e in new FilteredElementCollector(doc).WhereElementIsElementType())
            {
                if (barTypeIds.Contains(CollectorHelpers.Idv(e.Id))) continue;
                AddOtherCategoryValues(othersArr, e, presentGuids, isType: true, ownSchema);
            }
        }

        var tagsArr = new JsonArray();
        foreach (var tg in new FilteredElementCollector(doc).OfClass(typeof(IndependentTag)).Cast<IndependentTag>())
        {
            try
            {
                var cat = tg.Category;
                var cid = cat is not null ? CollectorHelpers.Idv(cat.Id) : (long?)null;
                if (cid is null || (cid != OstRebarTags && cid != OstMultiCategoryTags))
                    continue;

                var tt = doc.GetElement(tg.GetTypeId()) as ElementType;
                var taggedIds = new JsonArray();
                foreach (var rf in tg.GetTaggedReferences())
                    taggedIds.Add(CollectorHelpers.Idv(rf.ElementId));

                tagsArr.Add(new JsonObject
                {
                    ["id"] = CollectorHelpers.Idv(tg.Id),
                    ["category"] = cat!.Name,
                    ["category_id"] = cid.Value,
                    ["family"] = tt?.FamilyName,
                    ["type"] = CollectorHelpers.SafeName(tt),
                    ["text"] = tg.TagText,
                    ["owner_view"] = CollectorHelpers.Idv(tg.OwnerViewId),
                    ["tagged"] = taggedIds,
                });
            }
            catch (Exception ex)
            {
                tagsArr.Add(new JsonObject
                {
                    ["id"] = CollectorHelpers.Idv(tg.Id),
                    ["error"] = ex.Message,
                });
            }
        }

        var sheetsArr = new JsonArray();
        foreach (var sh in new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>())
        {
            try
            {
                var viewsArr = new JsonArray();
                foreach (var vid in sh.GetAllPlacedViews())
                    viewsArr.Add(CollectorHelpers.Idv(vid));
                sheetsArr.Add(new JsonObject
                {
                    ["id"] = CollectorHelpers.Idv(sh.Id),
                    ["number"] = sh.SheetNumber,
                    ["views"] = viewsArr,
                });
            }
            catch { }
        }

        var sharedGuids = new FilteredElementCollector(doc)
            .OfClass(typeof(SharedParameterElement))
            .Cast<SharedParameterElement>()
            .Select(s => s.GuidValue.ToString("D"))
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();
        var sharedGuidsArr = new JsonArray();
        foreach (var g in sharedGuids) sharedGuidsArr.Add(g);

        var families = new FilteredElementCollector(doc)
            .OfClass(typeof(Family))
            .Cast<Family>()
            .Select(f => f.Name)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();
        var familiesArr = new JsonArray();
        foreach (var f in families) familiesArr.Add(f);

        var profShapeArr = new JsonArray();
        foreach (var g in profileShapeGuids) profShapeArr.Add(g);
        var mapShapeArr = new JsonArray();
        foreach (var g in mapSourceGuids) mapShapeArr.Add(g);

        return new JsonObject
        {
            ["map"] = mapObj,
            ["ownership_evidence"] = OwnershipEvidence,
            ["bindings"] = ReadBindings(doc),
            ["builtin_category_ids"] = new JsonObject
            {
                ["OST_Rebar"] = OstRebar,
                ["OST_RebarTags"] = OstRebarTags,
                ["OST_MultiCategoryTags"] = OstMultiCategoryTags,
            },
            ["rebar"] = rebarsArr,
            ["bar_types"] = barTypesArr,
            ["other_category_values"] = othersArr,
            ["tags"] = tagsArr,
            ["sheets"] = sheetsArr,
            ["shape_param_sources"] = new JsonObject
            {
                ["profile"] = profShapeArr,
                ["map"] = mapShapeArr,
            },
            ["shared_guids"] = sharedGuidsArr,
            ["families"] = familiesArr,
        };
    }

    private static JsonObject? ReadMap(Document doc)
    {
        var schema = Schema.Lookup(MapSchemaGuid);
        if (schema is null) return null;
        foreach (var ds in new FilteredElementCollector(doc).OfClass(typeof(DataStorage)).Cast<DataStorage>())
        {
            var ent = ds.GetEntity(schema);
            if (!ent.IsValid()) continue;
            var rawJson = ent.Get<string>("MapJson");
            var updatedUtc = ent.Get<string>("UpdatedUtc");
            return new JsonObject
            {
                ["storage_id"] = CollectorHelpers.Idv(ds.Id),
                ["map"] = JsonNode.Parse(rawJson),
                ["updated_utc"] = updatedUtc,
            };
        }
        return null;
    }

    private static JsonArray ReadBindings(Document doc)
    {
        var outArr = new JsonArray();
        var it = doc.ParameterBindings.ForwardIterator();
        while (it.MoveNext())
        {
            var def = it.Key;
            var binding = it.Current;
            string? guid = null;
            if (def is InternalDefinition idef && doc.GetElement(idef.Id) is SharedParameterElement spe)
                guid = spe.GuidValue.ToString("D");

            var catNames = new List<string>();
            var catIds = new List<long>();
            try
            {
                if (binding is ElementBinding eb)
                {
                    foreach (Category c in eb.Categories)
                    {
                        catNames.Add(c.Name);
                        catIds.Add(CollectorHelpers.Idv(c.Id));
                    }
                }
            }
            catch { }

            catNames.Sort(StringComparer.Ordinal);
            catIds.Sort();

            var catsArr = new JsonArray();
            foreach (var n in catNames) catsArr.Add(n);
            var idsArr = new JsonArray();
            foreach (var id in catIds) idsArr.Add(id);

            outArr.Add(new JsonObject
            {
                ["name"] = def.Name,
                ["guid"] = guid,
                ["kind"] = binding is TypeBinding ? "type" : "instance",
                ["categories"] = catsArr,
                ["category_ids"] = idsArr,
            });
        }
        return outArr;
    }

    private static (JsonObject Obj, StampKind Kind) ReadStamp(Element e, Schema? ownSchema)
    {
        if (ownSchema is null)
            return (new JsonObject { ["kind"] = "none", ["owner"] = null, ["digest"] = null }, StampKind.None);

        var ent = e.GetEntity(ownSchema);
        if (!ent.IsValid())
            return (new JsonObject { ["kind"] = "none", ["owner"] = null, ["digest"] = null }, StampKind.None);

        string? owner = null;
        string? digest = null;
        try { owner = ent.Get<string>("Owner"); } catch { }
        try { digest = ent.Get<string>("Digest"); } catch { }

        var kind = OwnershipStamp.Classify(owner, digest, HostOwner, e.UniqueId);
        return (new JsonObject
        {
            ["kind"] = OwnershipStamp.Name(kind),
            ["owner"] = owner,
            ["digest"] = digest,
        }, kind);
    }

    private static bool IsBarIncluded(Rebar r, int index)
    {
        try { return r.DoesBarExistAtPosition(index); } catch { return false; }
    }

    private static JsonArray? ReadGapsTransform(Rebar r)
    {
        try
        {
            if (!r.IsRebarShapeDriven()) return null;
            var acc = r.GetShapeDrivenAccessor();
            var pts = new List<XYZ>();
            for (var i = 0; i < r.NumberOfBarPositions; i++)
            {
                if (IsBarIncluded(r, i))
                    pts.Add(acc.GetBarPositionTransform(i).Origin);
            }
            var arr = new JsonArray();
            for (var k = 1; k < pts.Count; k++)
                arr.Add(CollectorHelpers.ToMm(pts[k].DistanceTo(pts[k - 1])));
            return arr;
        }
        catch
        {
            return null;
        }
    }

    private static JsonArray? ReadGapsCenterline(Rebar r)
    {
        try
        {
            var pts = new List<XYZ>();
            for (var i = 0; i < r.NumberOfBarPositions; i++)
            {
                if (!IsBarIncluded(r, i)) continue;
                var cs = r.GetTransformedCenterlineCurves(false, true, true, MultiplanarOption.IncludeOnlyPlanarCurves, i);
                if (cs is null || cs.Count == 0) return null;
                pts.Add(cs[0].GetEndPoint(0));
            }
            if (pts.Count < 2) return new JsonArray();
            var span = pts[^1] - pts[0];
            if (span.GetLength() < 1e-9) return null;
            var dir = span.Normalize();
            var arr = new JsonArray();
            for (var k = 1; k < pts.Count; k++)
                arr.Add(CollectorHelpers.ToMm(Math.Abs((pts[k] - pts[k - 1]).DotProduct(dir))));
            return arr;
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadDistribution(Rebar r)
    {
        try
        {
            var p = r.get_Parameter(BuiltInParameter.REBAR_DISTRIBUTION_TYPE);
            if (p is null || !p.HasValue) return null;
            int? raw = p.StorageType == StorageType.Integer ? p.AsInteger() : null;
            return raw switch
            {
                0 => "Uniform",
                1 => "VaryingLength",
                _ => p.AsValueString() ?? raw?.ToString(),
            };
        }
        catch
        {
            return null;
        }
    }

    private static JsonObject? ReadDistributionRaw(Rebar r)
    {
        try
        {
            var p = r.get_Parameter(BuiltInParameter.REBAR_DISTRIBUTION_TYPE);
            if (p is null || !p.HasValue) return null;
            return new JsonObject
            {
                ["storage"] = p.StorageType.ToString(),
                ["integer"] = p.StorageType == StorageType.Integer ? p.AsInteger() : null,
                ["display"] = p.AsValueString(),
            };
        }
        catch
        {
            return null;
        }
    }

    private static List<string> GuidsOfInterest(JsonObject? mapInner, IReadOnlyList<string> extraGuids)
    {
        var set = new SortedSet<string>(StringComparer.Ordinal);
        if (mapInner is not null)
        {
            foreach (var e in (mapInner["entries"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                if (e["guid"] is JsonValue jv && jv.TryGetValue<string>(out var g) && !string.IsNullOrEmpty(g))
                    set.Add(g);
            }
            foreach (var h in (mapInner["history"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                foreach (var r in (h["retired_details"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    if (r["guid"] is JsonValue jv && jv.TryGetValue<string>(out var g) && !string.IsNullOrEmpty(g))
                        set.Add(g);
                }
            }
        }
        foreach (var g in extraGuids) set.Add(g);
        return [.. set];
    }

    private static void AddOtherCategoryValues(
        JsonArray others,
        Element e,
        List<(string Text, Guid Guid)> present,
        bool isType,
        Schema? ownSchema)
    {
        foreach (var (gText, gVal) in present)
        {
            var p = e.get_Parameter(gVal);
            if (p is null || !p.HasValue) continue;
            var c = e.Category;
            var (_, kind) = ReadStamp(e, ownSchema);
            var pv = CollectorHelpers.ReadStoredParam(p);
            others.Add(new JsonObject
            {
                ["guid"] = gText,
                ["element_id"] = CollectorHelpers.Idv(e.Id),
                ["is_type"] = isType,
                ["category"] = c?.Name,
                ["category_id"] = c is not null ? CollectorHelpers.Idv(c.Id) : null,
                ["stamp"] = OwnershipStamp.Name(kind),
                ["owned"] = kind == StampKind.Verified,
                ["value"] = pv["value"]?.DeepClone(),
            });
        }
    }
}
