using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using CadMcp.Host.Core;

namespace CadMcp.RevitHost;

/// <summary>Exact resolution of document elements. Ids are document-local and always paired with names.</summary>
internal static class Resolve
{
    public static readonly IReadOnlyDictionary<string, BuiltInCategory> Categories = new Dictionary<string, BuiltInCategory>(StringComparer.Ordinal)
    {
        ["structural_foundations"] = BuiltInCategory.OST_StructuralFoundation,
        ["structural_columns"] = BuiltInCategory.OST_StructuralColumns,
        ["structural_framing"] = BuiltInCategory.OST_StructuralFraming,
        ["structural_connections"] = BuiltInCategory.OST_StructConnections,
        ["generic_models"] = BuiltInCategory.OST_GenericModel,
        ["title_blocks"] = BuiltInCategory.OST_TitleBlocks,
        ["rebar_tags"] = BuiltInCategory.OST_RebarTags,
        ["structural_foundation_tags"] = BuiltInCategory.OST_StructuralFoundationTags,
        ["structural_framing_tags"] = BuiltInCategory.OST_StructuralFramingTags,
        ["structural_column_tags"] = BuiltInCategory.OST_StructuralColumnTags,
        ["spot_elevation_symbols"] = BuiltInCategory.OST_SpotElevSymbols,
        ["generic_annotations"] = BuiltInCategory.OST_GenericAnnotation,
        ["multi_category_tags"] = BuiltInCategory.OST_MultiCategoryTags,   // KR-06: CPSK_0108 universal tags
    };

    /// <summary>Categories whose view graphics may be overridden (view.set_graphics). Read/visibility only, never deletion.</summary>
    public static readonly IReadOnlyDictionary<string, BuiltInCategory> GraphicCategories = new Dictionary<string, BuiltInCategory>(StringComparer.Ordinal)
    {
        ["structural_foundations"] = BuiltInCategory.OST_StructuralFoundation,
        ["rebar"] = BuiltInCategory.OST_Rebar,
        ["grids"] = BuiltInCategory.OST_Grids,
        ["levels"] = BuiltInCategory.OST_Levels,
        ["dimensions"] = BuiltInCategory.OST_Dimensions,
        ["spot_elevations"] = BuiltInCategory.OST_SpotElevations,
        ["rebar_tags"] = BuiltInCategory.OST_RebarTags,
        ["structural_foundation_tags"] = BuiltInCategory.OST_StructuralFoundationTags,
        ["sections"] = BuiltInCategory.OST_Sections,
        ["structural_connections"] = BuiltInCategory.OST_StructConnections,   // e.g. anchor bolts nested in ADSK footing families
        ["generic_models"] = BuiltInCategory.OST_GenericModel,
    };

    public static BuiltInCategory Category(string? key) =>
        key != null && Categories.TryGetValue(key, out var c)
            ? c
            : throw new HostError(ErrorCodes.BadRequest, $"Unknown category key '{key}'. Allowed: {string.Join(", ", Categories.Keys)}.");

    public static ElementId Id(long v) => new(v);

    public static string FamilyName(ElementType t) => t is FamilySymbol fs ? fs.Family.Name : t.FamilyName;

    /// <summary>{family, type} exact, optionally {type_id} that must carry exactly these names.</summary>
    public static FamilySymbol FamilySymbol(Document doc, BuiltInCategory cat, JsonObject spec)
    {
        var family = Json.Str(spec, "family", true)!;
        var type = Json.Str(spec, "type", true)!;
        var typeId = Json.Long(spec, "type_id", false);
        var symbols = new FilteredElementCollector(doc).OfCategory(cat).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>().ToList();
        if (typeId != null)
        {
            var byId = doc.GetElement(Id(typeId.Value)) as FamilySymbol
                ?? throw new HostError(ErrorCodes.NotFound, $"type_id {typeId} is not a family type.");
            if (byId.Category?.BuiltInCategory != cat || byId.Family.Name != family || byId.Name != type)
                throw new HostError(ErrorCodes.IdNameMismatch,
                    $"type_id {typeId} is '{byId.Family.Name}' / '{byId.Name}', not '{family}' / '{type}'.");
            return byId;
        }
        var famName = NameMatch.ResolveExact(symbols.Select(s => s.Family.Name).Distinct(), n => n, family, "Family");
        var inFamily = symbols.Where(s => s.Family.Name == famName);
        return NameMatch.ResolveExact(inFamily, s => s.Name, type, $"Type of family '{famName}'");
    }

