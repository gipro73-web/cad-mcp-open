using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using CadMcp.Host.Core;
using static CadMcp.RevitHost.Fixtures;
using static CadMcp.RevitHost.ScheduleHelpers;

namespace CadMcp.RevitHost;

/// <summary>
/// Schedules (STABILIZATION-01 S3 domain module): read, field facts, owned copies and their print hygiene, the column
/// ledger, transfer from another document. Template schedules are never modified (only owned copies); nothing is deleted.
///  - schedule.fields: every field (hidden ones included) with its type, heading, parameter, calculated / percentage flags
///    and what TableView.GetCalculatedValueName / GetCalculatedValueText return for visible columns; read-only;
///  - schedule.copy_from_document: ElementTransformUtils.CopyElements of one exact schedule from a disposable copy under
///    the policy roots (\fixtures\) into the active document; the source is opened, read and closed without saving. Field
///    set before/after is compared and reported (fields of parameters missing in the target are not invented);
///  - schedule.adopt_column_ledger / set_fields_hidden / ungroup_header_cells: column-ledger adoption for copies made before
///    the ledger existed, print hygiene of owned copies (KR-02/03).
/// Formerly in OpsDoc, OpsDoc21, OpsSchedule, OpsTransfer and OpsKr.
/// </summary>
internal static class ScheduleOps
{
    public static readonly Dictionary<string, Func<OpContext, JsonNode>> Table = new(StringComparer.Ordinal)
    {
        ["schedule.read"] = ScheduleRead,
        ["schedule.duplicate"] = DuplicateSchedule,
        ["schedule.hide_empty_columns"] = HideEmptyColumns,
        ["schedule.set_sort_level"] = SetSortLevel,
        ["schedule.adopt_column_ledger"] = AdoptColumnLedger,
        ["schedule.set_fields_hidden"] = SetFieldsHidden,
        ["schedule.ungroup_header_cells"] = UngroupHeaderCells,
        ["schedule.fields"] = Fields,
        ["schedule.copy_from_document"] = CopyFromDocument,
    };

    private static JsonNode ScheduleRead(OpContext ctx)
    {
        var s = Resolve.Element<ViewSchedule>(ctx.Doc, Json.Long(ctx.Args, "schedule_id", true), "Schedule");
        var def = s.Definition;
        var filters = new JsonArray();
        for (var i = 0; i < def.GetFilterCount(); i++)
        {
            var f = def.GetFilter(i);
            filters.Add(new JsonObject { ["field"] = def.GetField(f.FieldId).GetName(), ["type"] = f.FilterType.ToString(),
                ["value"] = f.IsStringValue ? f.GetStringValue() : f.IsDoubleValue ? f.GetDoubleValue() : f.IsIntegerValue ? f.GetIntegerValue() : null });
        }
        var body = s.GetTableData().GetSectionData(SectionType.Body);
        var rows = new JsonArray();
        for (var r = 0; r < Math.Min(body.NumberOfRows, 200); r++)
        {
            var row = new JsonArray();
            for (var c = 0; c < body.NumberOfColumns; c++) row.Add(s.GetCellText(SectionType.Body, r, c));
            rows.Add(row);
        }
        return new JsonObject { ["schedule_id"] = s.Id.Value, ["name"] = s.Name, ["filters"] = filters, ["body_rows"] = rows };
    }

