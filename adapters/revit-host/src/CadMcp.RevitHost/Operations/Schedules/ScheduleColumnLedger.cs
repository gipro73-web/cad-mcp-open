using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;

namespace CadMcp.RevitHost;

/// <summary>
/// KR-02: which fields of an owned schedule copy the HOST hid (and may therefore show again). Stored on the schedule
/// in its own extensible-storage schema, separate from the ownership stamp (CadMcpOwnershipV1 is immutable).
/// Field identity = ScheduleFieldId.IntegerValue | field name | parameter id; an entry is honoured only when all three
/// still match, otherwise it is reported as a conflict and the field is left alone. A schedule without a ledger has an
/// unknown history: nothing is shown again (fields the template hid, e.g. ADSK 'Ø_arm', are never opened by guess).
/// </summary>
internal static class ScheduleColumnLedger
{
    public static readonly Guid SchemaGuid = new("6f0c2a8e-3b1d-4c61-9a57-cad0c0de0003");
    public const string Version = "1";

    /// <summary>HostHidden: JSON array of field keys; Origin: how the history started (first host compaction / adoption).</summary>
    private static Schema GetSchema() =>
        StorageSchemas.GetOrCreate(SchemaGuid, "CadMcpScheduleColumnsV1", "Version", "HostHidden", "Origin", "UpdatedUtc");

    public static string Key(ScheduleField f) => $"{f.FieldId.IntegerValue}|{f.GetName()}|{f.ParameterId.Value}";

    public sealed record State(bool Known, HashSet<string> HostHidden, string? Origin, string? Version);

    public static State Read(ViewSchedule s)
    {
        var schema = Schema.Lookup(SchemaGuid);
        if (schema == null) return new State(false, new HashSet<string>(StringComparer.Ordinal), null, null);
        var ent = s.GetEntity(schema);
        if (!ent.IsValid()) return new State(false, new HashSet<string>(StringComparer.Ordinal), null, null);
        var keys = JsonSerializer.Deserialize<List<string>>(ent.Get<string>("HostHidden") ?? "[]") ?? new List<string>();
        return new State(true, new HashSet<string>(keys, StringComparer.Ordinal), ent.Get<string>("Origin"), ent.Get<string>("Version"));
    }

    /// <summary>Must run inside a transaction.</summary>
    public static void Write(ViewSchedule s, IEnumerable<string> hostHidden, string origin)
    {
        var ent = new Entity(GetSchema());
        ent.Set("Version", Version);
        ent.Set("HostHidden", JsonSerializer.Serialize(hostHidden.Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToList()));
        ent.Set("Origin", origin);
        ent.Set("UpdatedUtc", DateTime.UtcNow.ToString("o"));
        s.SetEntity(ent);
    }

    /// <summary>Ledger entries whose field id still exists but whose name or parameter changed (never acted on).</summary>
    public static JsonArray Conflicts(ScheduleDefinition def, IEnumerable<string> keys)
    {
        var byId = new Dictionary<int, ScheduleField>();
        for (var i = 0; i < def.GetFieldCount(); i++) { var f = def.GetField(i); byId[f.FieldId.IntegerValue] = f; }
        var out_ = new JsonArray();
        foreach (var k in keys)
        {
            var id = int.Parse(k.Split('|')[0]);
            if (!byId.TryGetValue(id, out var f)) out_.Add(new JsonObject { ["ledger"] = k, ["now"] = null });
            else if (Key(f) != k) out_.Add(new JsonObject { ["ledger"] = k, ["now"] = Key(f) });
        }
        return out_;
    }

    public static JsonObject Json(ViewSchedule s)
    {
        var st = Read(s);
        return new JsonObject
        {
            ["known"] = st.Known, ["version"] = st.Version, ["origin"] = st.Origin,
            ["host_hidden"] = new JsonArray(st.HostHidden.OrderBy(k => k, StringComparer.Ordinal).Select(k => (JsonNode)JsonValue.Create(k)!).ToArray()),
        };
    }
}
