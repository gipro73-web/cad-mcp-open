using System.Text.Json;
using System.Text.Json.Nodes;
using CadMcp.Host.Core;

namespace CadMcp.Server.Catalog;

public sealed record ToolSpec(
    string Name,
    string Op,
    string Description,
    JsonObject InputSchema,
    OpInfo Operation)
{
    public bool IsWrite => Operation.Kind == OpKind.Write;
    public bool NeedsDocument => Operation.NeedsDocument;
    public bool ReadOnlyHint => !IsWrite;
    public bool DestructiveHint => IsWrite && Operation.Effect == OpEffect.Modifying;
    public bool IdempotentHint => !IsWrite;
    public bool OpenWorldHint => false;

    public JsonElement InputSchemaElement { get; } = JsonSerializer.SerializeToElement(InputSchema);
}

/// <summary>
/// Single C# MCP tool catalog bound directly to <see cref="OperationCatalog.All"/> and
/// <see cref="BuildProfile"/> from <c>CadMcp.Host.Core</c>. Operation kind, document guard,
/// stability, write envelope fields, and MCP ToolAnnotations are derived directly from the host catalog.
/// </summary>
public static class ToolCatalog
{
    public const string DefaultToolset = "production";

    public static readonly IReadOnlyList<string> ValidToolsets = ["all", "experimental", "production", "test"];

