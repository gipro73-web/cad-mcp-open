using Autodesk.Revit.DB;

namespace CadMcp.RevitHost;

/// <summary>Schedule table helpers shared by the schedule operations (STABILIZATION-01 S3, AUD-024: was OpsDoc21.BodyRows
/// and an identical OpsKr.OpsDoc22Rows).</summary>
internal static class ScheduleHelpers
{
    /// <summary>Displayed body rows, cells joined by U+001F: compared before and after a change to prove that no row
    /// was lost or altered.</summary>
    internal static List<string> BodyRows(ViewSchedule s)
    {
        var body = s.GetTableData().GetSectionData(SectionType.Body);
        var rows = new List<string>();
        for (var r = 0; r < body.NumberOfRows; r++)
            rows.Add(string.Join("\u001f", Enumerable.Range(0, body.NumberOfColumns).Select(c => s.GetCellText(SectionType.Body, r, c))));
        return rows;
    }
}
