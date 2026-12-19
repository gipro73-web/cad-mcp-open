using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using Autodesk.Revit.DB.Structure;
using CadMcp.Host.Core;

namespace CadMcp.RevitHost;

/// <summary>
/// KR-06 / tag parameters: shared parameters that rebar tag labels read (ADSK and Rocket tag families), bound by GUID
/// to Structural Rebar and kept equal to NATIVE values. Priority: native Revit parameters first (a tag label of a
/// built-in parameter needs nothing), then ADSK parameters, derived parameters only where a loaded tag family reads them.
///
/// Associativity (Revit API limits, see docs/revit_host_v0/KR06_TAG_PARAMETERS.md):
///  - a value of the bar TYPE (diameter) is a type parameter written on every RebarBarType — a rebar shows the value of
///    its current type with nothing copied to the rebar;
///  - values of the bar SET (length, spacing, shape segments) mirror native values: project parameters have no formulas
///    and tag labels cannot be edited through the API. They are recomputed by <see cref="TagParamUpdater"/> in the
///    transaction that changes the rebar, by model.sync_tag_parameters, and checked independently after reopen.
/// Review 28.11.2026 (7da431f): a value that has no native counterpart any more is CLEARED (Parameter.ClearValue, or
/// re-binding of a binding the host created, then refill), never left behind silently; impossible clears and failed
/// writes are reported; derived parameters are excluded from the ownership digest of rebar and bar types only.
/// STABILIZATION-01 S1 (AUD-003/007/010/011/018/022/032): the host keeps a LEDGER of the value it wrote last on every
/// element (map schema /3, its own entity on the map's DataStorage, written in the same transaction as the values). A
/// value is overwritten only when it is still exactly what the host wrote, or empty with no ledger record (POST-STAB-FIX-01
/// REAUD-004, policy A: an empty value where the ledger holds a host write is a manual clear); a value that differs from the
/// host's last write is a MANUAL EDIT (even with the add-in unloaded or without a write scope) and is kept and recorded
/// as an override; a value the host has no record of (a map from before the ledger, a copied element) is of UNKNOWN
/// PROVENANCE and is kept and reported — an unknown history is not a permission to overwrite. Only an explicit
/// reset_overrides lets the host overwrite them. Missing and read-only parameters are reported, never skipped.
/// </summary>
internal sealed record TagParamEntry(Guid Guid, string Name, string Binding, string Source, Guid? SourceGuid,
                                     string Action, List<long> OriginalCategories);

/// <summary>A manual override: <c>How</c> = updater_direct_edit (seen by the updater while writing was allowed) or
/// differs_from_last_host_write (found by comparing with the ledger).</summary>
internal sealed record TagParamOverride(long ElementId, Guid Guid, string Utc, string How = "");

internal sealed class TagParamMapModel
{
    public const int CurrentSchema = 3;
    public string Scope = "owned";
    public string Profile = "";
    public List<TagParamEntry> Entries = new();
    public JsonArray History = new();
    public TagWriteLedger Ledger = new();
    /// <summary>Schema of the map as it was read (2 = written before the ledger existed).</summary>
    public int SchemaVersion = CurrentSchema;
    private readonly List<TagParamOverride> _overrides = new();
    private readonly HashSet<(long, Guid)> _overrideIndex = new();

    /// <summary>Overrides were added or removed since the map was read.</summary>
    public bool OverridesChanged { get; private set; }

    public IReadOnlyList<TagParamOverride> Overrides => _overrides;
    public bool IsOverride(long id, Guid g) => _overrideIndex.Contains((id, g));
    public bool AnyOverride(Guid g) => _overrides.Any(o => o.Guid == g);

    public bool AddOverride(long id, Guid g, string how, string? utc = null, bool loading = false)
    {
        if (!_overrideIndex.Add((id, g))) return false;
        _overrides.Add(new TagParamOverride(id, g, utc ?? DateTime.UtcNow.ToString("o"), how));
        if (!loading) OverridesChanged = true;
        return true;
    }

    public int RemoveOverrides(Func<TagParamOverride, bool> match)
    {
        var gone = _overrides.Where(match).ToList();
        foreach (var o in gone) { _overrides.Remove(o); _overrideIndex.Remove((o.ElementId, o.Guid)); }
        if (gone.Count > 0) OverridesChanged = true;
        return gone.Count;
    }

    public bool NeedsWrite => OverridesChanged || Ledger.Changed || SchemaVersion < CurrentSchema;
}

internal static class TagParamMap
{
    public static readonly Guid SchemaGuid = new("6f0c2a8e-3b1d-4c61-9a57-cad0c0de0010");
    /// <summary>Ledger of last host-written values (map schema /3): own entity so that the map stays small.</summary>
    public static readonly Guid LedgerSchemaGuid = new("6f0c2a8e-3b1d-4c61-9a57-cad0c0de0012");
    public static readonly string[] Sources = { "bar_diameter", "bar_length", "bar_quantity", "bar_spacing", "bar_spacing_where_native_empty", "shape_param" };
    public static readonly string[] TypeSources = { "bar_diameter" };

    private static Schema GetSchema(Guid guid, string name, string field) =>
        StorageSchemas.GetOrCreate(guid, name, "Owner", field, "UpdatedUtc");

    public static DataStorage? FindStorage(Document doc)
    {
        var schema = Schema.Lookup(SchemaGuid);
        if (schema == null) return null;
        PerfCounters.Count("scan.data_storage");   // S4: DataStorage read (AUD-009)
        return new FilteredElementCollector(doc).OfClass(typeof(DataStorage)).Cast<DataStorage>()
            .FirstOrDefault(d => d.GetEntity(schema).IsValid());
    }

