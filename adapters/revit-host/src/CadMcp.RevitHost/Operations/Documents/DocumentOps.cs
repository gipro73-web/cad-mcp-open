using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using CadMcp.Host.Core;

namespace CadMcp.RevitHost;

/// <summary>
/// Documents (STABILIZATION-01 S3 domain module): open documents, element facts, the ownership report and document-level
/// settings — doc.list, element.get, doc.ownership_report (read); doc.save, doc.set_project_info (Project Information is a
/// document singleton), doc.set_decimal_symbol. Formerly in Ops, OpsDoc21 and OpsDoc22.
/// </summary>
internal static class DocumentOps
{
    public static readonly Dictionary<string, Func<OpContext, JsonNode>> Table = new(StringComparer.Ordinal)
    {
        ["doc.set_project_info"] = SetProjectInfo,
        ["doc.list"] = DocList,
        ["element.get"] = ElementGet,
        ["doc.save"] = DocSave,
        ["doc.set_decimal_symbol"] = SetDecimalSymbol,
        ["doc.ownership_report"] = OwnershipReport,
    };

    /// <summary>Project Information is a document singleton (not host-owned); writes need an approved scope listing this op.</summary>
    private static JsonNode SetProjectInfo(OpContext ctx)
    {
        var spec = Json.Obj(ctx.Args, "params", true);
        var pi = ctx.Doc.ProjectInformation ?? throw new HostError(ErrorCodes.NotFound, "Document has no Project Information.");
        ctx.AllowNonOwnedChange(pi);
        return ctx.Tx("set project info", () => (JsonNode)new JsonObject { ["element_id"] = pi.Id.Value, ["parameters"] = Params.SetAll(pi, spec) });
    }

    private static JsonNode DocList(OpContext ctx)
    {
        var active = ctx.App.ActiveUIDocument?.Document;
        var arr = new JsonArray();
        foreach (Document d in ctx.App.Application.Documents)
        {
            if (d.IsLinked) continue;
            arr.Add(new JsonObject
            {
                ["document_id"] = DocumentTargetGuard.GetOrCreateToken(d),
                ["title"] = d.Title,
                ["path"] = d.PathName,
                ["creation_guid"] = d.CreationGUID.ToString("D"),
                ["fingerprint"] = DocumentTargetGuard.Fingerprint(d),
                ["is_active"] = active != null && d.Equals(active),
                ["is_modified"] = d.IsModified,
                ["is_workshared"] = d.IsWorkshared,
                ["is_family"] = d.IsFamilyDocument,
            });
        }
        return new JsonObject { ["documents"] = arr };
    }

    private static JsonNode ElementGet(OpContext ctx)
    {
        var ids = ctx.Args["ids"] as JsonArray ?? throw new HostError(ErrorCodes.BadRequest, "'ids' array is required.");
        var names = (ctx.Args["parameters"] as JsonArray)?.Select(x => (string)x!).ToList() ?? new List<string>();
        // the tool schema allows 200 ids; a longer list is refused, never cut silently (AUD-032, S4)
        if (ids.Count > 200) throw new HostError(ErrorCodes.BadRequest, $"element.get reads at most 200 ids per call ({ids.Count} given).");
        var arr = new JsonArray();
        foreach (var idNode in ids)
        {
            var e = ctx.Doc.GetElement(Resolve.Id(idNode!.GetValue<long>()));
            if (e == null) { arr.Add(new JsonObject { ["id"] = idNode.GetValue<long>(), ["exists"] = false }); continue; }
            var t = ctx.Doc.GetElement(e.GetTypeId()) as ElementType;
            var o = new JsonObject
            {
                ["id"] = e.Id.Value, ["exists"] = true, ["unique_id"] = e.UniqueId, ["category"] = e.Category?.Name,
                ["class"] = e.GetType().Name, ["name"] = e.Name,
                ["type_id"] = t?.Id.Value, ["family"] = t == null ? null : Resolve.FamilyName(t), ["type"] = t?.Name,
                ["ownership"] = Ownership.Read(e),
            };
            if (e.Location is LocationPoint lp) o["location_mm"] = Units.PointJson(lp.Point);
            var bb = e.get_BoundingBox(null);
            if (bb != null) o["bbox_mm"] = new JsonObject { ["min"] = Units.PointJson(bb.Min), ["max"] = Units.PointJson(bb.Max) };
            var ps = new JsonObject();
            foreach (var n in names)
            {
                var m = e.GetParameters(n);
                ps[n] = m.Count == 1 ? Params.Read(m[0]) : new JsonObject { ["matches"] = m.Count };
            }
            o["parameters"] = ps;
            if ((bool?)ctx.Args["list_writable_parameters"] == true)
            {
                var wl = new JsonArray();
                foreach (Parameter pp in e.Parameters)
                    if (!pp.IsReadOnly) wl.Add(new JsonObject { ["name"] = pp.Definition?.Name, ["storage"] = pp.StorageType.ToString(), ["display"] = pp.AsValueString() ?? pp.AsString() });
                o["writable_parameters"] = wl;
            }
            arr.Add(o);
        }
        return new JsonObject { ["elements"] = arr };
    }

