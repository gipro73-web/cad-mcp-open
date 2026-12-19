using Autodesk.Revit.DB;

namespace CadMcp.RevitHost;

/// <summary>
/// View access shared by the view, annotation and sheet operations (STABILIZATION-01 S3, AUD-024: was three private
/// copies in OpsDoc, OpsDoc21 and OpsDoc22; the OpsDoc one with the optional key is kept, the others were identical to
/// its default).
/// </summary>
internal static class ViewHelpers
{
    /// <summary>The view named by <paramref name="key"/>, refused unless the request may modify it (ADR-S2-3).</summary>
    internal static View OwnedView(OpContext ctx, string key = "view_id")
    {
        var v = Resolve.Element<View>(ctx.Doc, Json.Long(ctx.Args, key, true), "View");
        ctx.RequireModifiable(v, "View");
        return v;
    }
}