    public static int SchemaNumber(string? s) =>
        s != null && s.StartsWith("cadmcp.tag_param_map/", StringComparison.Ordinal) && int.TryParse(s["cadmcp.tag_param_map/".Length..], out var n) ? n : 2;

    public static TagParamMapModel? Read(Document doc, bool withLedger = true)
    {
        using var perf = PerfCounters.Time(withLedger ? "tag_map.read_with_ledger" : "tag_map.read");
        var ds = FindStorage(doc);
        if (ds == null) return null;
        var json = ds.GetEntity(Schema.Lookup(SchemaGuid)!).Get<string>("MapJson");
        PerfCounters.Count("tag_map.parse_map");
        if (string.IsNullOrEmpty(json) || JsonNode.Parse(json) is not JsonObject o) return null;
        var m = new TagParamMapModel { Scope = (string?)o["scope"] ?? "owned", Profile = (string?)o["profile"] ?? "", SchemaVersion = SchemaNumber((string?)o["schema"]) };
        foreach (var n in o["entries"] as JsonArray ?? new JsonArray())
        {
            var e = (JsonObject)n!;
            m.Entries.Add(new TagParamEntry(Guid.Parse((string)e["guid"]!), (string)e["name"]!, (string)e["binding"]!, (string)e["source"]!,
                e["source_guid"] is JsonValue sg && Guid.TryParse((string?)sg, out var g) ? g : null,
                (string?)e["action"] ?? "unknown",
                (e["original_categories"] as JsonArray)?.Select(x => x!.GetValue<long>()).ToList() ?? new List<long>()));
        }
        foreach (var n in o["overrides"] as JsonArray ?? new JsonArray())
        {
            var e = (JsonObject)n!;
            m.AddOverride(e["element_id"]!.GetValue<long>(), Guid.Parse((string)e["guid"]!), (string?)e["how"] ?? "", (string?)e["utc"] ?? "", loading: true);
        }
        if (o["history"] is JsonArray h) m.History = (JsonArray)h.DeepClone();
        if (withLedger && m.SchemaVersion >= 3 && Schema.Lookup(LedgerSchemaGuid) is { } ls && ds.GetEntity(ls) is { } le && le.IsValid())
        {
            var lj = le.Get<string>("LedgerJson");
            PerfCounters.Count("tag_map.parse_ledger");
            m.Ledger = TagWriteLedger.FromJson(string.IsNullOrEmpty(lj) ? null : JsonNode.Parse(lj));
        }
        return m;
    }

    public static JsonObject ToJson(TagParamMapModel m) => new()
    {
        ["schema"] = "cadmcp.tag_param_map/" + TagParamMapModel.CurrentSchema,
        ["scope"] = m.Scope,
        ["profile"] = m.Profile,
        ["entries"] = new JsonArray(m.Entries.Select(e => (JsonNode)new JsonObject
        {
            ["guid"] = e.Guid.ToString(), ["name"] = e.Name, ["binding"] = e.Binding, ["source"] = e.Source,
            ["source_guid"] = e.SourceGuid?.ToString(), ["action"] = e.Action,
            ["original_categories"] = new JsonArray(e.OriginalCategories.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()),
        }).ToArray()),
        ["overrides"] = new JsonArray(m.Overrides.Select(o => (JsonNode)new JsonObject
            { ["element_id"] = o.ElementId, ["guid"] = o.Guid.ToString(), ["utc"] = o.Utc, ["how"] = o.How }).ToArray()),
        ["history"] = m.History.DeepClone(),
    };

    /// <summary>Must run inside a transaction. A map read with schema /2 is migrated: the ledger starts empty, so every
    /// existing value that differs from its native value is of unknown provenance (kept until the engineer decides).</summary>
    public static DataStorage Write(Document doc, TagParamMapModel m)
    {
        using var perf = PerfCounters.Time("tag_map.write");
        if (m.SchemaVersion < TagParamMapModel.CurrentSchema)
        {
            m.History.Add(new JsonObject
            {
                ["utc"] = DateTime.UtcNow.ToString("o"), ["op"] = "migrate_schema", ["from"] = "cadmcp.tag_param_map/" + m.SchemaVersion,
                ["to"] = "cadmcp.tag_param_map/" + TagParamMapModel.CurrentSchema,
                ["note"] = "ledger of host-written values starts here: earlier values that differ from native are UNKNOWN_PROVENANCE and are kept",
            });
            m.SchemaVersion = TagParamMapModel.CurrentSchema;
        }
        var ds = FindStorage(doc) ?? DataStorage.Create(doc);
        var now = DateTime.UtcNow.ToString("o");
        var ent = new Entity(GetSchema(SchemaGuid, "CadMcpTagParamMapV1", "MapJson"));
        ent.Set("Owner", Ownership.Owner);
        ent.Set("MapJson", ToJson(m).ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
        ent.Set("UpdatedUtc", now);
        ds.SetEntity(ent);
        var led = new Entity(GetSchema(LedgerSchemaGuid, "CadMcpTagParamLedgerV1", "LedgerJson"));
        led.Set("Owner", Ownership.Owner);
        led.Set("LedgerJson", m.Ledger.ToJson().ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
        led.Set("UpdatedUtc", now);
        ds.SetEntity(led);
        return ds;
    }

    /// <summary>GUIDs of derived parameters of this document; used only for rebar and bar types (digest) and to keep
    /// generic parameter operations off them.</summary>
    public static HashSet<Guid> DerivedGuids(Document doc)
    {
        try { return Read(doc, withLedger: false)?.Entries.Select(e => e.Guid).ToHashSet() ?? new HashSet<Guid>(); }
        catch { return new HashSet<Guid>(); }
    }

    public static bool IsRebarElement(Element e) => e is Rebar || e is RebarBarType;
}
