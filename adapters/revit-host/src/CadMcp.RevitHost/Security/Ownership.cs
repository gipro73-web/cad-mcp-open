using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using Autodesk.Revit.DB.Structure;
using CadMcp.Host.Core;

namespace CadMcp.RevitHost;

/// <summary>
/// Ownership stamp in Extensible Storage (vendor-write, public-read): provenance of host-created elements and evidence for
/// in-doubt reconciliation. Without a task area in the write scope, host operations modify only elements the host created
/// (verified stamp) whose controlled-state digest still matches the value recorded by the host (a manual edit by the
/// engineer changes the digest and blocks the operation). With a task area, OpContext.RequireModifiable also admits the
/// elements inside it, whoever created them (ADR-S2-3).
///
/// STABILIZATION-01 S2 (S1-L4, owner decision 04.12.2026): the stamp is bound to the element's UniqueId (stamp v4,
/// "v4|UniqueId|digest", Host.Core OwnershipStamp). A stamp copied with an element (copy / paste, also to the same place)
/// is not ownership and not evidence of a request's result; a legacy stamp (v3 and older, no element identity) is
/// protected like a manual edit. Neither is ever refreshed (no laundering).
///
/// Audit IA-05: the digest covers not only type, location and writable parameters but the state an engineer edits
/// without touching parameters — dimension line / text / leader positions and value overrides, tag heads and leaders,
/// spot elevations, multi-rebar annotation parts, view graphics (category and filter overrides, hidden categories,
/// owned elements hidden in the view, crop, range, detail level), schedule configuration (fields, filters, sort/group,
/// itemization), rebar centreline geometry and layout, grid heads and view-specific extents, viewport and schedule
/// placement on sheets. An owned element whose owned type was edited is protected as well.
/// </summary>
internal static class Ownership
{
    public static readonly Guid SchemaGuid = new("6f0c2a8e-3b1d-4c61-9a57-cad0c0de0002");
    public const string Owner = "cad-mcp-core/revit-host";
    // v3 (B2.2, 27.11.2026): every collection in the digest is sorted by element id and coordinates are rounded to 1e-6 ft
    // (0.0003 mm). v2 enumerated categories, filters and hidden elements in Revit's order, which changes between sessions:
    // after save + reopen every owned view looked manually edited (b22-13, no edit made). v2 stamps now read as edited
    // (the safe direction); all documents stamped with v2 are disposable fixtures.
    public const string DigestVersion = "3";
    /// <summary>Format of the stored stamp (S2): identity-bound v4.</summary>
    public const string StampVersion = OwnershipStamp.Version;

    private static Schema GetSchema() =>
        StorageSchemas.GetOrCreate(SchemaGuid, "CadMcpOwnershipV1", "Owner", "RequestId", "Role", "CreatedUtc", "Digest");

    /// <summary>Must run inside a transaction.</summary>
    public static void Stamp(Element e, string requestId, string role)
    {
        var schema = GetSchema();
        var ent = new Entity(schema);
        ent.Set("Owner", Owner);
        ent.Set("RequestId", requestId);
        ent.Set("Role", role);
        ent.Set("CreatedUtc", DateTime.UtcNow.ToString("o"));
        ent.Set("Digest", OwnershipStamp.Format(e.UniqueId, Digest(e)));
        e.SetEntity(ent);
    }

    /// <summary>Must run inside a transaction, after the host's own modification. Only a verified stamp (this very element)
    /// is refreshed: a copied or legacy stamp stays unverified.</summary>
    public static void Refresh(Element e, DigestContext? pass = null)
    {
        var schema = GetSchema();
        var ent = e.GetEntity(schema);
        if (!ent.IsValid()) return;
        if (Kind(ent, e) != StampKind.Verified) return;
        ent.Set("Digest", OwnershipStamp.Format(e.UniqueId, Digest(e, pass ?? new DigestContext(e.Document))));
        e.SetEntity(ent);
    }

    private static StampKind Kind(Entity ent, Element e) =>
        OwnershipStamp.Classify(ent.Get<string>("Owner"), ent.Get<string>("Digest"), Owner, e.UniqueId);

