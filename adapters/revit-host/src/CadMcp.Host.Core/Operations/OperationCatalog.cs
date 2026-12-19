using System.Text.Json.Nodes;

namespace CadMcp.Host.Core;

public enum OpKind { Read, Write }

/// <summary>
/// How a write whose outcome was lost (intent journaled, then a crash or a receipt I/O failure) is reconciled against the
/// document before anything runs again under the same idempotency key (AUD-014). Declared explicitly per operation;
/// never derived from the operation name.
/// </summary>
public enum ReconcilePolicy
{
    /// <summary>Read operation: nothing to reconcile.</summary>
    None,
    /// <summary>
    /// One atomic transaction group (<c>OpContext.Tx</c>) that always stamps at least one NEW element with the request id:
    /// stamped elements present = committed; none = proven not applied, the same key may execute afresh.
    /// </summary>
    CreateOnly,
    /// <summary>Not a model change (save, PDF export without overwrite): executing again under the same key cannot
    /// duplicate or damage model content; the earlier attempt is recorded as superseded, not as proven not applied.</summary>
    RepeatSafe,
    /// <summary>Modifies existing elements, or its effect is not provable from ownership stamps: an in-doubt attempt stays
    /// OUTCOME_UNKNOWN (blocking) until the engineer has inspected the model.</summary>
    Block,
}

/// <summary>
/// Which builds expose an operation (STABILIZATION-01 S2, AUD-012). The catalog lists every operation; a build exposes
/// (allowlists, dispatches, reports) only the stabilities its <see cref="BuildProfile"/> admits, and the handlers of the
/// others are not compiled into it at all.
/// </summary>
public enum OpStability
{
    /// <summary>Supported v0.1 operation: every build.</summary>
    Stable,
    /// <summary>Unverified work in progress: only builds made with -p:CadMcpExperimental=true.</summary>
    Experimental,
    /// <summary>Test hook or research probe: only test builds (-p:CadMcpTestBuild=true), disposable fixtures, test session.</summary>
    TestOnly,
}

/// <summary>What a call does to its environment (MCP ToolAnnotations, AUD-025).</summary>
public enum OpEffect
{
    /// <summary>Read operation: no change.</summary>
    None,
    /// <summary>Only adds: new elements (a container such as a family or sheet may gain them) or new files; nothing that
    /// existed is changed, overwritten or removed.</summary>
    Additive,
    /// <summary>Changes existing elements, document settings, process state or files (destructive in MCP terms).</summary>
    Modifying,
}

/// <param name="DeclaredEffect">Only where the default is wrong: a write is <see cref="OpEffect.Additive"/> when its
/// reconcile policy is <see cref="ReconcilePolicy.CreateOnly"/> (create-only operations add stamped elements and change
/// nothing that existed — reviewed in S2) and <see cref="OpEffect.Modifying"/> otherwise.</param>
public sealed record OpInfo(string Name, OpKind Kind, bool NeedsDocument, string Summary, ReconcilePolicy Reconcile = ReconcilePolicy.None,
                            OpStability Stability = OpStability.Stable, OpEffect? DeclaredEffect = null)
{
    public OpEffect Effect => Kind == OpKind.Read ? OpEffect.None
        : DeclaredEffect ?? (Reconcile == ReconcilePolicy.CreateOnly ? OpEffect.Additive : OpEffect.Modifying);
}