    private static readonly JsonObject WriteCommon = ParseObject(
        "{\"expected_document_id\":{\"type\":\"string\",\"pattern\":\"^[0-9a-f]{32}$\",\"description\":\"document_id from revit_list_documents for the document you intend to change\"},\"idempotency_key\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":128,\"description\":\"Reuse the same key to retry the same intent safely\"},\"timeout_ms\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":900000}}");

    private static readonly JsonObject ReadDoc = ParseObject(
        "{\"expected_document_id\":{\"type\":\"string\",\"pattern\":\"^[0-9a-f]{32}$\",\"description\":\"document_id from revit_list_documents for the document you intend to change\"},\"timeout_ms\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":900000}}");

    private static readonly JsonObject EnvelopeSchemaObject = ParseObject(
        "{\"type\":\"object\",\"properties\":{\"ok\":{\"type\":\"boolean\"},\"result\":{},\"error\":{\"type\":[\"object\",\"null\"]},\"receipt\":{\"type\":[\"object\",\"null\"]}},\"required\":[\"ok\"]}");

    public static JsonObject EnvelopeSchema => (JsonObject)EnvelopeSchemaObject.DeepClone();
    public static JsonElement EnvelopeSchemaElement { get; } = JsonSerializer.SerializeToElement(EnvelopeSchemaObject);

    public static IReadOnlyList<ToolSpec> All { get; }
    private static readonly Dictionary<string, ToolSpec> ByNameMap;

    static ToolCatalog()
    {
        var specs = BuildTools();
        var seenOps = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in specs)
        {
            if (!seenOps.Add(t.Op))
                throw new InvalidOperationException($"Duplicate tool mapping for operation '{t.Op}'.");
            var props = t.InputSchema["properties"] as JsonObject
                ?? throw new InvalidOperationException($"Tool '{t.Name}' schema missing properties.");
            var hasDoc = props.ContainsKey("expected_document_id");
            if (hasDoc != t.Operation.NeedsDocument)
                throw new InvalidOperationException($"Tool '{t.Name}' expected_document_id ({hasDoc}) != NeedsDocument ({t.Operation.NeedsDocument}).");
        }

        var unmapped = OperationCatalog.All.Select(o => o.Name).Where(n => !seenOps.Contains(n)).ToArray();
        if (unmapped.Length != 1 || unmapped[0] != "session.open")
            throw new InvalidOperationException($"Catalog/tool mismatch; unmapped ops: {string.Join(", ", unmapped)}");

        All = specs;
        ByNameMap = specs.ToDictionary(t => t.Name, StringComparer.Ordinal);
    }

    public static bool IsValidToolset(string toolset) => toolset is "production" or "test" or "experimental" or "all";

    public static BuildProfile ProfileForToolset(string toolset) => toolset switch
    {
        "production" => BuildProfile.Production,
        "test" => new BuildProfile(TestHooks: true, Experimental: false),
        "experimental" => new BuildProfile(TestHooks: false, Experimental: true),
        "all" => new BuildProfile(TestHooks: true, Experimental: true),
        _ => throw new ArgumentException($"unknown toolset '{toolset}'; one of {string.Join(", ", ValidToolsets)}", nameof(toolset)),
    };

    public static IReadOnlyList<ToolSpec> ToolsFor(string toolset = DefaultToolset)
    {
        var profile = ProfileForToolset(toolset);
        return All.Where(t => profile.Exposes(t.Operation)).ToArray();
    }

    public static bool TryGet(string name, out ToolSpec spec) => ByNameMap.TryGetValue(name, out spec!);

    private static ToolSpec Define(string name, string op, string description, string ownPropsJson, params string[] ownRequired)
    {
        var info = OperationCatalog.Get(op);
        var props = ParseObject(ownPropsJson);
        var req = new JsonArray(ownRequired.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray());
        if (info.Kind == OpKind.Write)
        {
            foreach (var (k, v) in WriteCommon)
                props[k] = v?.DeepClone();
            req.Add("expected_document_id");
            req.Add("idempotency_key");
        }
        else if (info.NeedsDocument)
        {
            foreach (var (k, v) in ReadDoc)
                props[k] = v?.DeepClone();
        }
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = props,
            ["required"] = req,
            ["additionalProperties"] = false,
        };
        return new ToolSpec(name, op, description, schema, info);
    }

    private static JsonObject ParseObject(string json) =>
        (JsonObject)(JsonNode.Parse(json) ?? throw new InvalidOperationException("Invalid tool schema JSON."));

    private static ToolSpec[] BuildTools() =>
    [
        Define("revit_host_status", "host.status",
            "Host, Revit build, protocol and write-policy state (read-only).",
            "{}"),
        Define("revit_operation_status", "op.status",
            "Receipt of an earlier request (after OPERATION_PENDING or a lost connection). Never re-executes.",
            "{\"request_id\":{\"type\":\"string\",\"minLength\":1},\"idempotency_key\":{\"type\":\"string\",\"minLength\":1}}"),
        Define("revit_list_documents", "doc.list",
            "Open documents with session document_id (needed for writes), path, creation GUID and fingerprint.",
            "{}"),
        Define("revit_catalog_family_types", "catalog.family_types",
            "Exact family/type names of a category.",
            "{\"category\":{\"type\":\"string\",\"enum\":[\"structural_foundations\",\"structural_columns\",\"structural_framing\",\"structural_connections\",\"generic_models\",\"title_blocks\",\"rebar_tags\",\"structural_foundation_tags\",\"spot_elevation_symbols\",\"generic_annotations\",\"structural_framing_tags\",\"structural_column_tags\",\"multi_category_tags\"]},\"family\":{\"type\":\"string\",\"minLength\":1}}", "category"),
        Define("revit_catalog_materials", "catalog.materials",
            "Materials with class and structural asset (shared-asset count shown).",
            "{\"name_contains\":{\"type\":\"string\",\"minLength\":1}}"),
        Define("revit_catalog_rebar_bar_types", "catalog.rebar_bar_types",
            "RebarBarType names, diameters and materials.",
            "{\"diameter_mm\":{\"type\":\"number\"}}"),
        Define("revit_catalog_rebar_cover_types", "catalog.rebar_cover_types",
            "RebarCoverType names and distances.",
            "{}"),
        Define("revit_catalog_levels", "catalog.levels",
            "Levels with elevations (mm).",
            "{}"),
        Define("revit_get_elements", "element.get",
            "Element facts, bbox, ownership stamp and selected parameters.",
            "{\"ids\":{\"type\":\"array\",\"items\":{\"type\":\"integer\"},\"minItems\":1,\"maxItems\":200},\"parameters\":{\"type\":\"array\",\"items\":{\"type\":\"string\",\"minLength\":1},\"maxItems\":50},\"list_writable_parameters\":{\"type\":\"boolean\"}}", "ids"),
        Define("revit_catalog_key_schedules", "catalog.key_schedules",
            "Key schedules with their key parameter, fields and key rows (values as stored).",
            "{\"key_parameter\":{\"type\":\"string\",\"minLength\":1}}"),
        Define("revit_duplicate_material", "model.duplicate_material",
            "Duplicate an exact material under a new unique name; assets are shared, the source is verified unchanged.",
            "{\"source\":{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\",\"minLength\":1},\"id\":{\"type\":\"integer\"}},\"required\":[\"name\"],\"additionalProperties\":false},\"new_name\":{\"type\":\"string\",\"minLength\":1},\"params\":{\"type\":\"object\",\"additionalProperties\":{\"anyOf\":[{\"type\":\"object\",\"properties\":{\"value\":{\"type\":[\"number\",\"string\",\"integer\"]},\"unit\":{\"type\":\"string\",\"enum\":[\"mm\",\"deg\",\"number\",\"count\",\"kg/m\"]}},\"required\":[\"value\"],\"additionalProperties\":false},{\"type\":\"object\",\"properties\":{\"key\":{\"type\":\"string\",\"minLength\":1}},\"required\":[\"key\"],\"additionalProperties\":false}]},\"minProperties\":1},\"on_existing\":{\"type\":\"string\",\"enum\":[\"fail\",\"verify\"],\"description\":\"fail (default): NAME_CONFLICT; verify: reuse only if material/diameter/parameters match exactly\"}}", "source", "new_name"),
        Define("revit_derive_rebar_bar_type", "model.derive_rebar_bar_type",
            "Derive a RebarBarType from an exact source type with its own (different) material and type parameters. The source type and material are verified unchanged; diameters must match.",
            "{\"source\":{\"type\":\"string\",\"minLength\":1},\"new_name\":{\"type\":\"string\",\"minLength\":1},\"material\":{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\",\"minLength\":1},\"id\":{\"type\":\"integer\"}},\"required\":[\"name\"],\"additionalProperties\":false},\"type_params\":{\"type\":\"object\",\"additionalProperties\":{\"anyOf\":[{\"type\":\"object\",\"properties\":{\"value\":{\"type\":[\"number\",\"string\",\"integer\"]},\"unit\":{\"type\":\"string\",\"enum\":[\"mm\",\"deg\",\"number\",\"count\",\"kg/m\"]}},\"required\":[\"value\"],\"additionalProperties\":false},{\"type\":\"object\",\"properties\":{\"key\":{\"type\":\"string\",\"minLength\":1}},\"required\":[\"key\"],\"additionalProperties\":false}]},\"minProperties\":1},\"on_existing\":{\"type\":\"string\",\"enum\":[\"fail\",\"verify\"],\"description\":\"fail (default): NAME_CONFLICT; verify: reuse only if material/diameter/parameters match exactly\"}}", "source", "new_name", "material"),
        Define("revit_create_level", "model.create_level",
            "Create a level with an exact unique name.",
            "{\"name\":{\"type\":\"string\",\"minLength\":1},\"elevation_mm\":{\"type\":\"number\"}}", "name", "elevation_mm"),
        Define("revit_create_grid", "model.create_grid",
            "Create a straight grid with an exact unique name.",
            "{\"name\":{\"type\":\"string\",\"minLength\":1},\"start\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\"],\"additionalProperties\":false},\"end\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\"],\"additionalProperties\":false}}", "name", "start", "end"),
        Define("revit_duplicate_family_type", "model.duplicate_family_type",
            "Duplicate an exact family type (family + type) and set type parameters with explicit units.",
            "{\"category\":{\"type\":\"string\",\"enum\":[\"structural_foundations\",\"structural_columns\",\"structural_framing\",\"structural_connections\",\"generic_models\",\"title_blocks\",\"rebar_tags\",\"structural_foundation_tags\",\"spot_elevation_symbols\",\"generic_annotations\",\"structural_framing_tags\",\"structural_column_tags\",\"multi_category_tags\"]},\"source\":{\"type\":\"object\",\"properties\":{\"family\":{\"type\":\"string\",\"minLength\":1},\"type\":{\"type\":\"string\",\"minLength\":1},\"type_id\":{\"type\":\"integer\"}},\"required\":[\"family\",\"type\"],\"additionalProperties\":false},\"new_type_name\":{\"type\":\"string\",\"minLength\":1},\"type_params\":{\"type\":\"object\",\"additionalProperties\":{\"anyOf\":[{\"type\":\"object\",\"properties\":{\"value\":{\"type\":[\"number\",\"string\",\"integer\"]},\"unit\":{\"type\":\"string\",\"enum\":[\"mm\",\"deg\",\"number\",\"count\",\"kg/m\"]}},\"required\":[\"value\"],\"additionalProperties\":false},{\"type\":\"object\",\"properties\":{\"key\":{\"type\":\"string\",\"minLength\":1}},\"required\":[\"key\"],\"additionalProperties\":false}]},\"minProperties\":1}}", "category", "source", "new_type_name"),
        Define("revit_place_isolated_foundation", "model.place_isolated_foundation",
            "Place an exact Structural Foundation family type at a point on an exact level (no fallback).",
            "{\"type\":{\"type\":\"object\",\"properties\":{\"family\":{\"type\":\"string\",\"minLength\":1},\"type\":{\"type\":\"string\",\"minLength\":1},\"type_id\":{\"type\":\"integer\"}},\"required\":[\"family\",\"type\"],\"additionalProperties\":false},\"level\":{\"type\":\"string\",\"minLength\":1},\"point\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\",\"z\"],\"additionalProperties\":false},\"rotation_deg\":{\"type\":\"number\"},\"instance_params\":{\"type\":\"object\",\"additionalProperties\":{\"anyOf\":[{\"type\":\"object\",\"properties\":{\"value\":{\"type\":[\"number\",\"string\",\"integer\"]},\"unit\":{\"type\":\"string\",\"enum\":[\"mm\",\"deg\",\"number\",\"count\",\"kg/m\"]}},\"required\":[\"value\"],\"additionalProperties\":false},{\"type\":\"object\",\"properties\":{\"key\":{\"type\":\"string\",\"minLength\":1}},\"required\":[\"key\"],\"additionalProperties\":false}]},\"minProperties\":1}}", "type", "level", "point"),
        Define("revit_set_type_material", "model.set_type_material",
            "Assign an exact material (name, optionally id) to the structural material of an owned type.",
            "{\"type_id\":{\"type\":\"integer\"},\"parameter\":{\"type\":\"string\",\"enum\":[\"structural_material\"]},\"material\":{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\",\"minLength\":1},\"id\":{\"type\":\"integer\"}},\"required\":[\"name\"],\"additionalProperties\":false}}", "type_id", "parameter", "material"),
        Define("revit_set_type_params", "model.set_type_params",
            "Set parameters of a host-owned, unedited type.",
            "{\"type_id\":{\"type\":\"integer\"},\"params\":{\"type\":\"object\",\"additionalProperties\":{\"anyOf\":[{\"type\":\"object\",\"properties\":{\"value\":{\"type\":[\"number\",\"string\",\"integer\"]},\"unit\":{\"type\":\"string\",\"enum\":[\"mm\",\"deg\",\"number\",\"count\",\"kg/m\"]}},\"required\":[\"value\"],\"additionalProperties\":false},{\"type\":\"object\",\"properties\":{\"key\":{\"type\":\"string\",\"minLength\":1}},\"required\":[\"key\"],\"additionalProperties\":false}]},\"minProperties\":1}}", "type_id", "params"),
        Define("revit_set_instance_params", "model.set_instance_params",
            "Set parameters of a host-owned, unedited instance.",
            "{\"element_id\":{\"type\":\"integer\"},\"params\":{\"type\":\"object\",\"additionalProperties\":{\"anyOf\":[{\"type\":\"object\",\"properties\":{\"value\":{\"type\":[\"number\",\"string\",\"integer\"]},\"unit\":{\"type\":\"string\",\"enum\":[\"mm\",\"deg\",\"number\",\"count\",\"kg/m\"]}},\"required\":[\"value\"],\"additionalProperties\":false},{\"type\":\"object\",\"properties\":{\"key\":{\"type\":\"string\",\"minLength\":1}},\"required\":[\"key\"],\"additionalProperties\":false}]},\"minProperties\":1}}", "element_id", "params"),
        Define("revit_set_host_cover", "model.set_host_cover",
            "Set rebar cover types (top/bottom/other) of an owned host: existing exact name or create a named type.",
            "{\"host_id\":{\"type\":\"integer\"},\"top\":{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\",\"minLength\":1},\"create\":{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\",\"minLength\":1},\"distance_mm\":{\"type\":\"number\",\"exclusiveMinimum\":0}},\"required\":[\"name\",\"distance_mm\"],\"additionalProperties\":false}},\"required\":[],\"additionalProperties\":false},\"bottom\":{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\",\"minLength\":1},\"create\":{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\",\"minLength\":1},\"distance_mm\":{\"type\":\"number\",\"exclusiveMinimum\":0}},\"required\":[\"name\",\"distance_mm\"],\"additionalProperties\":false}},\"required\":[],\"additionalProperties\":false},\"other\":{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\",\"minLength\":1},\"create\":{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\",\"minLength\":1},\"distance_mm\":{\"type\":\"number\",\"exclusiveMinimum\":0}},\"required\":[\"name\",\"distance_mm\"],\"additionalProperties\":false}},\"required\":[],\"additionalProperties\":false}}", "host_id"),
        Define("revit_create_rebar_set", "model.create_rebar_set",
            "Create a straight native rebar set in an owned host. bar_type is mandatory and exact.",
            "{\"host_id\":{\"type\":\"integer\"},\"bar_type\":{\"type\":\"string\",\"minLength\":1},\"start\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\",\"z\"],\"additionalProperties\":false},\"end\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\",\"z\"],\"additionalProperties\":false},\"array_direction\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\",\"z\"],\"additionalProperties\":false},\"layout\":{\"type\":\"object\",\"properties\":{\"rule\":{\"type\":\"string\",\"enum\":[\"single\",\"fixed_number\",\"maximum_spacing\"]},\"count\":{\"type\":\"integer\",\"minimum\":1},\"spacing_mm\":{\"type\":\"number\",\"exclusiveMinimum\":0}},\"required\":[\"rule\"],\"additionalProperties\":false},\"instance_params\":{\"type\":\"object\",\"additionalProperties\":{\"anyOf\":[{\"type\":\"object\",\"properties\":{\"value\":{\"type\":[\"number\",\"string\",\"integer\"]},\"unit\":{\"type\":\"string\",\"enum\":[\"mm\",\"deg\",\"number\",\"count\",\"kg/m\"]}},\"required\":[\"value\"],\"additionalProperties\":false},{\"type\":\"object\",\"properties\":{\"key\":{\"type\":\"string\",\"minLength\":1}},\"required\":[\"key\"],\"additionalProperties\":false}]},\"minProperties\":1},\"expect_bar_material\":{\"type\":\"string\",\"minLength\":1},\"also_inside_ids\":{\"type\":\"array\",\"items\":{\"type\":\"integer\"},\"maxItems\":4}}", "host_id", "bar_type", "start", "end", "array_direction", "layout"),
        Define("revit_save_document", "doc.save",
            "Save the approved document (no save-as).",
            "{}"),
        Define("revit_set_project_info", "doc.set_project_info",
            "Set Project Information parameters (title-block fields such as Project Name / Project Number); scope must list this op.",
            "{\"params\":{\"type\":\"object\",\"additionalProperties\":{\"anyOf\":[{\"type\":\"object\",\"properties\":{\"value\":{\"type\":[\"number\",\"string\",\"integer\"]},\"unit\":{\"type\":\"string\",\"enum\":[\"mm\",\"deg\",\"number\",\"count\",\"kg/m\"]}},\"required\":[\"value\"],\"additionalProperties\":false},{\"type\":\"object\",\"properties\":{\"key\":{\"type\":\"string\",\"minLength\":1}},\"required\":[\"key\"],\"additionalProperties\":false}]},\"minProperties\":1}}", "params"),
        Define("revit_catalog_view_types", "catalog.view_types",
            "ViewFamilyType names (FloorPlan, StructuralPlan, Section, ...).",
            "{\"kind\":{\"type\":\"string\",\"minLength\":1}}"),
        Define("revit_catalog_annotation_types", "catalog.annotation_types",
            "Multi-reference annotation, spot elevation and linear dimension type names.",
            "{}"),
        Define("revit_catalog_schedules", "catalog.schedules",
            "Non-template schedules.",
            "{\"name_contains\":{\"type\":\"string\",\"minLength\":1}}"),
        Define("revit_read_schedule", "schedule.read",
            "Schedule filters and displayed body rows (for checks).",
            "{\"schedule_id\":{\"type\":\"integer\"}}", "schedule_id"),
        Define("revit_read_schedule_fields", "schedule.fields",
            "Schedule fields (hidden included): type, heading, parameter, calculated/percentage flags, and for visible calculated columns what TableView.GetCalculatedValueName/Text return per body cell. Read-only.",
            "{\"schedule_id\":{\"type\":\"integer\"},\"probe_rows\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":50}}", "schedule_id"),
        Define("revit_copy_schedule_from_document", "schedule.copy_from_document",
            "Copy one exact schedule (fields, formulas, filters, sorting, formatting) from a disposable copy under the stand fixtures into the active document with ElementTransformUtils.CopyElements; reports missing fields.",
            "{\"source_path\":{\"type\":\"string\",\"minLength\":1},\"schedule_name\":{\"type\":\"string\",\"minLength\":1},\"new_name\":{\"type\":\"string\",\"minLength\":1}}", "source_path", "schedule_name", "new_name"),
        Define("revit_catalog_dimension_styles", "catalog.dimension_styles",
            "Linear dimension types (text size, text background) and multi-rebar annotation types (dimension style, tag type).",
            "{}"),
        Define("revit_set_mra_text_background", "annot.set_mra_text_background",
            "Give an owned multi-rebar annotation an owned derived type whose dimension text background is opaque (axis lines interrupted at the number, GOST 2.307) or transparent; ADSK types are copied, never modified.",
            "{\"mra_id\":{\"type\":\"integer\"},\"background\":{\"type\":\"string\",\"enum\":[\"opaque\",\"transparent\"]}}", "mra_id"),
        Define("revit_catalog_floor_types", "catalog.floor_types",
            "Floor and foundation slab types with total thickness and layers.",
            "{}"),
        Define("revit_duplicate_floor_type", "model.duplicate_floor_type",
            "Owned copy of an exact floor / foundation slab type: its single structural layer gets the width that makes the requested total thickness, and an exact material. The source type is not modified.",
            "{\"source\":{\"type\":\"string\",\"minLength\":1},\"new_name\":{\"type\":\"string\",\"minLength\":1},\"thickness_mm\":{\"type\":\"number\"},\"material\":{\"type\":\"string\",\"minLength\":1},\"foundation_slab\":{\"type\":\"boolean\"}}", "source", "new_name", "thickness_mm"),
        Define("revit_place_structural_column", "model.place_structural_column",
            "Place an exact structural column type at a point (mm) between a base level (+offset) and a top level (+offset); postcondition on the resulting bottom/top elevations.",
            "{\"type\":{\"type\":\"object\",\"properties\":{\"family\":{\"type\":\"string\",\"minLength\":1},\"type\":{\"type\":\"string\",\"minLength\":1},\"type_id\":{\"type\":\"integer\"}},\"required\":[\"family\",\"type\"],\"additionalProperties\":false},\"base_level\":{\"type\":\"string\",\"minLength\":1},\"base_offset_mm\":{\"type\":\"number\"},\"top_level\":{\"type\":\"string\",\"minLength\":1},\"top_offset_mm\":{\"type\":\"number\"},\"point\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\"],\"additionalProperties\":false},\"instance_params\":{\"type\":\"object\",\"additionalProperties\":{\"anyOf\":[{\"type\":\"object\",\"properties\":{\"value\":{\"type\":[\"number\",\"string\",\"integer\"]},\"unit\":{\"type\":\"string\",\"enum\":[\"mm\",\"deg\",\"number\",\"count\",\"kg/m\"]}},\"required\":[\"value\"],\"additionalProperties\":false},{\"type\":\"object\",\"properties\":{\"key\":{\"type\":\"string\",\"minLength\":1}},\"required\":[\"key\"],\"additionalProperties\":false}]},\"minProperties\":1}}", "type", "base_level", "top_offset_mm", "point"),
        Define("revit_test_foreign_edit", "test.foreign_edit",
            "TEST BUILD AND SESSION ONLY (--toolset test, CADMCP_TEST_FOREIGN_EDIT=1, disposable fixture): move an owned tag head, dimension text or viewport without refreshing its ownership digest, as a manual edit would. Also the engineer's own edits in plain transactions: rebar layout / type / shape, a parameter value, a rebar or FreeForm set drawn by hand, copy, mirrored copy, linear array (no association) or delete of an element, a project parameter binding edit (no element_id), Undo / Redo posted to Revit (no element_id), a tag or bar dimension drawn by hand (annotate), a read of annotations (inspect_annotations, no element_id).",
            "{\"element_id\":{\"type\":\"integer\"},\"offset_mm\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\",\"z\"],\"additionalProperties\":false},\"copy_offset_mm\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\",\"z\"],\"additionalProperties\":false},\"delete\":{\"type\":\"boolean\"},\"mirror\":{\"type\":\"object\",\"properties\":{\"origin_mm\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\",\"z\"],\"additionalProperties\":false},\"normal\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\",\"z\"],\"additionalProperties\":false}},\"required\":[\"origin_mm\",\"normal\"],\"additionalProperties\":false},\"array\":{\"type\":\"object\",\"properties\":{\"count\":{\"type\":\"integer\",\"minimum\":2,\"maximum\":10},\"step_mm\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\",\"z\"],\"additionalProperties\":false}},\"required\":[\"count\",\"step_mm\"],\"additionalProperties\":false},\"post_command\":{\"type\":\"string\",\"enum\":[\"undo\",\"redo\"]},\"binding\":{\"type\":\"object\",\"properties\":{\"guid\":{\"type\":\"string\",\"minLength\":1},\"action\":{\"type\":\"string\",\"enum\":[\"remove\",\"add_category\",\"remove_category\"]},\"category\":{\"type\":\"string\",\"minLength\":1}},\"required\":[\"guid\",\"action\"],\"additionalProperties\":false},\"create_freeform\":{\"type\":\"object\",\"properties\":{\"bar_type\":{\"type\":\"string\",\"minLength\":1},\"bars\":{\"type\":\"array\",\"minItems\":1,\"maxItems\":20,\"items\":{\"type\":\"object\",\"properties\":{\"start\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\",\"z\"],\"additionalProperties\":false},\"end\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\",\"z\"],\"additionalProperties\":false}},\"required\":[\"start\",\"end\"],\"additionalProperties\":false}}},\"required\":[\"bar_type\",\"bars\"],\"additionalProperties\":false},\"rebar\":{\"type\":\"object\",\"properties\":{\"quantity\":{\"type\":\"integer\"},\"bar_type\":{\"type\":\"string\",\"minLength\":1},\"shape\":{\"type\":\"string\",\"minLength\":1},\"shape_param\":{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\",\"minLength\":1},\"mm\":{\"type\":\"number\"}},\"required\":[\"name\",\"mm\"],\"additionalProperties\":false},\"layout\":{\"type\":\"object\",\"properties\":{\"rule\":{\"type\":\"string\",\"enum\":[\"fixed_number\",\"maximum_spacing\",\"number_with_spacing\",\"single\"]},\"count\":{\"type\":\"integer\"},\"spacing_mm\":{\"type\":\"number\"},\"array_mm\":{\"type\":\"number\"}},\"required\":[\"rule\"],\"additionalProperties\":false},\"exclude_bar\":{\"type\":\"integer\"},\"include_bar\":{\"type\":\"integer\"},\"include_first\":{\"type\":\"boolean\"},\"include_last\":{\"type\":\"boolean\"}},\"required\":[],\"additionalProperties\":false},\"param\":{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\",\"minLength\":1},\"mm\":{\"type\":\"number\"},\"number\":{\"type\":\"number\"},\"text\":{\"type\":\"string\"}},\"required\":[\"name\"],\"additionalProperties\":false},\"create_rebar\":{\"type\":\"object\",\"properties\":{\"bar_type\":{\"type\":\"string\",\"minLength\":1},\"start\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\",\"z\"],\"additionalProperties\":false},\"end\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\",\"z\"],\"additionalProperties\":false},\"array_direction\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\",\"z\"],\"additionalProperties\":false},\"count\":{\"type\":\"integer\"},\"spacing_mm\":{\"type\":\"number\"}},\"required\":[\"bar_type\",\"start\",\"end\",\"array_direction\"],\"additionalProperties\":false},\"annotate\":{\"type\":\"object\",\"properties\":{\"kind\":{\"type\":\"string\",\"enum\":[\"tag\",\"dimension_bars\"]},\"view_id\":{\"type\":\"integer\"},\"subelement\":{\"type\":\"integer\"},\"tag_category\":{\"type\":\"string\",\"minLength\":1},\"tag_type\":{\"type\":\"object\",\"properties\":{\"family\":{\"type\":\"string\",\"minLength\":1},\"type\":{\"type\":\"string\",\"minLength\":1},\"type_id\":{\"type\":\"integer\"}},\"required\":[\"family\",\"type\"],\"additionalProperties\":false},\"head_right_mm\":{\"type\":\"number\"},\"head_up_mm\":{\"type\":\"number\"},\"mra_type\":{\"type\":\"string\",\"minLength\":1},\"offset_mm\":{\"type\":\"number\"},\"refs\":{\"type\":\"string\",\"enum\":[\"all\",\"first_last\",\"last_two\"]}},\"required\":[\"kind\",\"view_id\"],\"additionalProperties\":false},\"inspect_annotations\":{\"type\":\"array\",\"items\":{\"type\":\"integer\"},\"minItems\":1,\"maxItems\":200}}"),
        Define("revit_create_plan_view", "view.create_plan",
            "Plan view of an exact view type with scale and crop fitted to elements.",
            "{\"level\":{\"type\":\"string\",\"minLength\":1},\"view_type\":{\"type\":\"string\",\"minLength\":1},\"view_family\":{\"type\":\"string\",\"enum\":[\"FloorPlan\",\"StructuralPlan\"]},\"name\":{\"type\":\"string\",\"minLength\":1},\"scale\":{\"type\":\"integer\",\"minimum\":1},\"fit_element_ids\":{\"type\":\"array\",\"items\":{\"type\":\"integer\"},\"minItems\":1},\"padding_mm\":{\"type\":\"number\"}}", "level", "view_type", "name", "scale"),
        Define("revit_create_section_view", "view.create_section",
            "Local section. looking: +x|-x|+y|-y (vertical, cut through the region centre plus optional cut_offset_mm) or down (horizontal section at cut_z_mm). Region: fit_element_ids or crop_box_mm. Legacy cut_along x|y = looking -y|+x. Postcondition: actual cut plane and view direction as requested.",
            "{\"view_type\":{\"type\":\"string\",\"minLength\":1},\"name\":{\"type\":\"string\",\"minLength\":1},\"scale\":{\"type\":\"integer\",\"minimum\":1},\"cut_along\":{\"type\":\"string\",\"enum\":[\"x\",\"y\"]},\"looking\":{\"type\":\"string\",\"enum\":[\"+x\",\"-x\",\"+y\",\"-y\",\"down\"]},\"cut_offset_mm\":{\"type\":\"number\"},\"cut_z_mm\":{\"type\":\"number\"},\"crop_box_mm\":{\"type\":\"object\",\"properties\":{\"min\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\",\"z\"],\"additionalProperties\":false},\"max\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\",\"z\"],\"additionalProperties\":false}},\"required\":[\"min\",\"max\"],\"additionalProperties\":false},\"fit_element_ids\":{\"type\":\"array\",\"items\":{\"type\":\"integer\"},\"minItems\":1},\"padding_mm\":{\"type\":\"number\"}}", "view_type", "name", "scale"),
        Define("revit_set_rebar_unobscured", "view.set_rebar_unobscured",
            "Show owned rebar unobscured in an owned view.",
            "{\"view_id\":{\"type\":\"integer\"},\"rebar_ids\":{\"type\":\"array\",\"items\":{\"type\":\"integer\"},\"minItems\":1}}", "view_id", "rebar_ids"),
        Define("revit_hide_elements_in_view", "view.hide_elements",
            "Hide owned elements in an owned view.",
            "{\"view_id\":{\"type\":\"integer\"},\"element_ids\":{\"type\":\"array\",\"items\":{\"type\":\"integer\"},\"minItems\":1}}", "view_id", "element_ids"),
        Define("revit_dimension_faces", "annot.dimension_faces",
            "Associative dimension between real planar faces of an element along an axis in the view plane.",
            "{\"view_id\":{\"type\":\"integer\"},\"element_id\":{\"type\":\"integer\"},\"axis\":{\"type\":\"string\",\"enum\":[\"x\",\"y\",\"z\"]},\"faces\":{\"type\":\"string\",\"enum\":[\"extreme\",\"all\",\"inner\"]},\"offset_mm\":{\"type\":\"number\"},\"dimension_type\":{\"type\":\"string\",\"minLength\":1},\"side\":{\"type\":\"string\",\"enum\":[\"near\",\"far\"]},\"grid_ids\":{\"type\":\"array\",\"items\":{\"type\":\"integer\"},\"maxItems\":4},\"with_element_ids\":{\"type\":\"array\",\"items\":{\"type\":\"integer\"},\"maxItems\":4}}", "view_id", "element_id", "axis"),
        Define("revit_spot_elevation", "annot.spot_elevation",
            "Native spot elevation on the top or bottom face of an element.",
            "{\"view_id\":{\"type\":\"integer\"},\"element_id\":{\"type\":\"integer\"},\"face\":{\"type\":\"string\",\"enum\":[\"top\",\"bottom\",\"top_at_z\"]},\"z_mm\":{\"type\":\"number\"},\"spot_type\":{\"type\":\"string\",\"minLength\":1},\"leader_offset_mm\":{\"type\":\"number\"},\"leader\":{\"type\":\"boolean\"},\"column\":{\"type\":\"object\",\"properties\":{\"side\":{\"type\":\"string\",\"enum\":[\"left\",\"right\"]},\"offset_mm\":{\"type\":\"number\"},\"shoulder_mm\":{\"type\":\"number\"}},\"required\":[],\"additionalProperties\":false},\"along\":{\"type\":\"string\",\"enum\":[\"centre\",\"start\",\"end\"]},\"inset_mm\":{\"type\":\"number\"}}", "view_id", "element_id", "face", "spot_type"),
        Define("revit_tag_element", "annot.tag",
            "Native tag of an exact tag family type.",
            "{\"view_id\":{\"type\":\"integer\"},\"element_id\":{\"type\":\"integer\"},\"tag_category\":{\"type\":\"string\",\"enum\":[\"structural_foundations\",\"structural_columns\",\"structural_framing\",\"structural_connections\",\"generic_models\",\"title_blocks\",\"rebar_tags\",\"structural_foundation_tags\",\"spot_elevation_symbols\",\"generic_annotations\",\"structural_framing_tags\",\"structural_column_tags\",\"multi_category_tags\"]},\"tag_type\":{\"type\":\"object\",\"properties\":{\"family\":{\"type\":\"string\",\"minLength\":1},\"type\":{\"type\":\"string\",\"minLength\":1},\"type_id\":{\"type\":\"integer\"}},\"required\":[\"family\",\"type\"],\"additionalProperties\":false},\"leader\":{\"type\":\"boolean\"},\"head_offset_mm\":{\"type\":\"object\",\"properties\":{\"right\":{\"type\":\"number\"},\"up\":{\"type\":\"number\"}},\"required\":[],\"additionalProperties\":false}}", "view_id", "element_id", "tag_category", "tag_type"),
        Define("revit_multi_rebar_annotation", "annot.multi_rebar",
            "Native multi-reference annotation of a rebar set.",
            "{\"view_id\":{\"type\":\"integer\"},\"rebar_id\":{\"type\":\"integer\"},\"mra_type\":{\"type\":\"string\",\"minLength\":1},\"dimension_axis\":{\"type\":\"string\",\"enum\":[\"x\",\"y\",\"z\"]},\"offset_mm\":{\"type\":\"number\"}}", "view_id", "rebar_id", "mra_type", "dimension_axis"),
        Define("revit_create_sheet", "sheet.create",
            "Sheet with an exact title block family type.",
            "{\"number\":{\"type\":\"string\",\"minLength\":1},\"name\":{\"type\":\"string\",\"minLength\":1},\"title_block\":{\"type\":\"object\",\"properties\":{\"family\":{\"type\":\"string\",\"minLength\":1},\"type\":{\"type\":\"string\",\"minLength\":1},\"type_id\":{\"type\":\"integer\"}},\"required\":[\"family\",\"type\"],\"additionalProperties\":false},\"title_block_params\":{\"type\":\"object\",\"additionalProperties\":{\"anyOf\":[{\"type\":\"object\",\"properties\":{\"value\":{\"type\":[\"number\",\"string\",\"integer\"]},\"unit\":{\"type\":\"string\",\"enum\":[\"mm\",\"deg\",\"number\",\"count\",\"kg/m\"]}},\"required\":[\"value\"],\"additionalProperties\":false},{\"type\":\"object\",\"properties\":{\"key\":{\"type\":\"string\",\"minLength\":1}},\"required\":[\"key\"],\"additionalProperties\":false}]},\"minProperties\":1}}", "number", "name", "title_block"),
        Define("revit_place_view_on_sheet", "sheet.place_view",
            "Place a viewport; center is measured from the actual title-block lower-left corner. Refuses placement outside the frame or over another viewport/schedule. Optional detail_number (shown in section heads).",
            "{\"sheet_id\":{\"type\":\"integer\"},\"view_id\":{\"type\":\"integer\"},\"center_from_frame_ll_mm\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\"],\"additionalProperties\":false},\"detail_number\":{\"type\":\"string\",\"minLength\":1},\"viewport_type\":{\"type\":\"string\",\"minLength\":1},\"title_line_mm\":{\"type\":\"number\"},\"title_position\":{\"type\":\"string\",\"enum\":[\"above\",\"below\",\"default\"]},\"title_gap_mm\":{\"type\":\"number\"},\"candidates_from_frame_ll_mm\":{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\"],\"additionalProperties\":false},\"minItems\":1,\"maxItems\":12},\"keep_out_from_frame_ll_mm\":{\"type\":\"array\",\"maxItems\":8,\"items\":{\"type\":\"array\",\"items\":{\"type\":\"number\"},\"minItems\":4,\"maxItems\":4},\"description\":\"reserved areas [x0, y0, x1, y1] mm from the frame lower-left (e.g. the stamp)\"},\"auto\":{\"type\":\"object\",\"properties\":{\"prefer\":{\"type\":\"string\",\"enum\":[\"top-left\",\"top-right\",\"bottom-left\",\"bottom-right\",\"top-left-columns\",\"top-right-columns\",\"bottom-left-columns\",\"bottom-right-columns\"]},\"step_mm\":{\"type\":\"number\"},\"gap_mm\":{\"type\":\"number\"}},\"required\":[],\"additionalProperties\":false}}", "sheet_id", "view_id"),
        Define("revit_sheet_viewports", "sheet.viewports",
            "Viewports on a sheet: view, scale, box, title box and their union in mm from the title-block lower-left. Read-only.",
            "{\"sheet_id\":{\"type\":\"integer\"}}", "sheet_id"),
        Define("revit_place_views_on_sheet", "sheet.place_views",
            "Place several owned views on one sheet together: each is measured with its exact viewport type and title, an exact layout solver keeps the given reading order where the sheet allows (otherwise the order with the fewest inversions, reported), and the host re-checks frame, schedules, reserved areas and the views against each other. Nothing is placed if they do not fit together. Independent of sheet format and scale.",
            "{\"sheet_id\":{\"type\":\"integer\"},\"views\":{\"type\":\"array\",\"minItems\":1,\"maxItems\":12,\"items\":{\"type\":\"object\",\"properties\":{\"view_id\":{\"type\":\"integer\"},\"key\":{\"type\":\"string\",\"minLength\":1},\"detail_number\":{\"type\":\"string\",\"minLength\":1},\"viewport_type\":{\"type\":\"string\",\"minLength\":1},\"title_line_mm\":{\"type\":\"number\"},\"title_position\":{\"type\":\"string\",\"enum\":[\"above\",\"below\",\"default\"]},\"title_gap_mm\":{\"type\":\"number\"}},\"required\":[\"view_id\"],\"additionalProperties\":false}},\"keep_out_from_frame_ll_mm\":{\"type\":\"array\",\"maxItems\":8,\"items\":{\"type\":\"array\",\"items\":{\"type\":\"number\"},\"minItems\":4,\"maxItems\":4},\"description\":\"reserved areas [x0, y0, x1, y1] mm from the frame lower-left (e.g. the stamp)\"},\"gap_mm\":{\"type\":\"number\"},\"prefer\":{\"type\":\"string\",\"enum\":[\"top-left\",\"top-right\",\"bottom-left\",\"bottom-right\",\"top-left-columns\",\"top-right-columns\",\"bottom-left-columns\",\"bottom-right-columns\"]}}", "sheet_id", "views"),
        Define("revit_place_schedule_on_sheet", "sheet.place_schedule",
            "Place a schedule: top-left from the actual title-block lower-left, a free position found by `auto`, or stacked below/above another schedule instance (left edges aligned). Refuses placement outside the frame or over other elements.",
            "{\"sheet_id\":{\"type\":\"integer\"},\"schedule_id\":{\"type\":\"integer\"},\"top_left_from_frame_ll_mm\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\"],\"additionalProperties\":false},\"candidates_from_frame_ll_mm\":{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\"],\"additionalProperties\":false},\"minItems\":1,\"maxItems\":12},\"keep_out_from_frame_ll_mm\":{\"type\":\"array\",\"maxItems\":8,\"items\":{\"type\":\"array\",\"items\":{\"type\":\"number\"},\"minItems\":4,\"maxItems\":4},\"description\":\"reserved areas [x0, y0, x1, y1] mm from the frame lower-left (e.g. the stamp)\"},\"auto\":{\"type\":\"object\",\"properties\":{\"prefer\":{\"type\":\"string\",\"enum\":[\"top-left\",\"top-right\",\"bottom-left\",\"bottom-right\",\"top-left-columns\",\"top-right-columns\",\"bottom-left-columns\",\"bottom-right-columns\"]},\"step_mm\":{\"type\":\"number\"},\"gap_mm\":{\"type\":\"number\"}},\"required\":[],\"additionalProperties\":false},\"below_instance_id\":{\"type\":\"integer\"},\"above_instance_id\":{\"type\":\"integer\"},\"gap_mm\":{\"type\":\"number\"}}", "sheet_id", "schedule_id"),
        Define("revit_duplicate_schedule", "schedule.duplicate",
            "Duplicate an exact template schedule (formulas, grouping, sorting kept) and set values of existing filters only.",
            "{\"source\":{\"type\":\"string\",\"minLength\":1},\"new_name\":{\"type\":\"string\",\"minLength\":1},\"filter_values\":{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{\"field\":{\"type\":\"string\",\"minLength\":1},\"value\":{\"type\":\"string\",\"minLength\":1}},\"required\":[\"field\",\"value\"],\"additionalProperties\":false}}}", "source", "new_name"),
        Define("revit_export_pdf", "export.pdf",
            "Export sheets to <document folder>/../pdf as one PDF (no overwrite).",
            "{\"sheet_ids\":{\"type\":\"array\",\"items\":{\"type\":\"integer\"},\"minItems\":1},\"file_name\":{\"type\":\"string\",\"minLength\":1},\"color\":{\"type\":\"string\",\"enum\":[\"black_lines\",\"grayscale\",\"color\"]}}", "sheet_ids", "file_name"),
        Define("revit_set_view_range", "view.set_view_range",
            "Plan view range offsets (mm) from the view level; top >= cut >= bottom >= depth.",
            "{\"view_id\":{\"type\":\"integer\"},\"top_mm\":{\"type\":\"number\"},\"cut_mm\":{\"type\":\"number\"},\"bottom_mm\":{\"type\":\"number\"},\"depth_mm\":{\"type\":\"number\"}}", "view_id", "top_mm", "cut_mm", "bottom_mm", "depth_mm"),
        Define("revit_set_view_graphics", "view.set_graphics",
            "Per-category view graphics: line weight pens, colour, halftone, cut/surface pattern visibility, category detail level; and the view detail level. Paper widths are verified from the PDF, not assumed.",
            "{\"view_id\":{\"type\":\"integer\"},\"detail_level\":{\"type\":\"string\",\"enum\":[\"coarse\",\"medium\",\"fine\",\"by_view\"]},\"unlink_template\":{\"type\":\"boolean\"},\"categories\":{\"type\":\"array\",\"maxItems\":12,\"items\":{\"type\":\"object\",\"properties\":{\"category\":{\"type\":\"string\",\"enum\":[\"structural_foundations\",\"rebar\",\"grids\",\"levels\",\"dimensions\",\"spot_elevations\",\"rebar_tags\",\"structural_foundation_tags\",\"sections\",\"structural_connections\",\"generic_models\"]},\"projection_line_weight\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":16},\"cut_line_weight\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":16},\"color\":{\"type\":\"array\",\"items\":{\"type\":\"integer\",\"minimum\":0,\"maximum\":255},\"minItems\":3,\"maxItems\":3},\"halftone\":{\"type\":\"boolean\"},\"cut_pattern_visible\":{\"type\":\"boolean\"},\"surface_pattern_visible\":{\"type\":\"boolean\"},\"include_subcategories\":{\"type\":\"boolean\"},\"detail_level\":{\"type\":\"string\",\"enum\":[\"coarse\",\"medium\",\"fine\",\"by_view\"]}},\"required\":[\"category\"],\"additionalProperties\":false}}}", "view_id"),
        Define("revit_dimension_rebar_extents", "annot.dimension_rebar_extents",
            "Associative chain host face | first bar | last bar | host face along an owned multi-rebar annotation (e.g. 50 | 2600 | 50).",
            "{\"view_id\":{\"type\":\"integer\"},\"mra_id\":{\"type\":\"integer\"},\"element_id\":{\"type\":\"integer\"},\"offset_mm\":{\"type\":\"number\"}}", "view_id", "mra_id", "element_id"),
        Define("revit_hide_empty_schedule_columns", "schedule.hide_empty_columns",
            "Hide owned-schedule columns (fields with the given name prefixes) that are empty or zero in all rows of key_field = key_value. Hidden fields are recorded in the schedule's column ledger; mode 'sync' shows again only ledger fields (hidden earlier by the host), never template-hidden ones; without a ledger nothing is shown (status HISTORY_UNKNOWN); hidden prefixed fields that would carry values are reported (hidden_non_empty_not_host).",
            "{\"schedule_id\":{\"type\":\"integer\"},\"key_field\":{\"type\":\"string\",\"minLength\":1},\"key_value\":{\"type\":\"string\",\"minLength\":1},\"field_prefixes\":{\"type\":\"array\",\"items\":{\"type\":\"string\",\"minLength\":1},\"minItems\":1,\"maxItems\":16},\"mode\":{\"type\":\"string\",\"enum\":[\"hide_only\",\"sync\"]}}", "schedule_id", "key_field", "key_value", "field_prefixes"),
        Define("revit_set_grid_bubbles", "view.set_grid_bubbles",
            "Grid head visibility at the start/end of an owned grid in an owned view.",
            "{\"view_id\":{\"type\":\"integer\"},\"grid_id\":{\"type\":\"integer\"},\"start_visible\":{\"type\":\"boolean\"},\"end_visible\":{\"type\":\"boolean\"}}", "view_id", "grid_id"),
        Define("revit_hide_view_markers", "view.hide_view_markers",
            "Hide the marks (section head/line, horizontal-section boundary, callout) of owned views in another owned view; only marks visible there are hidden; nothing is deleted.",
            "{\"view_id\":{\"type\":\"integer\"},\"marker_of_view_ids\":{\"type\":\"array\",\"items\":{\"type\":\"integer\"},\"minItems\":1,\"maxItems\":8}}", "view_id", "marker_of_view_ids"),
        Define("revit_set_grid_extent", "view.set_grid_extent",
            "View-specific 2D extent of an owned grid in an owned plan: an end with a visible head goes clear_mm (paper) beyond every dimension of the view; an end without a head stops overhang_mm (paper) beyond the contour elements.",
            "{\"view_id\":{\"type\":\"integer\"},\"grid_id\":{\"type\":\"integer\"},\"contour_element_ids\":{\"type\":\"array\",\"items\":{\"type\":\"integer\"},\"maxItems\":8},\"contour\":{\"type\":\"string\",\"enum\":[\"elements\",\"crop\"]},\"contour_box_mm\":{\"type\":\"object\",\"properties\":{\"min\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\",\"z\"],\"additionalProperties\":false},\"max\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\",\"z\"],\"additionalProperties\":false}},\"required\":[\"min\",\"max\"],\"additionalProperties\":false},\"clear_mm\":{\"type\":\"number\"},\"overhang_mm\":{\"type\":\"number\"}}", "view_id", "grid_id"),
        Define("revit_element_curves", "view.element_curves",
            "Curves an element actually shows in a view, grouped by graphics style (subcategory); identifies extra graphics.",
            "{\"view_id\":{\"type\":\"integer\"},\"element_id\":{\"type\":\"integer\"}}", "view_id", "element_id"),
        Define("revit_catalog_viewport_types", "catalog.viewport_types",
            "Viewport (view title) types of the document.",
            "{}"),
        Define("revit_set_category_visibility", "view.set_category_visibility",
            "Hide or show a category or an exact subcategory (e.g. a family subcategory) in an owned view without a template.",
            "{\"view_id\":{\"type\":\"integer\"},\"items\":{\"type\":\"array\",\"minItems\":1,\"maxItems\":12,\"items\":{\"type\":\"object\",\"properties\":{\"category\":{\"type\":\"string\",\"enum\":[\"structural_foundations\",\"rebar\",\"grids\",\"levels\",\"dimensions\",\"spot_elevations\",\"rebar_tags\",\"structural_foundation_tags\",\"sections\",\"structural_connections\",\"generic_models\"]},\"subcategory\":{\"type\":\"string\",\"minLength\":1},\"hidden\":{\"type\":\"boolean\"}},\"required\":[\"category\"],\"additionalProperties\":false}}}", "view_id", "items"),
        Define("revit_adjust_dimension_text", "annot.adjust_dimension_text",
            "Keep values of owned dimensions (and owned multi-rebar annotation dimensions) off grid lines and move values of too-short segments outside; gap in paper mm.",
            "{\"view_id\":{\"type\":\"integer\"},\"gap_mm\":{\"type\":\"number\"}}", "view_id"),
        Define("revit_place_tag_clear", "annot.place_tag_clear",
            "Move an owned tag head to the first candidate (paper mm from the tagged element centre) clear of other annotations.",
            "{\"view_id\":{\"type\":\"integer\"},\"tag_id\":{\"type\":\"integer\"},\"candidates_mm\":{\"type\":\"array\",\"minItems\":1,\"maxItems\":48,\"items\":{\"type\":\"object\",\"properties\":{\"right\":{\"type\":\"number\"},\"up\":{\"type\":\"number\"}},\"required\":[],\"additionalProperties\":false}},\"gap_mm\":{\"type\":\"number\"},\"section_head_mm\":{\"type\":\"number\"}}", "view_id", "tag_id", "candidates_mm"),
        Define("revit_ownership_report", "doc.ownership_report",
            "Host-stamped elements with role, creating request, stamp (verified = created by the host; copied = stamp copied with an element, not ownership; legacy = stamp from before S2, protected) and digest_matches (false = edited outside the host or not verified).",
            "{}"),
        Define("revit_create_floor", "model.create_floor",
            "Floor / foundation slab of an exact floor type on a level from a closed boundary (mm).",
            "{\"floor_type\":{\"type\":\"string\",\"minLength\":1},\"level\":{\"type\":\"string\",\"minLength\":1},\"boundary_mm\":{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\"],\"additionalProperties\":false},\"minItems\":3,\"maxItems\":64},\"structural\":{\"type\":\"boolean\"},\"mark\":{\"type\":\"string\",\"minLength\":1}}", "floor_type", "level", "boundary_mm"),
        Define("revit_set_schedule_sort_level", "schedule.set_sort_level",
            "Insert a sort level (insert_at_level) or replace an existing level in place (replace_field; the API allows at most 4 levels) in an owned schedule copy; refused unless the body rows stay identical except order.",
            "{\"schedule_id\":{\"type\":\"integer\"},\"field_name\":{\"type\":\"string\",\"minLength\":1},\"insert_at_level\":{\"type\":\"integer\",\"minimum\":0},\"replace_field\":{\"type\":\"string\",\"minLength\":1},\"ascending\":{\"type\":\"boolean\"}}", "schedule_id", "field_name"),
        Define("revit_probe_schedule_formula_api", "schedule.probe_formula_api",
            "TEST BUILD ONLY (--toolset test, research probe, fixture): KR-01 probe on an owned schedule copy: AddField(Formula/Percentage/CustomField), body calculated-value setter, CustomFieldService servers (FormulaManager not called: it crashed Revit 27.4). Always rolled back: nothing persists.",
            "{\"schedule_id\":{\"type\":\"integer\"},\"expression\":{\"type\":\"string\",\"minLength\":1}}", "schedule_id"),
        Define("revit_adopt_schedule_column_ledger", "schedule.adopt_column_ledger",
            "Migration for an owned schedule copy compacted before the column ledger existed: compare with its template source (field id|name|parameter); host-hidden fields enter the ledger; restore_source_hidden re-hides service fields an earlier sync showed (fields outside field_prefixes only).",
            "{\"schedule_id\":{\"type\":\"integer\"},\"source\":{\"type\":\"string\",\"minLength\":1},\"field_prefixes\":{\"type\":\"array\",\"items\":{\"type\":\"string\",\"minLength\":1},\"maxItems\":16},\"restore_source_hidden\":{\"type\":\"boolean\"}}", "schedule_id", "source"),
        Define("revit_set_schedule_fields_hidden", "schedule.set_fields_hidden",
            "Hide exact fields of an owned schedule copy (printing only; field and parameter stay); show only fields the host hid.",
            "{\"schedule_id\":{\"type\":\"integer\"},\"hide\":{\"type\":\"array\",\"items\":{\"type\":\"string\",\"minLength\":1},\"maxItems\":16},\"show\":{\"type\":\"array\",\"items\":{\"type\":\"string\",\"minLength\":1},\"maxItems\":16}}", "schedule_id"),
        Define("revit_ungroup_schedule_header_cells", "schedule.ungroup_header_cells",
            "Ungroup header cells whose text equals one of the given strings in an owned schedule copy (template hints above the columns); refused when any other text would disappear.",
            "{\"schedule_id\":{\"type\":\"integer\"},\"texts\":{\"type\":\"array\",\"items\":{\"type\":\"string\",\"minLength\":1},\"minItems\":1,\"maxItems\":8}}", "schedule_id", "texts"),
        Define("revit_catalog_rebar_shapes", "catalog.rebar_shapes",
            "Rebar shapes (style, stirrup attachment) and hook types (angle, style).",
            "{}"),
        Define("revit_place_beam", "model.place_beam",
            "Place an exact structural framing (beam) type along start..end (mm) at a level (+z_offset_mm).",
            "{\"type\":{\"type\":\"object\",\"properties\":{\"family\":{\"type\":\"string\",\"minLength\":1},\"type\":{\"type\":\"string\",\"minLength\":1},\"type_id\":{\"type\":\"integer\"}},\"required\":[\"family\",\"type\"],\"additionalProperties\":false},\"level\":{\"type\":\"string\",\"minLength\":1},\"start\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\"],\"additionalProperties\":false},\"end\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\"],\"additionalProperties\":false},\"z_offset_mm\":{\"type\":\"number\"},\"instance_params\":{\"type\":\"object\",\"additionalProperties\":{\"anyOf\":[{\"type\":\"object\",\"properties\":{\"value\":{\"type\":[\"number\",\"string\",\"integer\"]},\"unit\":{\"type\":\"string\",\"enum\":[\"mm\",\"deg\",\"number\",\"count\",\"kg/m\"]}},\"required\":[\"value\"],\"additionalProperties\":false},{\"type\":\"object\",\"properties\":{\"key\":{\"type\":\"string\",\"minLength\":1}},\"required\":[\"key\"],\"additionalProperties\":false}]},\"minProperties\":1}}", "type", "level", "start", "end"),
        Define("revit_create_stirrup_set", "model.create_stirrup_set",
            "Closed stirrup set from centreline corners (mm) normal to array_direction, using only the document's existing rebar shapes (no new shape); exact hook type names; bars must lie inside the owned host.",
            "{\"host_id\":{\"type\":\"integer\"},\"bar_type\":{\"type\":\"string\",\"minLength\":1},\"corners\":{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\",\"z\"],\"additionalProperties\":false},\"minItems\":3,\"maxItems\":8},\"array_direction\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"},\"z\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\",\"z\"],\"additionalProperties\":false},\"hook_start\":{\"type\":\"string\",\"minLength\":1},\"hook_end\":{\"type\":\"string\",\"minLength\":1},\"hook_orientation_start\":{\"type\":\"string\",\"enum\":[\"left\",\"right\"]},\"hook_orientation_end\":{\"type\":\"string\",\"enum\":[\"left\",\"right\"]},\"layout\":{\"type\":\"object\",\"properties\":{\"count\":{\"type\":\"integer\",\"minimum\":2},\"spacing_mm\":{\"type\":\"number\",\"exclusiveMinimum\":0}},\"required\":[\"count\",\"spacing_mm\"],\"additionalProperties\":false},\"instance_params\":{\"type\":\"object\",\"additionalProperties\":{\"anyOf\":[{\"type\":\"object\",\"properties\":{\"value\":{\"type\":[\"number\",\"string\",\"integer\"]},\"unit\":{\"type\":\"string\",\"enum\":[\"mm\",\"deg\",\"number\",\"count\",\"kg/m\"]}},\"required\":[\"value\"],\"additionalProperties\":false},{\"type\":\"object\",\"properties\":{\"key\":{\"type\":\"string\",\"minLength\":1}},\"required\":[\"key\"],\"additionalProperties\":false}]},\"minProperties\":1}}", "host_id", "bar_type", "corners", "array_direction", "layout"),
        Define("revit_create_drafting_view", "view.create_drafting",
            "Owned drafting view of an exact drafting view type and scale.",
            "{\"view_type\":{\"type\":\"string\",\"minLength\":1},\"name\":{\"type\":\"string\",\"minLength\":1},\"scale\":{\"type\":\"integer\",\"minimum\":1}}", "view_type", "name"),
        Define("revit_place_detail_item", "annot.place_detail_item",
            "Place an exact family type (detail item, generic annotation) in an owned view at a point (mm); curve-based detail families along +x with length_mm (default 2000).",
            "{\"view_id\":{\"type\":\"integer\"},\"family\":{\"type\":\"string\",\"minLength\":1},\"type\":{\"type\":\"string\",\"minLength\":1},\"point\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\"],\"additionalProperties\":false},\"length_mm\":{\"type\":\"number\"},\"instance_params\":{\"type\":\"object\",\"additionalProperties\":{\"anyOf\":[{\"type\":\"object\",\"properties\":{\"value\":{\"type\":[\"number\",\"string\",\"integer\"]},\"unit\":{\"type\":\"string\",\"enum\":[\"mm\",\"deg\",\"number\",\"count\",\"kg/m\"]}},\"required\":[\"value\"],\"additionalProperties\":false},{\"type\":\"object\",\"properties\":{\"key\":{\"type\":\"string\",\"minLength\":1}},\"required\":[\"key\"],\"additionalProperties\":false}]},\"minProperties\":1}}", "view_id", "family", "type", "point"),
        Define("revit_text_note", "annot.text_note",
            "Text note of an exact text type at a point (mm) in an owned view.",
            "{\"view_id\":{\"type\":\"integer\"},\"text\":{\"type\":\"string\",\"minLength\":1},\"text_type\":{\"type\":\"string\",\"minLength\":1},\"point\":{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"}},\"required\":[\"x\",\"y\"],\"additionalProperties\":false}}", "view_id", "text", "text_type", "point"),
        Define("revit_bind_tag_parameters", "model.bind_tag_parameters",
            "Bind shared parameters read by rebar tag labels BY GUID to Structural Rebar and keep them equal to native values (an entry whose used_by tag families are all absent is skipped). An existing binding of the GUID gets Structural Rebar added (kind and group kept; never a second binding); a GUID absent from the document is skipped; a name used by another parameter is refused; data type must fit the source. Sources: bar_diameter (bar type; may be bound as type = associative to the type), bar_length, bar_quantity, bar_spacing, shape_param (source_guid). Values are written in one transaction (types: all bar types; rebar: owned or all); the host updater keeps them current afterwards.",
            "{\"params\":{\"type\":\"array\",\"minItems\":1,\"maxItems\":64,\"items\":{\"type\":\"object\",\"properties\":{\"guid\":{\"type\":\"string\",\"minLength\":1},\"name\":{\"type\":\"string\",\"minLength\":1},\"binding\":{\"type\":\"string\",\"enum\":[\"type\",\"instance\"]},\"source\":{\"type\":\"string\",\"enum\":[\"bar_diameter\",\"bar_length\",\"bar_quantity\",\"bar_spacing\",\"bar_spacing_where_native_empty\",\"shape_param\"]},\"source_guid\":{\"type\":\"string\",\"minLength\":1},\"used_by\":{\"type\":\"array\",\"items\":{\"type\":\"string\",\"minLength\":1}},\"note\":{\"type\":\"string\"}},\"required\":[\"guid\",\"name\",\"binding\",\"source\"],\"additionalProperties\":false}},\"rebar_scope\":{\"type\":\"string\",\"enum\":[\"owned\",\"all\"]},\"profile\":{\"type\":\"string\",\"minLength\":1},\"dry_run\":{\"type\":\"boolean\"},\"retire_missing\":{\"type\":\"boolean\"}}", "params"),
        Define("revit_sync_tag_parameters", "model.sync_tag_parameters",
            "Recompute every derived tag parameter of the document from native rebar / bar type values (after edits made without the host). A value is overwritten only when it is still the value the host wrote last, or empty with no host record; a value that differs from the host's last write is a manual edit (an emptied value too: a manual clear) and a non-empty value with no host record is of unknown provenance - both are kept and reported, like recorded manual overrides, unless reset_overrides (explicit engineer decision). Clears values without a native counterpart (re-binding a host-created binding when ClearValue is impossible, refused while values that must be kept exist); reports failed writes, impossible clears, missing and read-only parameters and ends with a control comparison.",
            "{\"reset_overrides\":{\"type\":\"boolean\"}}"),
        Define("revit_tag_parameter_status", "params.tag_status",
            "Read-only: derived tag parameters whose stored value differs from the native one (stale, manual edits, unknown provenance, missing / read-only parameters), bindings to Structural Rebar, the stored map, the updater state and the host gate (never a release permission by itself).",
            "{}"),
        Define("revit_test_tag_param_updater", "test.tag_param_updater",
            "TEST BUILD AND SESSION ONLY (--toolset test, CADMCP_TEST_FOREIGN_EDIT=1, disposable fixture): suspend or resume the tag parameter updater of this document; fail_next makes its next N executions throw (the error must be counted and block the host gate).",
            "{\"enabled\":{\"type\":\"boolean\"},\"fail_next\":{\"type\":\"integer\",\"minimum\":0,\"maximum\":10}}"),
        Define("revit_extend_rebar_assortment", "model.extend_rebar_assortment",
            "EXPERIMENTAL (unverified WIP, --toolset experimental, host built with CadMcpExperimental): universal rebar assortment extension: derive bar types of target_class for many diameters from same-profile source types in ONE atomic transaction. Checks: source class code and diameters, no duplicate class code + diameter under another name, then material, class code, diameters, linear mass (ГОСТ value per item, verify inherited or set), classification parameters, unchanged source type and material. Existing names are verified, never modified. dry_run runs everything and rolls back. Build the request with cadmcp.plans.rebar_assortment.",
            "{\"target_class\":{\"type\":\"string\",\"minLength\":1},\"class_code\":{\"type\":\"object\",\"properties\":{\"param\":{\"type\":\"string\",\"minLength\":1},\"value\":{\"type\":\"number\"}},\"required\":[\"param\",\"value\"],\"additionalProperties\":false},\"material\":{\"type\":\"string\",\"minLength\":1},\"linear_mass\":{\"type\":\"object\",\"properties\":{\"param\":{\"type\":\"string\",\"minLength\":1},\"mode\":{\"type\":\"string\",\"enum\":[\"verify\",\"set\"]},\"tolerance_kg_m\":{\"type\":\"number\"}},\"required\":[\"param\"],\"additionalProperties\":false},\"items\":{\"type\":\"array\",\"minItems\":1,\"maxItems\":64,\"items\":{\"type\":\"object\",\"properties\":{\"diameter_mm\":{\"type\":\"number\"},\"source\":{\"type\":\"string\",\"minLength\":1},\"source_class_code\":{\"type\":\"number\"},\"new_name\":{\"type\":\"string\",\"minLength\":1},\"kg_per_m\":{\"type\":\"number\"},\"type_params\":{\"type\":\"object\",\"additionalProperties\":{\"anyOf\":[{\"type\":\"object\",\"properties\":{\"value\":{\"type\":[\"number\",\"string\",\"integer\"]},\"unit\":{\"type\":\"string\",\"enum\":[\"mm\",\"deg\",\"number\",\"count\",\"kg/m\"]}},\"required\":[\"value\"],\"additionalProperties\":false},{\"type\":\"object\",\"properties\":{\"key\":{\"type\":\"string\",\"minLength\":1}},\"required\":[\"key\"],\"additionalProperties\":false}]},\"minProperties\":1}},\"required\":[\"diameter_mm\",\"source\",\"new_name\",\"kg_per_m\"],\"additionalProperties\":false}},\"on_existing\":{\"type\":\"string\",\"enum\":[\"verify\",\"error\"]},\"dry_run\":{\"type\":\"boolean\"}}", "target_class", "class_code", "material", "linear_mass", "items"),
        Define("revit_set_decimal_symbol", "doc.set_decimal_symbol",
            "Project decimal symbol (document-wide); scope must list this op.",
            "{\"symbol\":{\"type\":\"string\",\"enum\":[\"comma\",\"dot\"]}}", "symbol"),
    ];
}