    public static Material Material(Document doc, JsonObject spec)
    {
        var name = Json.Str(spec, "name", true)!;
        var id = Json.Long(spec, "id", false);
        var all = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>();
        if (id != null)
        {
            var m = doc.GetElement(Id(id.Value)) as Material ?? throw new HostError(ErrorCodes.NotFound, $"Material id {id} not found.");
            if (m.Name != name) throw new HostError(ErrorCodes.IdNameMismatch, $"Material id {id} is '{m.Name}', not '{name}'.");
            return m;
        }
        return NameMatch.ResolveExact(all, m => m.Name, name, "Material");
    }

    public static RebarBarType BarType(Document doc, string? name) =>
        NameMatch.ResolveExact(new FilteredElementCollector(doc).OfClass(typeof(RebarBarType)).Cast<RebarBarType>(),
            b => b.Name, name ?? "", "RebarBarType");

    public static RebarCoverType CoverType(Document doc, string? name) =>
        NameMatch.ResolveExact(new FilteredElementCollector(doc).OfClass(typeof(RebarCoverType)).Cast<RebarCoverType>(),
            c => c.Name, name ?? "", "RebarCoverType");

    public static Level Level(Document doc, string? name) =>
        NameMatch.ResolveExact(new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>(), l => l.Name, name ?? "", "Level");

    public static T Element<T>(Document doc, long? id, string what) where T : Element =>
        id == null
            ? throw new HostError(ErrorCodes.BadRequest, $"{what} id is required.")
            : doc.GetElement(Id(id.Value)) as T ?? throw new HostError(ErrorCodes.NotFound, $"{what} {id} not found or wrong class.");
}

internal static class Units
{
    public static double FromMm(double mm) => UnitUtils.ConvertToInternalUnits(mm, UnitTypeId.Millimeters);
    public static double ToMm(double ft) => Math.Round(UnitUtils.ConvertFromInternalUnits(ft, UnitTypeId.Millimeters), 6);
    public static XYZ Point(JsonObject o) => new(FromMm(Json.Dbl(o, "x", true)!.Value), FromMm(Json.Dbl(o, "y", true)!.Value), FromMm(Json.Dbl(o, "z", false) ?? 0));
    public static JsonObject PointJson(XYZ p) => new() { ["x"] = ToMm(p.X), ["y"] = ToMm(p.Y), ["z"] = ToMm(p.Z) };
}

/// <summary>Parameter writes with explicit units and exactly-one-parameter-per-name rule.</summary>
internal static class Params
{
    /// <summary>Length-like specs reported in mm (KR-06: reinforcement length, bar diameter and spacing as well as length).</summary>
    public static bool IsLengthSpec(ForgeTypeId t) =>
        t == SpecTypeId.Length || t == SpecTypeId.ReinforcementLength || t == SpecTypeId.BarDiameter || t == SpecTypeId.ReinforcementSpacing;

    /// <summary>"@BUILT_IN_NAME" addresses a built-in parameter exactly (for names that are not unique, e.g. two "Quantity"
    /// parameters on a rebar set); any other key is a parameter name that must be unique on the element.</summary>
    private static IList<Parameter> Find(Element e, string name)
    {
        if (name.StartsWith('@'))
        {
            if (!Enum.TryParse<BuiltInParameter>(name[1..], out var bip))
                throw new HostError(ErrorCodes.BadRequest, $"'{name}' is not a built-in parameter name.");
            var bp = e.get_Parameter(bip);
            return bp == null ? new List<Parameter>() : new List<Parameter> { bp };
        }
        return e.GetParameters(name);
    }