    private static JsonNode DocSave(OpContext ctx)
    {
        var d = ctx.Doc;
        if (string.IsNullOrEmpty(d.PathName)) throw new HostError(ErrorCodes.Unsupported, "Document has no path; save-as is not supported in v0.");
        var before = d.IsModified;
        ctx.Effects.BeginExternal("save");          // a failed save is unproven, never "rolled back" (AUD-006)
        d.Save();
        ctx.Effects.EndExternal("save", applied: true);
        return new JsonObject { ["saved"] = true, ["was_modified"] = before, ["is_modified"] = d.IsModified };
    }

    /// <summary>Project decimal symbol (document-wide units setting, e.g. comma for Russian drawings). Scope must list this op.</summary>
    private static JsonNode SetDecimalSymbol(OpContext ctx)
    {
        var sym = Json.Str(ctx.Args, "symbol", true) switch
        {
            "comma" => DecimalSymbol.Comma, "dot" => DecimalSymbol.Dot,
            _ => throw new HostError(ErrorCodes.BadRequest, "symbol must be comma | dot."),
        };
        if (ctx.Doc.ProjectInformation is { } pi) ctx.AllowNonOwnedChange(pi);   // document units live with project settings
        return ctx.Tx("set decimal symbol", () =>
        {
            var u = ctx.Doc.GetUnits();
            var before = u.DecimalSymbol.ToString();
            u.DecimalSymbol = sym;
            ctx.Doc.SetUnits(u);
            return (JsonNode)new JsonObject { ["before"] = before, ["after"] = ctx.Doc.GetUnits().DecimalSymbol.ToString() };
        });
    }

    /// <summary>Owned elements with role, creating request and whether their state still matches the host digest (IA-05).</summary>
    private static JsonNode OwnershipReport(OpContext ctx)
    {
        var rows = new JsonArray();
        var edited = 0;
        var kinds = new Dictionary<string, int>(StringComparer.Ordinal) { ["verified"] = 0, ["copied"] = 0, ["legacy"] = 0 };
        var pass = new DigestContext(ctx.Doc);   // S4: one scan and one map read for the whole report
        foreach (var e in pass.Owned)
        {
            var st = Ownership.Read(e, pass);
            if (st == null || (string?)st["owner"] != Ownership.Owner) continue;
            var ok = (bool?)st["digest_matches"] == true;
            var stamp = (string?)st["stamp"] ?? "legacy";
            kinds[stamp] = kinds.GetValueOrDefault(stamp) + 1;
            if (!ok && stamp == "verified") edited++;
            rows.Add(new JsonObject
            {
                ["id"] = e.Id.Value, ["class"] = e.GetType().Name, ["category"] = e.Category?.Name, ["name"] = e.Name,
                ["role"] = (string?)st["role"], ["request_id"] = (string?)st["request_id"], ["stamp"] = stamp, ["digest_matches"] = ok,
            });
        }
        // S2 (ADR-S2-3): "owned" = created by the host (verified stamp); copied and legacy stamps are listed apart
        return new JsonObject
        {
            ["digest_version"] = Ownership.DigestVersion, ["stamp_version"] = Ownership.StampVersion,
            ["owned"] = kinds["verified"], ["manually_edited"] = edited, ["copied_stamps"] = kinds["copied"], ["legacy_stamps"] = kinds["legacy"],
            ["stamped"] = rows.Count, ["elements"] = rows,
        };
    }
}