/// <summary>
/// The complete allowlist of host operations. Anything else is UNKNOWN_OPERATION on every transport.
/// There is deliberately no delete, purge, arbitrary-code or script operation in v0.
/// </summary>
public static class OperationCatalog
{
    public static readonly IReadOnlyList<OpInfo> All = new[]
    {
        new OpInfo("session.open", OpKind.Read, false, "Open a session on this connection"),
        new OpInfo("host.status", OpKind.Read, false, "Host, Revit and policy status"),
        new OpInfo("op.status", OpKind.Read, false, "Receipt by request id or idempotency key"),
        new OpInfo("doc.list", OpKind.Read, false, "Open documents with session tokens and fingerprints"),
        new OpInfo("catalog.family_types", OpKind.Read, true, "Exact family/type names of a category"),
        new OpInfo("catalog.materials", OpKind.Read, true, "Materials with class and structural asset"),
        new OpInfo("catalog.rebar_bar_types", OpKind.Read, true, "RebarBarType names, diameters, materials"),
        new OpInfo("catalog.rebar_cover_types", OpKind.Read, true, "RebarCoverType names and distances"),
        new OpInfo("catalog.levels", OpKind.Read, true, "Levels with elevations"),
        new OpInfo("element.get", OpKind.Read, true, "Element facts and ownership stamp"),
        new OpInfo("catalog.key_schedules", OpKind.Read, true, "Key schedules: key parameter, fields and key rows with values"),
        new OpInfo("model.duplicate_material", OpKind.Write, true, "Duplicate an exact material under a new unique name (source unchanged)", ReconcilePolicy.CreateOnly),
        new OpInfo("model.derive_rebar_bar_type", OpKind.Write, true, "Duplicate an exact RebarBarType with its own material and type parameters (source unchanged)", ReconcilePolicy.CreateOnly),
        new OpInfo("model.create_level", OpKind.Write, true, "Create a level with an exact unique name", ReconcilePolicy.CreateOnly),
        new OpInfo("model.create_grid", OpKind.Write, true, "Create a grid with an exact unique name", ReconcilePolicy.CreateOnly),
        new OpInfo("model.duplicate_family_type", OpKind.Write, true, "Duplicate an exact family type and set type parameters", ReconcilePolicy.CreateOnly),
        new OpInfo("model.place_isolated_foundation", OpKind.Write, true, "Place an exact foundation family type on an exact level", ReconcilePolicy.CreateOnly),
        new OpInfo("model.set_type_material", OpKind.Write, true, "Assign an exact material to an owned type", ReconcilePolicy.Block),
        new OpInfo("model.set_type_params", OpKind.Write, true, "Set parameters of an owned type", ReconcilePolicy.Block),
        new OpInfo("model.set_instance_params", OpKind.Write, true, "Set parameters of an owned instance", ReconcilePolicy.Block),
        new OpInfo("model.set_host_cover", OpKind.Write, true, "Set rebar cover types of an owned host", ReconcilePolicy.Block),
        new OpInfo("model.create_rebar_set", OpKind.Write, true, "Create a straight rebar set with an explicit bar type", ReconcilePolicy.CreateOnly),
        new OpInfo("doc.save", OpKind.Write, true, "Save the approved document", ReconcilePolicy.RepeatSafe),
        new OpInfo("doc.set_project_info", OpKind.Write, true, "Set Project Information parameters shown in title blocks", ReconcilePolicy.Block),
        // ---- documentation (common) + rebar annotation (KZh module)
        new OpInfo("catalog.view_types", OpKind.Read, true, "ViewFamilyType names by view family"),
        new OpInfo("catalog.annotation_types", OpKind.Read, true, "MRA, spot elevation and linear dimension type names"),
        new OpInfo("catalog.schedules", OpKind.Read, true, "Non-template schedules"),
        new OpInfo("schedule.read", OpKind.Read, true, "Schedule filters and body rows as displayed"),
        new OpInfo("schedule.fields", OpKind.Read, true, "Schedule fields incl. hidden/calculated, with calculated-value name/text probes"),
        new OpInfo("schedule.copy_from_document", OpKind.Write, true, "Copy one exact schedule from a disposable copy under the policy roots (CopyElements)", ReconcilePolicy.Block),
        new OpInfo("catalog.dimension_styles", OpKind.Read, true, "Dimension and multi-rebar annotation types with text size/background"),
        new OpInfo("annot.set_mra_text_background", OpKind.Write, true, "Owned MRA gets an owned derived type with the requested dimension text background", ReconcilePolicy.Block),
        new OpInfo("catalog.floor_types", OpKind.Read, true, "Floor and foundation slab types with thickness and layers"),
        new OpInfo("model.duplicate_floor_type", OpKind.Write, true, "Owned copy of an exact floor/foundation slab type with a structural layer width and material", ReconcilePolicy.CreateOnly),
        new OpInfo("model.place_structural_column", OpKind.Write, true, "Exact structural column type between base and top levels with offsets", ReconcilePolicy.CreateOnly),
        new OpInfo("test.foreign_edit", OpKind.Write, true, "Test session only: change an owned annotation/viewport without refreshing its digest", ReconcilePolicy.Block,
                   OpStability.TestOnly),
        new OpInfo("view.create_plan", OpKind.Write, true, "Plan view of an exact view type, scale and crop to elements", ReconcilePolicy.CreateOnly),
        new OpInfo("view.create_section", OpKind.Write, true, "Local section through elements along x or y", ReconcilePolicy.CreateOnly),
        new OpInfo("view.set_rebar_unobscured", OpKind.Write, true, "Show owned rebar unobscured in an owned view", ReconcilePolicy.Block),
        new OpInfo("view.hide_elements", OpKind.Write, true, "Hide owned elements in an owned view (view-specific, reversible)", ReconcilePolicy.Block),
        new OpInfo("annot.dimension_faces", OpKind.Write, true, "Associative dimension between real planar faces", ReconcilePolicy.CreateOnly),
        new OpInfo("annot.spot_elevation", OpKind.Write, true, "Native spot elevation on a top/bottom face", ReconcilePolicy.CreateOnly),
        new OpInfo("annot.tag", OpKind.Write, true, "Native tag of an exact tag family type", ReconcilePolicy.CreateOnly),
        new OpInfo("annot.multi_rebar", OpKind.Write, true, "Native multi-reference (rebar) annotation", ReconcilePolicy.CreateOnly),
        new OpInfo("sheet.create", OpKind.Write, true, "Sheet with an exact title block", ReconcilePolicy.CreateOnly),
        new OpInfo("sheet.place_view", OpKind.Write, true, "Viewport placed relative to actual title-block bounds", ReconcilePolicy.CreateOnly),
        new OpInfo("sheet.place_schedule", OpKind.Write, true, "Schedule placed relative to actual title-block bounds", ReconcilePolicy.CreateOnly),
        new OpInfo("sheet.viewports", OpKind.Read, true, "Viewports on a sheet with box, title box and union (mm from the frame lower-left)"),
        new OpInfo("sheet.place_views", OpKind.Write, true, "Several viewports measured with titles and laid out together (exact packer, reading order kept where possible)", ReconcilePolicy.CreateOnly),
        new OpInfo("schedule.duplicate", OpKind.Write, true, "Duplicate an exact template schedule and set existing filter values", ReconcilePolicy.CreateOnly),
        new OpInfo("export.pdf", OpKind.Write, true, "Export owned sheets to <document folder>/../pdf (no overwrite)", ReconcilePolicy.RepeatSafe,
                   DeclaredEffect: OpEffect.Additive),
        // ---- B2.1
        new OpInfo("view.set_view_range", OpKind.Write, true, "Plan view range offsets from the view level", ReconcilePolicy.Block),
        new OpInfo("view.set_graphics", OpKind.Write, true, "Per-category view graphics (pens, colour, halftone, patterns, detail level)", ReconcilePolicy.Block),
        new OpInfo("annot.dimension_rebar_extents", OpKind.Write, true, "Chain host face | first bar | last bar | host face along a multi-rebar annotation", ReconcilePolicy.CreateOnly),
        new OpInfo("schedule.hide_empty_columns", OpKind.Write, true, "Hide prefixed schedule columns that are empty/zero for a key value", ReconcilePolicy.Block),
        new OpInfo("doc.set_decimal_symbol", OpKind.Write, true, "Project decimal symbol (comma | dot)", ReconcilePolicy.Block),
        new OpInfo("view.set_grid_bubbles", OpKind.Write, true, "Grid head visibility per end in an owned view", ReconcilePolicy.Block),
        new OpInfo("view.hide_view_markers", OpKind.Write, true, "Hide the marks of owned views (section/callout) in another owned view", ReconcilePolicy.Block),
        new OpInfo("view.set_grid_extent", OpKind.Write, true, "View-specific grid extent: heads beyond all dimensions, free ends at the contour", ReconcilePolicy.Block),
        new OpInfo("view.element_curves", OpKind.Read, true, "Curves an element shows in a view, by graphics style (identify extra graphics)"),
        new OpInfo("catalog.viewport_types", OpKind.Read, true, "Viewport (view title) types of the document"),
        new OpInfo("view.set_category_visibility", OpKind.Write, true, "Hide/show a category or an exact subcategory in an owned view", ReconcilePolicy.Block),
        new OpInfo("annot.adjust_dimension_text", OpKind.Write, true, "Owned dimension values off grid lines; too-short segment values outside", ReconcilePolicy.Block),
        new OpInfo("annot.place_tag_clear", OpKind.Write, true, "Owned tag head at the first candidate clear of other annotations", ReconcilePolicy.Block),
        new OpInfo("doc.ownership_report", OpKind.Read, true, "Owned elements and whether each still matches its host digest"),
        new OpInfo("model.create_floor", OpKind.Write, true, "Floor / foundation slab of an exact type from a closed boundary", ReconcilePolicy.CreateOnly),
        new OpInfo("schedule.set_sort_level", OpKind.Write, true, "Insert a sort level in an owned schedule copy (content must stay identical)", ReconcilePolicy.Block),
        // ---- KR-01 … KR-03 (27.11.2026)
        new OpInfo("schedule.probe_formula_api", OpKind.Write, true, "Formula/custom field API attempts on an owned schedule copy, always rolled back", ReconcilePolicy.Block,
                   OpStability.TestOnly),
        new OpInfo("schedule.adopt_column_ledger", OpKind.Write, true, "Column ledger for an owned copy from its template source; optionally re-hide service fields", ReconcilePolicy.Block),
        new OpInfo("schedule.set_fields_hidden", OpKind.Write, true, "Hide exact fields of an owned schedule copy (show only host-hidden ones)", ReconcilePolicy.Block),
        new OpInfo("schedule.ungroup_header_cells", OpKind.Write, true, "Ungroup header cells with exact texts in an owned schedule copy", ReconcilePolicy.Block),
        new OpInfo("catalog.rebar_shapes", OpKind.Read, true, "Rebar shapes and hook types of the document"),
        new OpInfo("model.place_beam", OpKind.Write, true, "Structural framing of an exact type along a line at a level", ReconcilePolicy.CreateOnly),
        new OpInfo("model.create_stirrup_set", OpKind.Write, true, "Closed stirrup set from corners using only existing rebar shapes", ReconcilePolicy.CreateOnly),
        new OpInfo("view.create_drafting", OpKind.Write, true, "Owned drafting view of an exact drafting view type and scale (KR-06 comparison sheets)", ReconcilePolicy.CreateOnly),
        new OpInfo("annot.place_detail_item", OpKind.Write, true, "View-specific family instance (detail item / generic annotation) in an owned view", ReconcilePolicy.CreateOnly),
        new OpInfo("annot.text_note", OpKind.Write, true, "Text note of an exact text type in an owned view", ReconcilePolicy.CreateOnly),
        new OpInfo("model.bind_tag_parameters", OpKind.Write, true, "Bind shared parameters read by rebar tags BY GUID to Structural Rebar (extend an existing binding, never duplicate), register them as derived and fill them from native values (dry run)", ReconcilePolicy.Block),
        new OpInfo("model.sync_tag_parameters", OpKind.Write, true, "Recompute derived tag parameters from native rebar / bar type values", ReconcilePolicy.Block),
        new OpInfo("params.tag_status", OpKind.Read, true, "Derived tag parameters: stale values against native ones, bindings, map, updater state"),
        new OpInfo("test.tag_param_updater", OpKind.Write, true, "Test session only: suspend or resume the tag parameter updater for this document, inject updater failures", ReconcilePolicy.Block,
                   OpStability.TestOnly),
        new OpInfo("model.extend_rebar_assortment", OpKind.Write, true, "Batch-derive bar types of a class for many diameters with material/class/diameter/mass/classification/duplicate checks (atomic, dry run)", ReconcilePolicy.Block,
                   OpStability.Experimental),
    };