    public static JsonObject SetAll(Element e, JsonObject? spec)
    {
        var report = new JsonObject();
        if (spec == null) return report;
        // Key-schedule assignments first: in ADSK KZh v3.0 a key drives other instance parameters,
        // which become read-only once the key is set.
        var ordered = spec.Where(kv => kv.Value is JsonObject o && o["key"] != null)
            .Concat(spec.Where(kv => !(kv.Value is JsonObject o && o["key"] != null))).ToList();
        // AUD-011: derived tag parameters on rebar and bar types are written only by bind / sync (which keep the ledger)
        var derived = TagParamMap.IsRebarElement(e) ? TagParamMap.DerivedGuids(e.Document) : new HashSet<Guid>();
        foreach (var kv in ordered)
        {
            var name = kv.Key;
            var val = kv.Value as JsonObject ?? throw new HostError(ErrorCodes.BadRequest, $"Parameter '{name}' must be an object {{value, unit}}.");
            var matches = Find(e, name);
            if (matches.Count == 0) throw new HostError(ErrorCodes.NotFound, $"Parameter '{name}' not found on element {e.Id.Value}.");
            if (matches.Count > 1) throw new HostError(ErrorCodes.Ambiguous, $"Parameter name '{name}' is not unique on element {e.Id.Value}.");
            var p = matches[0];
            if (p.IsReadOnly) throw new HostError(ErrorCodes.ParameterReadOnly, $"Parameter '{name}' is read-only.");
            if (p.IsShared && derived.Contains(p.GUID))
                throw new HostError(ErrorCodes.ParameterReadOnly,
                    $"Parameter '{name}' is a derived tag parameter kept equal to native values by model.sync_tag_parameters; "
                    + "a deliberately different value is a manual edit in Revit, which the host keeps as an override.");
            var unit = (string?)val["unit"];
            bool ok;
            switch (p.StorageType)
            {
                case StorageType.Double:
                    ok = p.Set(ToInternal(p, name, val));
                    break;
                case StorageType.Integer:
                    ok = p.Set((int)(Json.Long(val, "value", true)!.Value));
                    break;
                case StorageType.String:
                    ok = p.Set((string?)val["value"] ?? "");
                    break;
                case StorageType.ElementId when val["key"] is JsonValue kv2 && kv2.TryGetValue<string>(out var keyName):
                    var key = KeySchedules.ResolveKey(e.Document, name, keyName);
                    ok = p.Set(key.Id);
                    break;
                default:
                    throw new HostError(ErrorCodes.Unsupported,
                        $"Parameter '{name}' stores an ElementId; only key-schedule keys ({{\"key\": \"<exact key name>\"}}) are accepted.");
            }
            if (!ok) throw new HostError(ErrorCodes.RevitApiError, $"Revit refused the value of '{name}'.");
            report[name] = Read(p);
        }
        return report;
    }

    private static double ToInternal(Parameter p, string name, JsonObject val)
    {
        var spec2 = p.Definition.GetDataType();
        var number = Json.Dbl(val, "value", true)!.Value;
        var unit = (string?)val["unit"];
        if (spec2 == SpecTypeId.Length && unit == "mm") return Units.FromMm(number);
        if (spec2 == SpecTypeId.Angle && unit == "deg") return UnitUtils.ConvertToInternalUnits(number, UnitTypeId.Degrees);
        if (spec2 == SpecTypeId.Number && (unit == null || unit == "number")) return number;
        if (spec2 == SpecTypeId.MassPerUnitLength && unit == "kg/m") return UnitUtils.ConvertToInternalUnits(number, UnitTypeId.KilogramsPerMeter);
        throw new HostError(ErrorCodes.UnitMismatch, $"Parameter '{name}' has spec '{spec2.TypeId}'; unit '{unit}' is not accepted.");
    }

    /// <summary>Compare parameters with a {name: {value, unit} | {key}} spec; returns mismatches (empty = all equal).</summary>
    public static JsonArray Mismatches(Element e, JsonObject? spec)
    {
        var bad = new JsonArray();
        if (spec == null) return bad;
        foreach (var kv in spec)
        {
            var val = (JsonObject)kv.Value!;
            var m = e.GetParameters(kv.Key);
            if (m.Count != 1) { bad.Add(new JsonObject { ["name"] = kv.Key, ["problem"] = $"{m.Count} parameters with this name" }); continue; }
            var p = m[0];
            bool eq = p.StorageType switch
            {
                StorageType.Double => Math.Abs(p.AsDouble() - ToInternal(p, kv.Key, val)) < 1e-9,
                StorageType.Integer => p.AsInteger() == (int)(Json.Long(val, "value", true)!.Value),
                StorageType.String => (p.AsString() ?? "") == ((string?)val["value"] ?? ""),
                StorageType.ElementId => e.Document.GetElement(p.AsElementId())?.Name == (string?)val["key"],
                _ => false,
            };
            if (!eq) bad.Add(new JsonObject { ["name"] = kv.Key, ["expected"] = val.DeepClone(), ["actual"] = Read(p) });
        }
        return bad;
    }

