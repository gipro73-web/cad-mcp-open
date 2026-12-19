using System.Text.Json.Nodes;
using CadMcp.Validation.Pdf.Core;
using CadMcp.Validation.TagParams;

namespace CadMcp.Validation.Pdf.Rules;

/// <summary>
/// Full native C# tag-parameters validator composing <see cref="TagParamsValidator"/>
/// with live PDF extraction (<c>DRAWING_TEXT</c> words/lines + multi-page <c>DRAWING_LAYOUT</c>
/// <c>PDF-008..PDF-011</c>). Preserves pre-extracted <c>wordsLines</c> / <c>printRules</c> inputs
/// and never alters the release gate semantics.
/// </summary>
public static class TagParamsPdfValidator
{
    public static JsonObject Check(
        JsonObject data,
        JsonObject? profile = null,
        JsonObject? baseline = null,
        string? pdf = null,
        string? sheet = null,
        JsonArray? expectOther = null,
        TagParamsValidator.WordsLinesInput? wordsLines = null,
        JsonArray? printRules = null,
        JsonObject? scheduleReport = null)
    {
        InspectedPdfDocument? inspected = null;
        if (!string.IsNullOrWhiteSpace(pdf) && (wordsLines is null || printRules is null))
        {
            inspected = PdfDocumentInspector.InspectFile(pdf);
        }

        if (wordsLines is null && inspected is not null)
        {
            wordsLines = inspected.ExtractWordsAndLines();
        }

        if (printRules is null && inspected is not null)
        {
            printRules = new JsonArray();
            for (var pno = 0; pno < inspected.Pages.Count; pno++)
            {
                var pageRules = PrintChecksValidator.PrintQualityRules(inspected.Pages[pno], profile);
                foreach (var r in pageRules)
                {
                    r["page"] = pno;
                    printRules.Add(r);
                }
            }
        }

        return TagParamsValidator.Check(
            data,
            profile,
            baseline,
            pdf,
            sheet,
            expectOther,
            wordsLines,
            printRules,
            scheduleReport);
    }
}