    private static readonly Dictionary<string, OpInfo> ByName = All.ToDictionary(o => o.Name, StringComparer.Ordinal);

    public static OpInfo Get(string? name) =>
        name != null && ByName.TryGetValue(name, out var o)
            ? o
            : throw new HostError(ErrorCodes.UnknownOperation, $"Operation '{name}' is not in the host allowlist.");

    public static JsonObject OpJson(OpInfo o) => new()
    {
        ["name"] = o.Name, ["kind"] = o.Kind.ToString().ToLowerInvariant(), ["needs_document"] = o.NeedsDocument, ["summary"] = o.Summary,
        ["reconcile"] = o.Kind == OpKind.Write ? o.Reconcile.ToString() : null,
        ["stability"] = o.Stability.ToString(), ["effect"] = o.Effect.ToString(),
    };

    /// <summary>The complete catalog (every stability). A host reports only what its build exposes (OperationRegistry).</summary>
    public static JsonArray ToJson() => ToJson(All);

    public static JsonArray ToJson(IEnumerable<OpInfo> ops) => new(ops.Select(o => (JsonNode)OpJson(o)).ToArray());

    public const string ExportSchema = "cadmcp.operation_catalog/1";

    /// <summary>
    /// Deterministic export of the complete catalog: the generated file core/cadmcp/operation_catalog.json, from which the
    /// Python facade takes kind, document requirement, stability and effect of every tool (one authoritative source,
    /// STABILIZATION-01 S2). A Host.Core test fails when the committed file differs; regenerate with
    /// CADMCP_UPDATE_CATALOG=1 dotnet test.
    /// </summary>
    public static string ExportJson()
    {
        var root = new JsonObject
        {
            ["schema"] = ExportSchema,
            ["protocol"] = Protocol.Version,
            ["source"] = "adapters/revit-host/src/CadMcp.Host.Core/Operations/OperationCatalog.cs (OperationCatalog.All); generated, do not edit",
            ["operations"] = ToJson(All),
        };
        var opts = new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true, NewLine = "\n", Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        return root.ToJsonString(opts) + "\n";
    }
}