    private static JsonNode DuplicateSchedule(OpContext ctx)
    {
        var srcName = Json.Str(ctx.Args, "source", true)!;
        var src = NameMatch.ResolveExact(new FilteredElementCollector(ctx.Doc).OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>()
            .Where(s => !s.IsTemplate), s => s.Name, srcName, "Schedule");
        var newName = Json.Str(ctx.Args, "new_name", true)!;
        if (new FilteredElementCollector(ctx.Doc).OfClass(typeof(ViewSchedule)).Any(s => s.Name == newName))
            throw new HostError(ErrorCodes.NameConflict, $"Schedule '{newName}' already exists.");
        var values = ctx.Args["filter_values"] as JsonArray ?? new JsonArray();
        return ctx.Tx("duplicate schedule", () =>
        {
            var dup = (ViewSchedule)ctx.Doc.GetElement(src.Duplicate(ViewDuplicateOption.Duplicate));
            dup.Name = newName;
            var def = dup.Definition;
            var changed = new JsonArray();
            foreach (var fvNode in values)
            {
                var fv = fvNode!.AsObject();
                var field = Json.Str(fv, "field", true)!;
                var idx = Enumerable.Range(0, def.GetFilterCount()).Where(i => def.GetField(def.GetFilter(i).FieldId).GetName() == field).ToList();
                if (idx.Count != 1)
                    throw new HostError(idx.Count == 0 ? ErrorCodes.NotFound : ErrorCodes.Ambiguous,
                        $"Schedule '{srcName}' has {idx.Count} filters on field '{field}'; exactly one is required (no filter is added implicitly).");
                var filt = def.GetFilter(idx[0]);
                var before = filt.IsStringValue ? filt.GetStringValue() : null;
                filt.SetValue(Json.Str(fv, "value", true)!);
                def.SetFilter(idx[0], filt);
                changed.Add(new JsonObject { ["field"] = field, ["before"] = before, ["after"] = def.GetFilter(idx[0]).GetStringValue() });
            }
            Ownership.Stamp(dup, ctx.RequestId, "schedule");
            return (JsonNode)new JsonObject { ["schedule_id"] = dup.Id.Value, ["name"] = dup.Name, ["source_id"] = src.Id.Value,
                ["fields"] = def.GetFieldCount(), ["sort_group_levels"] = def.GetSortGroupFieldCount(), ["filters_changed"] = changed };
        });
    }

    /// <summary>
    /// Hide schedule columns (fields) whose cells are empty or zero in every data row of the given key value, restricted to
    /// fields whose names start with one of the given prefixes (e.g. "Ø", "Итого "). ScheduleField.IsHidden is a native,
    /// reversible schedule setting; no field, formula or filter is changed.
    ///
    /// KR-02: every field the host hides is recorded in the schedule's column ledger (ScheduleColumnLedger). Mode "sync"
    /// first shows again ONLY ledger fields (hidden earlier by the host in this very schedule, identity verified), then
    /// hides the empty ones — a class or diameter that received values after an earlier compaction appears again, while
    /// fields the template itself hides (service fields such as ADSK 'Ø_arm') are never opened. Without a ledger the
    /// history is unknown: nothing is shown again (status HISTORY_UNKNOWN). In both modes the hidden prefixed fields that
    /// are not the host's are probed in a rolled-back sub-transaction and reported when they would carry values
    /// (hidden_non_empty_not_host) — a diagnostic for the independent ВРС check; their visibility is not changed.
    /// A schedule whose state was edited manually is refused (MANUAL_EDIT_DETECTED): manual visibility is kept.
    /// </summary>
    private static JsonNode HideEmptyColumns(OpContext ctx)
    {
        var s = Resolve.Element<ViewSchedule>(ctx.Doc, Json.Long(ctx.Args, "schedule_id", true), "Schedule");
        ctx.RequireModifiable(s, "Schedule");
        var keyField = Json.Str(ctx.Args, "key_field", true)!;
        var keyValue = Json.Str(ctx.Args, "key_value", true)!;
        var prefixes = (ctx.Args["field_prefixes"] as JsonArray ?? throw new HostError(ErrorCodes.BadRequest, "field_prefixes required"))
            .Select(x => (string)x!).ToList();
        var sync = (Json.Str(ctx.Args, "mode", false) ?? "hide_only") == "sync";
        bool Prefixed(string n) => prefixes.Any(p => n.StartsWith(p, StringComparison.Ordinal));
        var ledger = ScheduleColumnLedger.Read(s);
        return ctx.Tx("hide empty schedule columns", () =>
        {
            var def = s.Definition;
            var shown = new JsonArray();
            var conflicts = ledger.Known ? ScheduleColumnLedger.Conflicts(def, ledger.HostHidden) : new JsonArray();
            if (sync && ledger.Known)
            {
                for (var i = 0; i < def.GetFieldCount(); i++)
                {
                    var f = def.GetField(i);
                    if (f.IsHidden && ledger.HostHidden.Contains(ScheduleColumnLedger.Key(f))) { f.IsHidden = false; shown.Add(f.GetName()); }
                }
                ctx.Doc.Regenerate();
            }
            var (visible, dataRows, _) = KeyRows(s, keyField, keyValue);
            var hide = new List<ScheduleField>();
            var kept = new JsonArray();
            for (var c = 0; c < visible.Count; c++)
            {
                var name = visible[c].GetName();
                if (!Prefixed(name)) continue;
                if (dataRows.All(r => EmptyCell(s.GetCellText(SectionType.Body, r, c)))) hide.Add(visible[c]); else kept.Add(name);
            }
            foreach (var f in hide) f.IsHidden = true;
            // ledger after this run: the fields hidden now + (hide_only) earlier host-hidden fields that are still hidden
            var hostHidden = new HashSet<string>(hide.Select(ScheduleColumnLedger.Key), StringComparer.Ordinal);
            if (!sync && ledger.Known)
                for (var i = 0; i < def.GetFieldCount(); i++)
                {
                    var f = def.GetField(i);
                    if (f.IsHidden && ledger.HostHidden.Contains(ScheduleColumnLedger.Key(f))) hostHidden.Add(ScheduleColumnLedger.Key(f));
                }
            ctx.Doc.Regenerate();
            var notHost = Enumerable.Range(0, def.GetFieldCount()).Select(def.GetField)
                .Where(f => f.IsHidden && Prefixed(f.GetName()) && !hostHidden.Contains(ScheduleColumnLedger.Key(f))).ToList();
            var hiddenNonEmpty = ProbeHiddenValues(ctx, s, notHost, keyField, keyValue);
            ScheduleColumnLedger.Write(s, hostHidden, ledger.Known ? ledger.Origin ?? "" : $"first host compaction {DateTime.UtcNow:o} (no earlier history)");
            Ownership.Refresh(s);
            var status = hiddenNonEmpty.Count > 0 ? "HIDDEN_NON_EMPTY" : (!ledger.Known && sync ? "HISTORY_UNKNOWN" : "OK");
            return (JsonNode)new JsonObject
            {
                ["schedule_id"] = s.Id.Value, ["mode"] = sync ? "sync" : "hide_only", ["status"] = status,
                ["history"] = ledger.Known ? "ledger" : "unknown", ["data_rows"] = dataRows.Count,
                ["hidden"] = new JsonArray(hide.Select(f => (JsonNode)JsonValue.Create(f.GetName())!).ToArray()), ["kept"] = kept,
                ["shown_from_ledger"] = shown, ["shown_before_check"] = shown.Count, ["ledger_conflicts"] = conflicts,
                ["hidden_non_empty_not_host"] = hiddenNonEmpty, ["ledger_size"] = hostHidden.Count,
            };
        });
    }

