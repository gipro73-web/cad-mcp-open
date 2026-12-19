using Autodesk.Revit.DB.ExtensibleStorage;

namespace CadMcp.RevitHost;

/// <summary>
/// The host's Extensible Storage schemas (STABILIZATION-01 S3, AUD-024: the builder was repeated in Ownership,
/// ScheduleColumnLedger and TagParamMap). Every host schema: public read, vendor-only write (vendor CADMCP), string fields
/// in the given order. A schema is identified by its GUID: an existing one is returned as is.
/// </summary>
internal static class StorageSchemas
{
    internal static Schema GetOrCreate(Guid guid, string name, params string[] stringFields)
    {
        var s = Schema.Lookup(guid);
        if (s != null) return s;
        var b = new SchemaBuilder(guid);
        b.SetSchemaName(name);
        b.SetReadAccessLevel(AccessLevel.Public);
        b.SetWriteAccessLevel(AccessLevel.Vendor);
        b.SetVendorId("CADMCP");
        foreach (var f in stringFields) b.AddSimpleField(f, typeof(string));
        return b.Finish();
    }
}