    /// <summary>What the element's stamp proves (None when it has no host stamp).</summary>
    public static StampKind Kind(Element e)
    {
        var schema = Schema.Lookup(SchemaGuid);
        if (schema == null) return StampKind.None;
        var ent = e.GetEntity(schema);
        return ent.IsValid() ? Kind(ent, e) : StampKind.None;
    }

    /// <summary>Created by the host: a stamp bound to this very element. A copied or legacy stamp is not enough (S1-L4).</summary>
    public static bool IsHostCreated(Element e) => Kind(e) == StampKind.Verified;

    /// <summary>The element carries a host stamp of any kind (what <c>Read(e) != null</c> tells, without the digest).</summary>
    public static bool HasStamp(Element e) => Schema.Lookup(SchemaGuid) is { } schema && e.GetEntity(schema).IsValid();

    public static JsonObject? Read(Element e, DigestContext? pass = null)
    {
        var schema = Schema.Lookup(SchemaGuid);
        if (schema == null) return null;
        var ent = e.GetEntity(schema);
        if (!ent.IsValid()) return null;
        var kind = Kind(ent, e);
        return new JsonObject
        {
            ["owner"] = ent.Get<string>("Owner"),
            ["request_id"] = ent.Get<string>("RequestId"),
            ["role"] = ent.Get<string>("Role"),
            ["created_utc"] = ent.Get<string>("CreatedUtc"),
            // verified (this element) | copied (stamp of another element) | legacy (before S2, no identity) | none
            ["stamp"] = OwnershipStamp.Name(kind),
            // only a verified stamp can match: copied and legacy stamps always read as changed (protected); their digest
            // is not computed (S4: OwnershipStamp.Matches is false for them whatever the digest)
            ["digest_matches"] = kind == StampKind.Verified
                && OwnershipStamp.Matches(kind, ent.Get<string>("Digest"), Digest(e, pass ?? new DigestContext(e.Document))),
        };
    }

    public static IEnumerable<Element> OwnedElements(Document doc)
    {
        if (Schema.Lookup(SchemaGuid) == null) return Enumerable.Empty<Element>();
        PerfCounters.Count("scan.owned_elements");   // S4: two collectors over the whole document
        var filter = new ExtensibleStorageFilter(SchemaGuid);
        return new FilteredElementCollector(doc).WherePasses(filter).WhereElementIsNotElementType().ToElements()
            .Concat(new FilteredElementCollector(doc).WherePasses(filter).WhereElementIsElementType().ToElements());
    }

    /// <summary>Owned element id -> digest matches (one pass; used before/after every host transaction).</summary>
    public static Dictionary<long, bool> Snapshot(Document doc) => Snapshot(new DigestContext(doc));

    /// <summary>One pass lists the stamped elements once and reads the tag-parameter map at most once (S4, AUD-009); the
    /// caller may digest more elements with <paramref name="pass"/> while the document state is unchanged.</summary>
    public static Dictionary<long, bool> Snapshot(DigestContext pass)
    {
        using var perf = PerfCounters.Time("ownership.snapshot");
        var d = new Dictionary<long, bool>();
        foreach (var e in pass.Owned)
        {
            var st = Read(e, pass);
            if (st != null && (string?)st["owner"] == Owner) d[e.Id.Value] = (bool?)st["digest_matches"] == true;
        }
        return d;
    }

    /// <summary>Ids of host-owned elements whose controlled state no longer matches the stored digest.</summary>
    public static HashSet<long> ManuallyEdited(Document doc) => Snapshot(doc).Where(kv => !kv.Value).Select(kv => kv.Key).ToHashSet();

    /// <summary>Elements carrying a request's stamp (reconciliation of an in-doubt receipt): only stamps bound to their own
    /// element prove what the request created; copied and legacy stamps are reported apart (S1-L4).</summary>
    public static StampedElements CreatedByRequest(Document doc, string requestId)
    {
        var schema = Schema.Lookup(SchemaGuid);
        if (schema == null) return StampedElements.None;
        var verified = new List<long>();
        var other = new List<long>();
        foreach (var e in OwnedElements(doc))
        {
            var ent = e.GetEntity(schema);
            if (!ent.IsValid() || ent.Get<string>("RequestId") != requestId) continue;
            var k = Kind(ent, e);
            if (k == StampKind.Verified) verified.Add(e.Id.Value);
            else if (k != StampKind.None) other.Add(e.Id.Value);
        }
        return new StampedElements(verified, other);
    }