    public static JsonObject Read(Parameter p) => new()
    {
        ["shared_guid"] = p.IsShared ? p.GUID.ToString() : null,
        ["storage"] = p.StorageType.ToString(),
        ["display"] = p.AsValueString(),
        ["value_mm"] = p.StorageType == StorageType.Double && IsLengthSpec(p.Definition.GetDataType()) ? Units.ToMm(p.AsDouble()) : null,
        ["has_value"] = p.HasValue,
        ["value_number"] = p.StorageType == StorageType.Double && p.HasValue && !IsLengthSpec(p.Definition.GetDataType()) ? p.AsDouble() : null,
        ["value"] = p.StorageType switch
        {
            StorageType.String => p.AsString(),
            StorageType.Integer => p.AsInteger(),
            StorageType.ElementId => p.AsElementId().Value,
            _ => null,
        },
        ["ref_name"] = p.StorageType == StorageType.ElementId && p.AsElementId().Value > 0
            ? p.Element?.Document.GetElement(p.AsElementId())?.Name : null,
    };
}

/// <summary>Key schedules (ADSK KZh v3.0 rebar classification keys and others), read and resolved by exact names.</summary>
internal static class KeySchedules
{
    public static List<ViewSchedule> ForParameter(Document doc, string keyParameterName) =>
        new FilteredElementCollector(doc).OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>()
            .Where(v => !v.IsTemplate && v.Definition.IsKeySchedule && v.KeyScheduleParameterName == keyParameterName).ToList();

    public static IList<Element> Keys(Document doc, ViewSchedule vs) =>
        new FilteredElementCollector(doc, vs.Id).WhereElementIsNotElementType().ToElements();

    public static Element ResolveKey(Document doc, string keyParameterName, string keyName)
    {
        var schedules = ForParameter(doc, keyParameterName);
        if (schedules.Count == 0) throw new HostError(ErrorCodes.NotFound, $"No key schedule defines the key parameter '{keyParameterName}'.");
        if (schedules.Count > 1)
            throw new HostError(ErrorCodes.Ambiguous, $"{schedules.Count} key schedules define '{keyParameterName}': " +
                string.Join(", ", schedules.Select(s => s.Name)));
        return NameMatch.ResolveExact(Keys(doc, schedules[0]), k => k.Name, keyName, $"Key of '{schedules[0].Name}'");
    }

    public static JsonObject Json(Document doc, ViewSchedule vs)
    {
        var sd = vs.Definition;
        var fields = new List<string>();
        for (var i = 0; i < sd.GetFieldCount(); i++)
        {
            fields.Add(sd.GetField(i).GetName());
        }
        var keys = new JsonArray();
        foreach (var k in Keys(doc, vs).OrderBy(k => k.Name, StringComparer.Ordinal))
        {
            var vals = new JsonObject();
            foreach (var fn in fields)
            {
                var m = k.GetParameters(fn);
                vals[fn] = m.Count == 1 ? Params.Read(m[0]) : new JsonObject { ["matches"] = m.Count };
            }
            keys.Add(new JsonObject { ["id"] = k.Id.Value, ["name"] = k.Name, ["values"] = vals });
        }
        return new JsonObject
        {
            ["id"] = vs.Id.Value, ["name"] = vs.Name, ["category"] = Category.GetCategory(doc, sd.CategoryId)?.Name,
            ["key_parameter"] = vs.KeyScheduleParameterName,
            ["fields"] = new JsonArray(fields.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray()), ["keys"] = keys,
        };
    }
}

internal static class Json
{
    public static string? Str(JsonObject o, string k, bool required)
    {
        var v = (string?)o[k];
        if (required && string.IsNullOrEmpty(v)) throw new HostError(ErrorCodes.BadRequest, $"'{k}' is required.");
        return v;
    }

    public static double? Dbl(JsonObject o, string k, bool required)
    {
        var n = o[k];
        if (n == null) return required ? throw new HostError(ErrorCodes.BadRequest, $"'{k}' is required.") : null;
        try { return n.GetValue<double>(); }
        catch { throw new HostError(ErrorCodes.BadRequest, $"'{k}' must be a number."); }
    }

    public static long? Long(JsonObject o, string k, bool required)
    {
        var n = o[k];
        if (n == null) return required ? throw new HostError(ErrorCodes.BadRequest, $"'{k}' is required.") : null;
        try { return n.GetValue<long>(); }
        catch
        {
            try { var d = n.GetValue<double>(); if (d == Math.Floor(d)) return (long)d; } catch { }
            throw new HostError(ErrorCodes.BadRequest, $"'{k}' must be an integer.");
        }
    }

    public static JsonObject Obj(JsonObject o, string k, bool required) =>
        o[k] as JsonObject ?? (required ? throw new HostError(ErrorCodes.BadRequest, $"'{k}' object is required.") : new JsonObject());
}
