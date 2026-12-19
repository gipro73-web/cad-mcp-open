using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace CadMcp.RevitCollector;

/// <summary>
/// Shared read-only Revit 2027 API helpers for <c>CadMcp.RevitCollector</c>.
/// Length conversion uses <see cref="UnitUtils.IsMeasurableSpec"/> + <see cref="UnitUtils.GetValidUnits"/>
/// (POST-STAB-FIX-01 REAUD-005.3), never substring matching on spec names.
/// </summary>
internal static class CollectorHelpers
{
    public const double FeetToMm = 304.8;

    public static long Idv(ElementId? id) => id is null ? -1L : id.Value;

    public static long? IdvOrNull(ElementId? id) => id is null ? null : id.Value;

    public static string? SafeName(Element? e)
    {
        if (e is null) return null;
        try
        {
            return e.Name;
        }
        catch
        {
            return null;
        }
    }

    public static string? SafeCategoryName(Category? c)
    {
        if (c is null) return null;
        try
        {
            return c.Name;
        }
        catch
        {
            return null;
        }
    }

    public static double ToMm(double internalFeet) =>
        Math.Round(UnitUtils.ConvertFromInternalUnits(internalFeet, UnitTypeId.Millimeters), 6, MidpointRounding.ToEven);

    public static bool SameUnit(ForgeTypeId a, ForgeTypeId b)
    {
        if (a.Equals(b)) return true;
        var ta = a.TypeId ?? "";
        var tb = b.TypeId ?? "";
        var ia = ta.IndexOf('-');
        var ib = tb.IndexOf('-');
        var pa = ia >= 0 ? ta[..ia] : ta;
        var pb = ib >= 0 ? tb[..ib] : tb;
        return string.Equals(pa, pb, StringComparison.Ordinal);
    }

    /// <summary>
    /// True iff Revit's own unit metadata declares <paramref name="spec"/> measurable and accepts
    /// <see cref="UnitTypeId.Millimeters"/> as a valid unit (REAUD-005.3).
    /// </summary>
    public static bool IsLengthSpec(ForgeTypeId? spec)
    {
        try
        {
            if (spec is null || !UnitUtils.IsMeasurableSpec(spec))
                return false;
            foreach (var u in UnitUtils.GetValidUnits(spec))
            {
                if (SameUnit(u, UnitTypeId.Millimeters))
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static string? SafeSpec(Definition? def)
    {
        if (def is null) return null;
        try
        {
            return def.GetDataType()?.TypeId;
        }
        catch
        {
            return null;
        }
    }

    public static string? SafeGroup(Definition? def)
    {
        if (def is null) return null;
        try
        {
            return def.GetGroupTypeId()?.TypeId;
        }
        catch
        {
            return null;
        }
    }

    public static JsonArray? Rgb(Color? c)
    {
        try
        {
            if (c is null || !c.IsValid) return null;
            return new JsonArray { (int)c.Red, (int)c.Green, (int)c.Blue };
        }
        catch
        {
            return null;
        }
    }

    public static JsonNode? NumericParamMmOrInt(Parameter? p)
    {
        if (p is null || !p.HasValue) return null;
        return p.StorageType switch
        {
            StorageType.Double => JsonValue.Create(ToMm(p.AsDouble())),
            StorageType.Integer => JsonValue.Create(p.AsInteger()),
            _ => null,
        };
    }

    /// <summary>
    /// Stored value record for <c>kzh-tag-params-snapshot-v4</c> (lengths in mm via REAUD-005.3).
    /// </summary>
    public static JsonObject ReadStoredParam(Parameter? p)
    {
        if (p is null)
            return new JsonObject { ["exists"] = false };

        var obj = new JsonObject
        {
            ["exists"] = true,
            ["has_value"] = p.HasValue,
            ["storage"] = p.StorageType.ToString(),
            ["read_only"] = p.IsReadOnly,
        };

        if (!p.HasValue)
        {
            obj["value"] = null;
            return obj;
        }

        switch (p.StorageType)
        {
            case StorageType.Double:
            {
                ForgeTypeId? spec = null;
                try { spec = p.Definition?.GetDataType(); } catch { }
                var isLen = IsLengthSpec(spec);
                obj["spec"] = spec?.TypeId;
                obj["spec_length"] = isLen;
                obj["value"] = isLen ? ToMm(p.AsDouble()) : p.AsDouble();
                break;
            }
            case StorageType.Integer:
                obj["value"] = p.AsInteger();
                break;
            case StorageType.String:
                obj["value"] = p.AsString();
                break;
            default:
                obj["value"] = Idv(p.AsElementId());
                break;
        }
        return obj;
    }

    /// <summary>
    /// Full parameter metadata record for <c>cadmcp-adsk-kzh-inventory-v1</c>.
    /// </summary>
    public static JsonObject ReadInventoryParam(Document doc, Parameter p)
    {
        var def = p.Definition;
        var obj = new JsonObject
        {
            ["name"] = def?.Name,
            ["storage"] = p.StorageType.ToString(),
            ["read_only"] = p.IsReadOnly,
            ["has_value"] = p.HasValue,
            ["shared_guid"] = null,
            ["builtin"] = null,
        };

        try
        {
            if (p.IsShared)
                obj["shared_guid"] = p.GUID.ToString("D");
        }
        catch { }

        try
        {
            if (def is InternalDefinition idef && idef.BuiltInParameter != BuiltInParameter.INVALID)
                obj["builtin"] = idef.BuiltInParameter.ToString();
        }
        catch { }

        try
        {
            var spec = def?.GetDataType()?.TypeId;
            if (spec is not null)
                obj["spec"] = spec;
        }
        catch { }

        try
        {
            switch (p.StorageType)
            {
                case StorageType.String:
                    obj["value"] = p.AsString();
                    break;
                case StorageType.Integer:
                    obj["value"] = p.AsInteger();
                    break;
                case StorageType.Double:
                    obj["value_internal"] = p.AsDouble();
                    break;
                case StorageType.ElementId:
                {
                    var eid = p.AsElementId();
                    var iv = Idv(eid);
                    obj["value"] = iv;
                    var el = eid is not null && iv > 0 ? doc.GetElement(eid) : null;
                    obj["ref_name"] = SafeName(el);
                    obj["ref_class"] = el?.GetType().Name;
                    break;
                }
            }
            obj["display"] = p.AsValueString();
        }
        catch (Exception ex)
        {
            obj["error"] = ex.Message;
        }

        return obj;
    }
}