    /// <summary>Host-stamped and changed since the host last wrote it (a manual edit the automation must keep); copied and
    /// legacy stamps count as changed.</summary>
    public static bool EditedByUser(Element e, DigestContext? pass = null) => EditedByUser(Read(e, pass));

    /// <summary><see cref="EditedByUser(Element, DigestContext?)"/> from a stamp already read.</summary>
    public static bool EditedByUser(JsonObject? st) =>
        st is not null && (string?)st["owner"] == Owner && (bool?)st["digest_matches"] != true;

    /// <summary>Refuse unless the element (and its type, if host-owned) was created by the host and not edited since. Host
    /// operations call OpContext.RequireModifiable, which also admits the task area of the write scope.</summary>
    public static void RequireOwnedUnedited(Element e, string what)
    {
        var st = Read(e);
        if (st == null || (string?)st["owner"] != Owner)
            throw new HostError(ErrorCodes.NotOwned, $"{what} {e.Id.Value} was not created by the host; it is protected.",
                new JsonObject { ["element_id"] = e.Id.Value });
        if ((string?)st["stamp"] == "copied")
            throw new HostError(ErrorCodes.NotOwned,
                $"{what} {e.Id.Value} carries a host stamp copied from another element; a copy is not host-owned and is protected.",
                new JsonObject { ["element_id"] = e.Id.Value, ["stamp"] = "copied" });
        if ((string?)st["stamp"] == "legacy")
            throw new HostError(ErrorCodes.ManualEditDetected,
                $"{what} {e.Id.Value} carries a host stamp written before S2 without element identity (a copy cannot be told apart); it is protected.",
                new JsonObject { ["element_id"] = e.Id.Value, ["stamp"] = "legacy" });
        if ((bool?)st["digest_matches"] != true)
            throw new HostError(ErrorCodes.ManualEditDetected,
                $"{what} {e.Id.Value} changed since the host last wrote it (manual edit); it is protected.",
                new JsonObject { ["element_id"] = e.Id.Value });
        if (e is not ElementType && e.Document.GetElement(e.GetTypeId()) is ElementType t && Read(t) is { } ts
            && (string?)ts["owner"] == Owner && (bool?)ts["digest_matches"] != true)
            throw new HostError(ErrorCodes.ManualEditDetected,
                $"{what} {e.Id.Value}: its type {t.Id.Value} changed since the host last wrote it (manual edit of the type); protected.",
                new JsonObject { ["element_id"] = e.Id.Value, ["type_id"] = t.Id.Value });
    }

    /// <summary>Digest of the user-controllable state (version 3, audit IA-05). A single digest reads its own pass state;
    /// loops pass one <see cref="DigestContext"/> (S4).</summary>
    public static string Digest(Element e) => Digest(e, new DigestContext(e.Document));