    internal static bool EmptyCell(string? t)
    {
        t = (t ?? "").Trim();
        return t == "" || t == "0" || t == "0.0" || t == "0,0";
    }

    internal static (List<ScheduleField> Visible, List<int> Rows, int KeyCol) KeyRows(ViewSchedule s, string keyField, string keyValue)
    {
        var def = s.Definition;
        var visible = Enumerable.Range(0, def.GetFieldCount()).Select(def.GetField).Where(f => !f.IsHidden).ToList();
        var body = s.GetTableData().GetSectionData(SectionType.Body);
        if (body.NumberOfColumns != visible.Count)
            throw new HostError(ErrorCodes.Unsupported, $"Column count {body.NumberOfColumns} differs from visible field count {visible.Count}; cannot map columns safely.");
        var keyCol = visible.FindIndex(f => f.GetName() == keyField);
        if (keyCol < 0) throw new HostError(ErrorCodes.NotFound, $"Visible field '{keyField}' not found.");
        var rows = Enumerable.Range(0, body.NumberOfRows).Where(r => s.GetCellText(SectionType.Body, r, keyCol) == keyValue).ToList();
        if (rows.Count == 0) throw new HostError(ErrorCodes.NotFound, $"No data row with {keyField} = '{keyValue}'.");
        return (visible, rows, keyCol);
    }

    /// <summary>Values the given hidden fields would show for the key rows, read in a rolled-back sub-transaction.</summary>
    internal static JsonArray ProbeHiddenValues(OpContext ctx, ViewSchedule s, List<ScheduleField> fields, string keyField, string keyValue)
    {
        var found = new JsonArray();
        if (fields.Count == 0) return found;
        var keys = new HashSet<string>(fields.Select(ScheduleColumnLedger.Key), StringComparer.Ordinal);
        using var st = new SubTransaction(ctx.Doc);
        st.Start();
        try
        {
            foreach (var f in fields) f.IsHidden = false;
            ctx.Doc.Regenerate();
            var (visible, rows, _) = KeyRows(s, keyField, keyValue);
            for (var c = 0; c < visible.Count; c++)
            {
                if (!keys.Contains(ScheduleColumnLedger.Key(visible[c]))) continue;
                var vals = rows.Select(r => s.GetCellText(SectionType.Body, r, c)).Where(t => !EmptyCell(t)).ToList();
                if (vals.Count > 0)
                    found.Add(new JsonObject { ["field"] = visible[c].GetName(), ["values"] = new JsonArray(vals.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray()) });
            }
        }
        finally
        {
            st.RollBack();
        }
        return found;
    }