    public static string Digest(Element e, DigestContext pass)
    {
        using var perf = PerfCounters.Time("ownership.digest");
        var sb = new StringBuilder("v").Append(DigestVersion).Append('|');
        sb.Append(e.GetTypeId().Value).Append('|');
        switch (e.Location)
        {
            case LocationPoint lp:
                P(sb, lp.Point);
                try { sb.Append(',').Append(R(lp.Rotation)); } catch { }
                break;
            case LocationCurve lc:
                P(sb, lc.Curve.GetEndPoint(0)); sb.Append(';'); P(sb, lc.Curve.GetEndPoint(1));
                break;
        }
        var parts = new List<string>();
        // KR-06 tag parameters: derived values recomputed from native ones by the host (TagParamCompute.cs) are not
        // user-controlled state on REBAR and BAR TYPES; a recomputation must not look like a manual edit. Elements of other
        // categories bound to the same GUID (e.g. ADSK_Количество on floors) keep the parameter in their digest.
        var derived = TagParamMap.IsRebarElement(e) ? pass.Derived : NoGuids;
        foreach (Parameter p in e.Parameters)
        {
            if (p.IsReadOnly || !p.HasValue) continue;
            if (derived.Count > 0 && p.IsShared && derived.Contains(p.GUID)) continue;
            var key = p.Definition?.Name + "#" + p.Id.Value;
            string val = p.StorageType switch
            {
                StorageType.Double => R(p.AsDouble()),
                StorageType.Integer => p.AsInteger().ToString(),
                StorageType.String => p.AsString() ?? "",
                StorageType.ElementId => p.AsElementId().Value.ToString(),
                _ => "",
            };
            parts.Add(key + "=" + val);
        }
        parts.Sort(StringComparer.Ordinal);
        sb.Append('|').Append(string.Join(";", parts));
        sb.Append('|');
        try { Extra(e, sb, pass); } catch (Exception ex) { sb.Append("extra-error:").Append(ex.GetType().Name); }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    private static readonly HashSet<Guid> NoGuids = new();

    // ------------------------------------------------------------------ state outside parameters
    private static void Extra(Element e, StringBuilder sb, DigestContext pass)
    {
        var doc = e.Document;
        switch (e)
        {
            case SpotDimension sd:
                DimensionState(sd, sb);
                break;
            case Dimension d:
                DimensionState(d, sb);
                break;
            case IndependentTag tag:
                TagState(tag, sb);
                break;
            case MultiReferenceAnnotation mra:
                sb.Append("mra:");
                if (doc.GetElement(mra.DimensionId) is Dimension md) DimensionState(md, sb);
                if (doc.GetElement(mra.TagId) is IndependentTag mt) TagState(mt, sb);
                break;
            case Rebar rb:
                sb.Append("rebar:").Append(rb.LayoutRule).Append(',').Append(rb.NumberOfBarPositions).Append(',')
                  .Append(R(rb.MaxSpacing)).Append(';');   // layout extent: first + last positions below
                foreach (var c in rb.GetCenterlineCurves(false, false, false, MultiplanarOption.IncludeOnlyPlanarCurves, 0))
                {
                    P(sb, c.GetEndPoint(0)); sb.Append('>'); P(sb, c.GetEndPoint(1)); sb.Append(';');
                }
                if (rb.NumberOfBarPositions > 1)
                {
                    var last = rb.GetCenterlineCurves(false, false, false, MultiplanarOption.IncludeOnlyPlanarCurves, rb.NumberOfBarPositions - 1);
                    foreach (var c in last) { P(sb, c.GetEndPoint(0)); sb.Append('>'); P(sb, c.GetEndPoint(1)); sb.Append(';'); }
                }
                break;
            case Grid g:
                sb.Append("grid:");
                foreach (var v in pass.OwnedPlanViewsById)
                {
                    try
                    {
                        sb.Append(v.Id.Value).Append(':').Append(g.IsBubbleVisibleInView(DatumEnds.End0, v) ? 1 : 0)
                          .Append(g.IsBubbleVisibleInView(DatumEnds.End1, v) ? 1 : 0).Append(g.IsHidden(v) ? "h" : "");
                        foreach (var c in g.GetCurvesInView(DatumExtentType.ViewSpecific, v)) { P(sb, c.GetEndPoint(0)); sb.Append('>'); P(sb, c.GetEndPoint(1)); }
                        sb.Append(';');
                    }
                    catch { }
                }
                break;
            case Viewport vp:
                sb.Append("vp:"); P(sb, vp.GetBoxCenter()); sb.Append(',').Append(vp.GetTypeId().Value);
                break;
            case ScheduleSheetInstance si:
                sb.Append("ssi:"); P(sb, si.Point);
                break;
            case ViewSchedule vs when !vs.IsTemplate:
                ScheduleState(vs, sb);
                break;
            case View v when !v.IsTemplate:
                ViewState(v, sb, pass);
                break;
        }
    }

    private static void DimensionState(Dimension d, StringBuilder sb)
    {
        sb.Append("dim:");
        try { if (d.Curve is Line ln) { P(sb, ln.Origin); sb.Append('/'); P(sb, ln.Direction); } } catch { }
        if (d.NumberOfSegments == 0)
        {
            try { sb.Append(";o="); P(sb, d.Origin); } catch { }
            try { if (d.IsTextPositionAdjustable()) { sb.Append(";t="); P(sb, d.TextPosition); } } catch { }
            try { if (d.HasLeader) { sb.Append(";l="); P(sb, d.LeaderEndPosition); } } catch { }
            sb.Append(";ov=").Append(d.ValueOverride).Append('|').Append(d.Prefix).Append('|').Append(d.Suffix).Append('|').Append(d.Above).Append('|').Append(d.Below);
        }
        else
        {
            foreach (DimensionSegment s in d.Segments)
            {
                sb.Append(";s:");
                try { P(sb, s.Origin); } catch { }
                try { if (s.IsTextPositionAdjustable()) { sb.Append(",t="); P(sb, s.TextPosition); } } catch { }
                try { sb.Append(",l="); P(sb, s.LeaderEndPosition); } catch { }
                sb.Append(",ov=").Append(s.ValueOverride).Append('|').Append(s.Prefix).Append('|').Append(s.Suffix).Append('|').Append(s.Above).Append('|').Append(s.Below);
            }
        }
    }

    private static void TagState(IndependentTag tag, StringBuilder sb)
    {
        sb.Append("tag:");
        try { P(sb, tag.TagHeadPosition); } catch { }
        sb.Append(',').Append(tag.HasLeader ? 1 : 0).Append(',').Append(tag.TagOrientation);
        try { sb.Append(',').Append(tag.LeaderEndCondition); } catch { }
        try
        {
            foreach (var r in tag.GetTaggedReferences())
            {
                try { if (tag.HasLeader && tag.LeaderEndCondition == LeaderEndCondition.Free) { sb.Append(";e="); P(sb, tag.GetLeaderEnd(r)); } } catch { }
                try { if (tag.HasLeaderElbow(r)) { sb.Append(";k="); P(sb, tag.GetLeaderElbow(r)); } } catch { }
            }
        }
        catch { }
    }

    private static void ScheduleState(ViewSchedule vs, StringBuilder sb)
    {
        var d = vs.Definition;
        sb.Append("sched:").Append(d.IsItemized ? 1 : 0).Append(d.ShowHeaders ? 1 : 0).Append(d.ShowTitle ? 1 : 0).Append(';');
        for (var i = 0; i < d.GetFieldCount(); i++)
        {
            var f = d.GetField(i);
            sb.Append("f:").Append(f.GetName()).Append(',').Append(f.IsHidden ? 1 : 0).Append(',').Append(f.ColumnHeading).Append(';');
        }
        foreach (var f in d.GetFilters())
        {
            sb.Append("q:").Append(f.FieldId.IntegerValue).Append(',').Append(f.FilterType).Append(',');
            sb.Append(f.IsStringValue ? f.GetStringValue() : f.IsDoubleValue ? R(f.GetDoubleValue()) : f.IsIntegerValue ? f.GetIntegerValue().ToString() : "").Append(';');
        }
        foreach (var s in d.GetSortGroupFields())
            sb.Append("o:").Append(s.FieldId.IntegerValue).Append(',').Append(s.SortOrder).Append(',').Append(s.ShowHeader ? 1 : 0).Append(s.ShowFooter ? 1 : 0).Append(';');
    }

    private static readonly BuiltInCategory[] SubcategoryParents =
    {
        BuiltInCategory.OST_StructuralFoundation, BuiltInCategory.OST_Rebar, BuiltInCategory.OST_Grids, BuiltInCategory.OST_Dimensions,
        BuiltInCategory.OST_Sections, BuiltInCategory.OST_Levels, BuiltInCategory.OST_GenericModel,
    };

    private static void ViewState(View v, StringBuilder sb, DigestContext pass)
    {
        var doc = v.Document;
        sb.Append("view:").Append(v.Scale).Append(',').Append(v.DetailLevel).Append(',').Append(v.ViewTemplateId.Value).Append(';');
        try
        {
            sb.Append(v.CropBoxActive ? 1 : 0).Append(v.CropBoxVisible ? 1 : 0).Append(',');
            var cb = v.CropBox; P(sb, cb.Min); sb.Append('/'); P(sb, cb.Max); sb.Append('/'); P(sb, cb.Transform.Origin); sb.Append(';');
        }
        catch { }
        if (v is ViewPlan vp)
        {
            try
            {
                var vr = vp.GetViewRange();
                foreach (var pl in new[] { PlanViewPlane.TopClipPlane, PlanViewPlane.CutPlane, PlanViewPlane.BottomClipPlane, PlanViewPlane.ViewDepthPlane })
                    sb.Append(vr.GetLevelId(pl).Value).Append('@').Append(R(vr.GetOffset(pl))).Append(',');
                sb.Append(';');
            }
            catch { }
        }
        if (v.ViewTemplateId == ElementId.InvalidElementId)
        {
            var cats = new List<Category>();
            foreach (Category c in doc.Settings.Categories)
            {
                if (c.CategoryType != CategoryType.Model && c.CategoryType != CategoryType.Annotation) continue;
                cats.Add(c);
                if (SubcategoryParents.Any(b => c.Id.Value == (long)b))
                    foreach (Category sc in c.SubCategories) cats.Add(sc);
            }
            foreach (var c in cats.OrderBy(x => x.Id.Value)) CategoryState(v, c, sb);
        }
        try
        {
            foreach (var fid in v.GetFilters().OrderBy(x => x.Value))
            {
                sb.Append("flt:").Append(fid.Value).Append(',').Append(v.GetFilterVisibility(fid) ? 1 : 0).Append(',');
                Overrides(v.GetFilterOverrides(fid), sb); sb.Append(';');
            }
        }
        catch { }
        sb.Append("hid:");
        foreach (var e in pass.OwnedHideableById)
        {
            try { if (e.IsHidden(v)) sb.Append(e.Id.Value).Append(','); } catch { }
        }
    }

    private static void CategoryState(View v, Category c, StringBuilder sb)
    {
        try
        {
            var hidden = v.CanCategoryBeHidden(c.Id) && v.GetCategoryHidden(c.Id);
            var o = v.GetCategoryOverrides(c.Id);
            var s = new StringBuilder();
            Overrides(o, s);
            var key = s.ToString();
            if (!hidden && key == EmptyOverrides) return;         // default state contributes nothing (stable, compact)
            sb.Append("c").Append(c.Id.Value).Append(hidden ? "h" : "").Append(':').Append(key).Append(';');
        }
        catch { }
    }

    private static readonly string EmptyOverrides = OverridesKey(new OverrideGraphicSettings());

    private static string OverridesKey(OverrideGraphicSettings o) { var s = new StringBuilder(); Overrides(o, s); return s.ToString(); }

    private static void Overrides(OverrideGraphicSettings o, StringBuilder sb)
    {
        sb.Append(o.ProjectionLineWeight).Append(',').Append(o.CutLineWeight).Append(',')
          .Append(C(o.ProjectionLineColor)).Append(',').Append(C(o.CutLineColor)).Append(',')
          .Append(o.Halftone ? 1 : 0).Append(',').Append(o.DetailLevel).Append(',')
          .Append(o.ProjectionLinePatternId.Value).Append(',').Append(o.CutLinePatternId.Value).Append(',')
          .Append(o.IsCutForegroundPatternVisible ? 1 : 0).Append(o.IsSurfaceForegroundPatternVisible ? 1 : 0).Append(',').Append(o.Transparency);
    }

    private static string C(Color c) => c.IsValid ? $"{c.Red}.{c.Green}.{c.Blue}" : "-";

    private static void P(StringBuilder sb, XYZ p) => sb.Append(R(p.X)).Append(',').Append(R(p.Y)).Append(',').Append(R(p.Z));

    private static string R(double v) => Math.Round(v, 6).ToString("R", System.Globalization.CultureInfo.InvariantCulture);
}