    /// <summary>
    /// Insert a sort (not grouping-header) level on an owned schedule copy, e.g. ADSK_Позиция ascending inside the template's
    /// "Детали" group, so rows follow the approved positions 1/2/3. Postcondition: the multiset of body rows (every cell,
    /// quantities and masses included) is identical before and after; only the order may change. Otherwise rolled back.
    /// The source template schedule is never modified.
    /// </summary>
    private static JsonNode SetSortLevel(OpContext ctx)
    {
        var s = Resolve.Element<ViewSchedule>(ctx.Doc, Json.Long(ctx.Args, "schedule_id", true), "Schedule");
        ctx.RequireModifiable(s, "Schedule");
        var name = Json.Str(ctx.Args, "field_name", true)!;
        // either insert a new level, or replace an existing level in place (the Revit API allows at most 4 sort/group
        // levels, and the ADSK specification already uses 4): replace_field names the level whose role is taken over
        var replace = Json.Str(ctx.Args, "replace_field", false);
        var insertAt = Json.Long(ctx.Args, "insert_at_level", false);
        if ((replace == null) == (insertAt == null)) throw new HostError(ErrorCodes.BadRequest, "Give exactly one of insert_at_level or replace_field.");
        var level = (int)(insertAt ?? 0);
        var asc = (bool?)ctx.Args["ascending"] ?? true;
        var def = s.Definition;
        ScheduleFieldId? fid = null;
        for (var i = 0; i < def.GetFieldCount(); i++)
            if (def.GetField(i).GetName() == name) { fid = def.GetField(i).FieldId; break; }
        if (fid == null) throw new HostError(ErrorCodes.NotFound, $"Field '{name}' not in the schedule.");
        var before = BodyRows(s);
        var levelsBefore = def.GetSortGroupFields().Select(x => def.GetField(x.FieldId).GetName()).ToList();
        if (replace == null && (level < 0 || level > levelsBefore.Count)) throw new HostError(ErrorCodes.BadRequest, $"insert_at_level must be 0..{levelsBefore.Count}.");
        if (replace != null && !levelsBefore.Contains(replace))
            throw new HostError(ErrorCodes.NotFound, $"No sort level with field '{replace}'.", new JsonObject { ["sort_levels"] = new JsonArray(levelsBefore.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()) });
        if (replace != null && replace != name && levelsBefore.Contains(name))
            throw new HostError(ErrorCodes.BadRequest, $"Field '{name}' is already a sort level.");
        return ctx.Tx("schedule sort level", () =>
        {
            var list = def.GetSortGroupFields().ToList();
            var order = asc ? ScheduleSortOrder.Ascending : ScheduleSortOrder.Descending;
            if (replace != null)
            {
                var at = list.FindIndex(x => def.GetField(x.FieldId).GetName() == replace);
                var old = list[at];
                // keep the replaced level's header/footer/blank-line flags: only the key and its order change
                list[at] = new ScheduleSortGroupField(fid, order) { ShowHeader = old.ShowHeader, ShowFooter = old.ShowFooter, ShowBlankLine = old.ShowBlankLine };
            }
            else
            {
                list.RemoveAll(x => x.FieldId == fid);
                list.Insert(Math.Min(level, list.Count), new ScheduleSortGroupField(fid, order));
            }
            def.SetSortGroupFields(list);
            ctx.Doc.Regenerate();
            var after = BodyRows(s);
            var same = before.Count == after.Count && before.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(after.OrderBy(x => x, StringComparer.Ordinal));
            if (!same)
                throw new HostError(ErrorCodes.PostconditionFailed, "Changing the sort changed the schedule content (not only the order). Rolled back.",
                    new JsonObject { ["rows_before"] = before.Count, ["rows_after"] = after.Count });
            Ownership.Refresh(s);
            return (JsonNode)new JsonObject
            {
                ["schedule_id"] = s.Id.Value, ["sort_levels_before"] = new JsonArray(levelsBefore.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                ["sort_levels_after"] = new JsonArray(def.GetSortGroupFields().Select(x => (JsonNode)JsonValue.Create(def.GetField(x.FieldId).GetName())!).ToArray()),
                ["content_unchanged"] = true, ["replaced_field"] = replace,
                ["first_cells_after"] = new JsonArray(after.Select(r => (JsonNode)JsonValue.Create(r.Split('').FirstOrDefault(c => c.Trim().Length > 0) ?? "")!).ToArray()),
            };
        });
    }

    /// <summary>
    /// Safe migration for an owned schedule copy compacted before the ledger existed: compare it with the template
    /// schedule it was duplicated from (field identity id|name|parameter, unchanged since the host wrote the copy):
    ///  - hidden in the copy, visible in the source  -> hidden by the host -> ledger;
    ///  - visible in the copy, hidden in the source  -> shown by an earlier host sync; fields outside the data-column
    ///    prefixes (service fields such as ADSK 'Ø_arm') are hidden again when restore_source_hidden is true;
    ///    data columns (prefixed) are left as they are (they carry values).
    /// Refused when the copy already has a ledger or was edited manually; the source is only read.
    /// </summary>
    private static JsonNode AdoptColumnLedger(OpContext ctx)
    {
        var s = Resolve.Element<ViewSchedule>(ctx.Doc, Json.Long(ctx.Args, "schedule_id", true), "Schedule");
        ctx.RequireModifiable(s, "Schedule");
        if (ScheduleColumnLedger.Read(s).Known) throw new HostError(ErrorCodes.BadRequest, "The schedule already has a column ledger.");
        var srcName = Json.Str(ctx.Args, "source", true)!;
        var src = NameMatch.ResolveExact(new FilteredElementCollector(ctx.Doc).OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>()
            .Where(x => !x.IsTemplate && x.Id != s.Id), x => x.Name, srcName, "Schedule");
        if (Ownership.Read(src) is { } so && (string?)so["owner"] == Ownership.Owner)
            throw new HostError(ErrorCodes.BadRequest, "The source must be the template schedule, not a host-owned copy.");
        var prefixes = (ctx.Args["field_prefixes"] as JsonArray ?? new JsonArray()).Select(x => (string)x!).ToList();
        var restore = (bool?)ctx.Args["restore_source_hidden"] ?? false;
        bool Prefixed(string n) => prefixes.Any(p => n.StartsWith(p, StringComparison.Ordinal));
        var sd = src.Definition;
        var srcByKey = Enumerable.Range(0, sd.GetFieldCount()).Select(sd.GetField).ToDictionary(ScheduleColumnLedger.Key, f => f, StringComparer.Ordinal);
        return ctx.Tx("adopt schedule column ledger", () =>
        {
            var def = s.Definition;
            var ledger = new List<string>();
            var restored = new JsonArray();
            var keptShown = new JsonArray();
            var unmatched = new JsonArray();
            for (var i = 0; i < def.GetFieldCount(); i++)
            {
                var f = def.GetField(i);
                var key = ScheduleColumnLedger.Key(f);
                if (!srcByKey.TryGetValue(key, out var sf)) { unmatched.Add(key); continue; }
                if (f.IsHidden && !sf.IsHidden) ledger.Add(key);
                else if (!f.IsHidden && sf.IsHidden)
                {
                    if (restore && !Prefixed(f.GetName())) { f.IsHidden = true; restored.Add(f.GetName()); }
                    else keptShown.Add(f.GetName());
                }
            }
            if (unmatched.Count > 0)
                throw new HostError(ErrorCodes.PostconditionFailed, "Some fields of the copy have no identical field in the source; history cannot be adopted safely. Rolled back.",
                    new JsonObject { ["unmatched"] = unmatched });
            ScheduleColumnLedger.Write(s, ledger, $"adopted {DateTime.UtcNow:o} from template schedule '{src.Name}' (id {src.Id.Value})");
            Ownership.Refresh(s);
            return (JsonNode)new JsonObject
            {
                ["schedule_id"] = s.Id.Value, ["source"] = src.Name, ["source_id"] = src.Id.Value, ["ledger_size"] = ledger.Count,
                ["restored_hidden"] = restored, ["shown_data_columns_kept"] = keptShown, ["ledger"] = ScheduleColumnLedger.Json(s),
            };
        });
    }

    /// <summary>
    /// Hide exact fields of an owned schedule copy (e.g. a template's technical key column) — the field and its
    /// parameter stay in the schedule (sorting, grouping and formulas keep working); only printing is affected. Hidden
    /// fields enter the column ledger. "show" accepts only fields the host itself hid (ledger), never template-hidden ones.
    /// </summary>
    private static JsonNode SetFieldsHidden(OpContext ctx)
    {
        var s = Resolve.Element<ViewSchedule>(ctx.Doc, Json.Long(ctx.Args, "schedule_id", true), "Schedule");
        ctx.RequireModifiable(s, "Schedule");
        var hideNames = (ctx.Args["hide"] as JsonArray ?? new JsonArray()).Select(x => (string)x!).ToList();
        var showNames = (ctx.Args["show"] as JsonArray ?? new JsonArray()).Select(x => (string)x!).ToList();
        if (hideNames.Count + showNames.Count == 0) throw new HostError(ErrorCodes.BadRequest, "Give hide and/or show field names.");
        var ledger = ScheduleColumnLedger.Read(s);
        var before = BodyRows(s);
        return ctx.Tx("set schedule fields hidden", () =>
        {
            var def = s.Definition;
            var fields = Enumerable.Range(0, def.GetFieldCount()).Select(def.GetField).ToList();
            ScheduleField One(string n)
            {
                var m = fields.Where(f => f.GetName() == n).ToList();
                if (m.Count != 1) throw new HostError(m.Count == 0 ? ErrorCodes.NotFound : ErrorCodes.Ambiguous, $"{m.Count} fields named '{n}'.");
                return m[0];
            }
            var keys = new HashSet<string>(ledger.HostHidden, StringComparer.Ordinal);
            var done = new JsonArray();
            foreach (var n in hideNames)
            {
                var f = One(n);
                if (f.IsHidden) { done.Add(new JsonObject { ["field"] = n, ["hidden"] = true, ["changed"] = false }); continue; }
                f.IsHidden = true;
                keys.Add(ScheduleColumnLedger.Key(f));
                done.Add(new JsonObject { ["field"] = n, ["hidden"] = true, ["changed"] = true });
            }
            foreach (var n in showNames)
            {
                var f = One(n);
                var k = ScheduleColumnLedger.Key(f);
                if (!f.IsHidden) { done.Add(new JsonObject { ["field"] = n, ["hidden"] = false, ["changed"] = false }); continue; }
                if (!keys.Contains(k))
                    throw new HostError(ErrorCodes.NotOwned, $"Field '{n}' was not hidden by the host (template setting); it is not shown.");
                f.IsHidden = false;
                keys.Remove(k);
                done.Add(new JsonObject { ["field"] = n, ["hidden"] = false, ["changed"] = true });
            }
            ScheduleColumnLedger.Write(s, keys, ledger.Known ? ledger.Origin ?? "" : $"set_fields_hidden {DateTime.UtcNow:o} (no earlier history)");
            ctx.Doc.Regenerate();
            Ownership.Refresh(s);
            return (JsonNode)new JsonObject
            {
                ["schedule_id"] = s.Id.Value, ["fields"] = done, ["rows_before"] = before.Count, ["rows_after"] = BodyRows(s).Count,
                ["ledger"] = ScheduleColumnLedger.Json(s),
            };
        });
    }

    /// <summary>
    /// Ungroup header cells of an owned schedule copy whose text equals one of the given strings (template hints such as
    /// Weandrevit's 'Задайте фильтр…' printed above the columns). Postcondition: no other text disappears from the
    /// schedule; otherwise everything is rolled back.
    /// </summary>
    private static JsonNode UngroupHeaderCells(OpContext ctx)
    {
        var s = Resolve.Element<ViewSchedule>(ctx.Doc, Json.Long(ctx.Args, "schedule_id", true), "Schedule");
        ctx.RequireModifiable(s, "Schedule");
        var texts = new HashSet<string>((ctx.Args["texts"] as JsonArray ?? throw new HostError(ErrorCodes.BadRequest, "texts required"))
            .Select(x => (string)x!), StringComparer.Ordinal);
        var before = BodyRows(s);
        return ctx.Tx("ungroup schedule header cells", () =>
        {
            var done = new JsonArray();
            for (var guard = 0; guard < 50; guard++)
            {
                var body = s.GetTableData().GetSectionData(SectionType.Body);
                (int r, int c, string t)? hit = null;
                for (var r = 0; r < body.NumberOfRows && hit == null; r++)
                    for (var c = 0; c < body.NumberOfColumns && hit == null; c++)
                    {
                        var t = s.GetCellText(SectionType.Body, r, c);
                        if (texts.Contains(t)) hit = (r, c, t);
                    }
                if (hit == null) break;
                var mc = body.GetMergedCell(hit.Value.r, hit.Value.c);
                if (!s.CanUngroupHeaders(mc.Top, mc.Left, mc.Bottom, mc.Right))
                    throw new HostError(ErrorCodes.Unsupported, $"Cell '{hit.Value.t}' ({mc.Top},{mc.Left})-({mc.Bottom},{mc.Right}) is not an ungroupable header group.");
                s.UngroupHeaders(mc.Top, mc.Left, mc.Bottom, mc.Right);
                ctx.Doc.Regenerate();
                done.Add(new JsonObject { ["text"] = hit.Value.t, ["top"] = mc.Top, ["left"] = mc.Left, ["bottom"] = mc.Bottom, ["right"] = mc.Right });
            }
            var after = BodyRows(s);
            var lost = before.SelectMany(r => r.Split('\u001f')).Where(t => t != "" && !texts.Contains(t))
                .Except(after.SelectMany(r => r.Split('\u001f')), StringComparer.Ordinal).ToList();
            if (lost.Count > 0)
                throw new HostError(ErrorCodes.PostconditionFailed, "Ungrouping removed other schedule text. Rolled back.",
                    new JsonObject { ["lost"] = new JsonArray(lost.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()) });
            Ownership.Refresh(s);
            return (JsonNode)new JsonObject { ["schedule_id"] = s.Id.Value, ["ungrouped"] = done, ["rows_before"] = before.Count, ["rows_after"] = after.Count };
        });
    }

    private static JsonNode Fields(OpContext ctx)
    {
        var s = Resolve.Element<ViewSchedule>(ctx.Doc, Json.Long(ctx.Args, "schedule_id", true), "Schedule");
        var maxRows = (int)Math.Clamp(Json.Long(ctx.Args, "probe_rows", false) ?? 6, 1, 50);
        var def = s.Definition;
        var body = s.GetTableData().GetSectionData(SectionType.Body);
        var fields = new JsonArray();
        var col = 0;
        for (var i = 0; i < def.GetFieldCount(); i++)
        {
            var f = def.GetField(i);
            var o = new JsonObject
            {
                ["index"] = i, ["name"] = f.GetName(), ["heading"] = f.ColumnHeading, ["field_type"] = f.FieldType.ToString(),
                ["is_calculated"] = f.IsCalculatedField, ["is_hidden"] = f.IsHidden, ["parameter_id"] = f.ParameterId.Value,
            };
            if (f.FieldType == ScheduleFieldType.Percentage)
            {
                o["percentage_of"] = f.PercentageOf is { } po && po != ScheduleFieldId.InvalidScheduleFieldId ? def.GetField(po).GetName() : null;
                o["percentage_by"] = f.PercentageBy is { } pb && pb != ScheduleFieldId.InvalidScheduleFieldId ? def.GetField(pb).GetName() : null;
            }
            if (!f.IsHidden)
            {
                o["column"] = col;
                if (f.IsCalculatedField && col < body.NumberOfColumns)
                {
                    var cells = new JsonArray();
                    for (var r = 0; r < Math.Min(body.NumberOfRows, maxRows); r++)
                    {
                        var cell = new JsonObject { ["row"] = r, ["text"] = Safe(() => s.GetCellText(SectionType.Body, r, col)) };
                        cell["calculated_value_name"] = Safe(() => s.GetCalculatedValueName(SectionType.Body, r, col));
                        cell["calculated_value_text"] = Safe(() => s.GetCalculatedValueText(SectionType.Body, r, col));
                        cells.Add(cell);
                    }
                    o["probe"] = cells;
                }
                col++;
            }
            fields.Add(o);
        }
        return new JsonObject
        {
            ["schedule_id"] = s.Id.Value, ["name"] = s.Name, ["field_count"] = def.GetFieldCount(),
            ["calculated_count"] = fields.Count(n => (bool)n!["is_calculated"]!), ["body_rows"] = body.NumberOfRows,
            ["body_columns"] = body.NumberOfColumns, ["fields"] = fields, ["column_ledger"] = ScheduleColumnLedger.Json(s),
        };
    }

    private static JsonNode? Safe(Func<string?> f)
    {
        try { return f(); }
        catch (Exception ex) { return new JsonObject { ["error"] = ex.GetType().Name, ["message"] = ex.Message }; }
    }

    private sealed class UseDestinationTypes : IDuplicateTypeNamesHandler
    {
        public DuplicateTypeAction OnDuplicateTypeNamesFound(DuplicateTypeNamesHandlerArgs args) => DuplicateTypeAction.UseDestinationTypes;
    }

    private static JsonArray FieldList(ViewSchedule s)
    {
        var a = new JsonArray();
        var d = s.Definition;
        for (var i = 0; i < d.GetFieldCount(); i++)
        {
            var f = d.GetField(i);
            a.Add(new JsonObject { ["name"] = f.GetName(), ["type"] = f.FieldType.ToString(), ["calculated"] = f.IsCalculatedField, ["hidden"] = f.IsHidden });
        }
        return a;
    }

    private static JsonNode CopyFromDocument(OpContext ctx)
    {
        var src = Path.GetFullPath(Json.Str(ctx.Args, "source_path", true)!);
        var name = Json.Str(ctx.Args, "schedule_name", true)!;
        var newName = Json.Str(ctx.Args, "new_name", true)!;
        if (!IsFixture(src))
            throw new HostError(ErrorCodes.WriteNotApproved, "The source must be a disposable copy under the policy roots (\\fixtures\\), never a project model.");
        if (string.Equals(src, ctx.Doc.PathName, StringComparison.OrdinalIgnoreCase))
            throw new HostError(ErrorCodes.BadRequest, "Source and target are the same document.");
        if (new FilteredElementCollector(ctx.Doc).OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>().Any(v => v.Name == newName))
            throw new HostError(ErrorCodes.NameConflict, $"Schedule '{newName}' already exists.");
        var srcSha = Sha256(src);   // before Revit opens (and locks) the file
        var sdoc = ctx.App.Application.Documents.Cast<Document>().FirstOrDefault(d => string.Equals(d.PathName, src, StringComparison.OrdinalIgnoreCase));
        var opened = sdoc == null;
        sdoc ??= ctx.App.Application.OpenDocumentFile(src);
        try
        {
            var found = new FilteredElementCollector(sdoc).OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>().Where(v => v.Name == name && !v.IsTemplate).ToList();
            if (found.Count != 1)
                throw new HostError(found.Count == 0 ? ErrorCodes.NotFound : ErrorCodes.Ambiguous, $"Schedule '{name}' not found exactly in the source.");
            var s = found[0];
            var srcFields = FieldList(s);
            return ctx.Tx("copy schedule from document", () =>
            {
                var opts = new CopyPasteOptions();
                opts.SetDuplicateTypeNamesHandler(new UseDestinationTypes());
                var ids = ElementTransformUtils.CopyElements(sdoc, new List<ElementId> { s.Id }, ctx.Doc, Transform.Identity, opts);
                var copied = ids.Select(id => ctx.Doc.GetElement(id)).OfType<ViewSchedule>().FirstOrDefault()
                    ?? throw new HostError(ErrorCodes.RevitApiError, "CopyElements returned no schedule.");
                copied.Name = newName;
                ctx.Doc.Regenerate();
                Ownership.Stamp(copied, ctx.RequestId, "schedule");
                var dstFields = FieldList(copied);
                var dstNames = dstFields.Select(n => (string)n!["name"]!).ToHashSet(StringComparer.Ordinal);
                var missing = srcFields.Select(n => (string)n!["name"]!).Where(n => !dstNames.Contains(n)).ToList();
                return (JsonNode)new JsonObject
                {
                    ["schedule_id"] = copied.Id.Value, ["name"] = copied.Name, ["source"] = new JsonObject
                    {
                        ["file"] = Path.GetFileName(src), ["sha256"] = srcSha, ["schedule"] = name, ["field_count"] = srcFields.Count,
                    },
                    ["field_count"] = dstFields.Count, ["calculated_count"] = dstFields.Count(n => (bool)n!["calculated"]!),
                    ["missing_fields"] = new JsonArray(missing.Select(x => (JsonNode)x).ToArray()),
                    ["copied_element_count"] = ids.Count,
                };
            });
        }
        finally
        {
            if (opened) sdoc.Close(false);
        }
    }

    private static string Sha256(string p)
    {
        using var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs)).ToLowerInvariant();
    }
}
