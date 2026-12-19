using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CadMcp.Host.Core.Collector;
using CadMcp.Validation.Common;
using CadMcp.Validation.Footing;
using CadMcp.Validation.Geometry;
using CadMcp.Validation.Pdf.Core;
using CadMcp.Validation.Pdf.Rules;
using CadMcp.Validation.Rebar;
using CadMcp.Validation.TagParams;
using CadMcp.Validation.Vrs;

namespace CadMcp.Server;

/// <summary>
/// Minimal Python-free CLI entry point for DM-03 independent engineering validators
/// (<c>CadMcp.Server validate &lt;subcommand&gt; ...</c>). Imports ONLY <c>CadMcp.Validation.*</c>
/// (never <c>CadMcp.Engineering</c>) and does not expose any new MCP tools or start Revit/MCP.
/// Exit codes: <c>0</c> = valid / PASS (for <c>pdf-compare</c>, <c>pen-widths</c>, <c>trim-inventory</c>: command completed
/// and emitted a report; exit 0 for <c>pdf-compare</c> does NOT mean drawings are identical or approved),
/// <c>1</c> = non-PASS report produced (FAIL/UNKNOWN/INCOMPLETE/UNSUPPORTED),
/// <c>2</c> = CLI usage or unreadable/malformed/unsupported input error (including multi-page PDF in <c>pdf-compare</c>).
/// </summary>
internal static class ValidateCli
{
    private const string Usage =
        "Usage:\n" +
        "  CadMcp.Server validate geometry --mesh <json> --bars <json> [--out <path>]\n" +
        "  CadMcp.Server validate kzh-footing --input <json> --profile <json> --snapshot <json> [--revised] [--out <path>]\n" +
        "  CadMcp.Server validate kzh-drawing --input <json> --profile <json> --snapshot <json> --names <json> --width <mm> [--pdf-check <json> | --pdf <path>] [--out <path>]\n" +
        "  CadMcp.Server validate kzh-pad-footing --input <json> --profile <json> --snapshot <json> --inventory <json> --baseline <json> [--decisions <json>] [--out <path>]\n" +
        "  CadMcp.Server validate kzh-pad-footing-drawing --input <json> --profile <json> --snapshot <json> --inventory <json> --names <json> [--decisions <json>] [--pdf <path>] [--out <path>]\n" +
        "  CadMcp.Server validate rebar-assortment --before <json> --after <json> --profile <json> --target-class <cls> [--out <path>]\n" +
        "  CadMcp.Server validate vrs-completeness --profile <json> --mark <mark> (--snapshot <json> [--schedule <name>] | --bars <json> [--schedule-json <json>]) [--out <path>]\n" +
        "  CadMcp.Server validate vrs-assortment --profile <json> (--snapshot <json> --schedule <name> | --schedule-json <json>) [--out <path>]\n" +
        "  CadMcp.Server validate tag-params --snapshot <json> [--profile <json>] [--baseline <json>] [--sheet <str>] [--expect-other <json>] [--words-lines <json>] [--print-rules <json>] [--schedule-report <json>] [--pdf <path>] [--out <path>]\n" +
        "  CadMcp.Server validate print-checks --pdf <path> [--profile <json>] [--page <1-based>] [--out <path>]\n" +
        "  CadMcp.Server validate pen-widths --pdf <path> [--out <path>]\n" +
        "  CadMcp.Server validate pdf-compare --pdf-a <path> --pdf-b <path> [--run-a <id>] [--run-b <id>] [--out <path>]\n" +
        "  CadMcp.Server validate trim-inventory --in <json> --out <json> [--prefix <p>]";

    public static int Run(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.Error.WriteLine(Usage);
            return 0;
        }

        var subcommand = args[0];
        var rest = args[1..];

        try
        {
            return subcommand switch
            {
                "geometry" => RunGeometry(rest),
                "kzh-footing" => RunKzhFooting(rest),
                "kzh-drawing" => RunKzhDrawing(rest),
                "kzh-pad-footing" => RunKzhPadFooting(rest),
                "kzh-pad-footing-drawing" => RunKzhPadFootingDrawing(rest),
                "rebar-assortment" => RunRebarAssortment(rest),
                "vrs-completeness" => RunVrsCompleteness(rest),
                "vrs-assortment" => RunVrsAssortment(rest),
                "tag-params" => RunTagParams(rest),
                "print-checks" => RunPrintChecks(rest),
                "pen-widths" => RunPenWidths(rest),
                "pdf-compare" => RunPdfCompare(rest),
                "trim-inventory" => RunTrimInventory(rest),
                _ => FailUsage($"unknown validate subcommand: {subcommand}"),
            };
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or IOException or InvalidDataException or JsonException or FormatException)
        {
            Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}");
            return 2;
        }
    }

    private static int RunGeometry(string[] args)
    {
        var opts = ParseOptions(args, ["--mesh", "--bars", "--out"], []);
        var meshObj = ValidationJson.ParseObjectFile(RequireOption(opts, "--mesh"));
        var barsArr = ValidationJson.ParseArrayFile(RequireOption(opts, "--bars"));
        var mesh = new HostMesh(meshObj);

        var barChecks = new JsonArray();
        var segments = new List<BarSegment>();
        var allOk = true;
        var idx = 0;
        foreach (var b in barsArr.OfType<JsonObject>())
        {
            var setId = b["id"] ?? JsonValue.Create(idx);
            var p0 = Vec3.FromJsonArray(ValidationJson.RequireArray(b["p0"], "bar.p0"), "bar.p0");
            var p1 = Vec3.FromJsonArray(ValidationJson.RequireArray(b["p1"], "bar.p1"), "bar.p1");
            var radius = ValidationJson.GetOptionalDouble(b, "radius_mm")
                ?? (ValidationJson.RequireDouble(b["diameter_mm"], "bar.diameter_mm") / 2.0);
            var barIdx = (int)(ValidationJson.GetOptionalInt64(b, "index") ?? idx);

            var check = BarGeometry.BarCheck(mesh, p0, p1, radius);
            if (ValidationJson.GetOptionalBool(check, "supported") != true || ValidationJson.GetOptionalBool(check, "ok") != true)
                allOk = false;
            barChecks.Add(check);
            segments.Add(new BarSegment(ValidationJson.DeepClone(setId), barIdx, p0, p1, radius));
            idx++;
        }

        var pairwise = BarGeometry.Pairwise(segments);
        var clashes = (pairwise["clashes"] as JsonArray)?.Count ?? 0;
        var ok = allOk && clashes == 0;
        var report = new JsonObject
        {
            ["ok"] = ok,
            ["bars"] = barChecks,
            ["pairwise"] = pairwise,
        };
        EmitReport(report, opts);
        return ok ? 0 : 1;
    }

    private static int RunKzhFooting(string[] args)
    {
        var opts = ParseOptions(args, ["--input", "--profile", "--snapshot", "--out"], ["--revised"]);
        var inp = ValidationJson.ParseObjectFile(RequireOption(opts, "--input"));
        var profile = ValidationJson.ParseObjectFile(RequireOption(opts, "--profile"));
        var snap = ValidationJson.ParseObjectFile(RequireOption(opts, "--snapshot"));
        var revised = opts.ContainsKey("--revised");

        var report = KzhFootingValidator.Validate(inp, profile, snap, revised);
        EmitReport(report, opts);
        return ValidationJson.GetOptionalBool(report, "model_valid") == true ? 0 : 1;
    }

    private static int RunKzhDrawing(string[] args)
    {
        var opts = ParseOptions(args, ["--input", "--profile", "--snapshot", "--names", "--width", "--pdf-check", "--pdf", "--out"], []);
        var inp = ValidationJson.ParseObjectFile(RequireOption(opts, "--input"));
        var profile = ValidationJson.ParseObjectFile(RequireOption(opts, "--profile"));
        var snap = ValidationJson.ParseObjectFile(RequireOption(opts, "--snapshot"));
        var names = ParseInlineOrFileObject(RequireOption(opts, "--names"));
        var widthMm = double.Parse(RequireOption(opts, "--width"), CultureInfo.InvariantCulture);
        JsonObject? pdfCheck = null;
        if (opts.TryGetValue("--pdf-check", out var pcPath))
            pdfCheck = ValidationJson.ParseObjectFile(pcPath);
        else if (opts.TryGetValue("--pdf", out var pdfPath))
            pdfCheck = B1PdfCheckExtractor.Extract(pdfPath);

        var report = KzhDrawingValidator.Validate(inp, profile, snap, pdfCheck, names, widthMm);
        EmitReport(report, opts);
        return ValidationJson.GetOptionalBool(report, "model_valid") == true ? 0 : 1;
    }

    private static int RunKzhPadFooting(string[] args)
    {
        var opts = ParseOptions(args, ["--input", "--profile", "--snapshot", "--inventory", "--baseline", "--decisions", "--out"], []);
        var inp = ValidationJson.ParseObjectFile(RequireOption(opts, "--input"));
        var profile = ValidationJson.ParseObjectFile(RequireOption(opts, "--profile"));
        var snap = ValidationJson.ParseObjectFile(RequireOption(opts, "--snapshot"));
        var inv = ValidationJson.ParseObjectFile(RequireOption(opts, "--inventory"));
        var baseline = ValidationJson.ParseObjectFile(RequireOption(opts, "--baseline"));
        var decisions = opts.TryGetValue("--decisions", out var decPath) ? ValidationJson.ParseObjectFile(decPath) : null;

        var report = KzhPadFootingValidator.Validate(inp, profile, snap, inv, baseline, decisions);
        EmitReport(report, opts);
        return ValidationJson.GetOptionalBool(report, "model_valid") == true ? 0 : 1;
    }

    private static int RunKzhPadFootingDrawing(string[] args)
    {
        var opts = ParseOptions(args, ["--input", "--profile", "--snapshot", "--inventory", "--names", "--decisions", "--pdf", "--out"], []);
        var inp = ValidationJson.ParseObjectFile(RequireOption(opts, "--input"));
        var profile = ValidationJson.ParseObjectFile(RequireOption(opts, "--profile"));
        var snap = ValidationJson.ParseObjectFile(RequireOption(opts, "--snapshot"));
        var inv = ValidationJson.ParseObjectFile(RequireOption(opts, "--inventory"));
        var names = ParseInlineOrFileObject(RequireOption(opts, "--names"));
        var decisions = opts.TryGetValue("--decisions", out var decPath) ? ValidationJson.ParseObjectFile(decPath) : null;
        var pdfPath = opts.TryGetValue("--pdf", out var p) ? p : null;

        var report = PadFootingDrawingPdfValidator.Validate(inp, profile, snap, inv, pdfPath, names, decisions);
        EmitReport(report, opts);
        return ValidationJson.GetOptionalBool(report, "drawing_valid") == true ? 0 : 1;
    }

    private static int RunRebarAssortment(string[] args)
    {
        var opts = ParseOptions(args, ["--before", "--after", "--profile", "--target-class", "--out"], []);
        var before = ValidationJson.ParseArrayFile(RequireOption(opts, "--before"));
        var after = ValidationJson.ParseArrayFile(RequireOption(opts, "--after"));
        var profile = ValidationJson.ParseObjectFile(RequireOption(opts, "--profile"));
        var targetClass = RequireOption(opts, "--target-class");

        var report = RebarAssortmentValidator.Check(before, after, profile, targetClass);
        EmitReport(report, opts);
        return string.Equals(ValidationJson.GetOptionalString(report, "status"), "PASS", StringComparison.Ordinal) ? 0 : 1;
    }

    private static int RunVrsCompleteness(string[] args)
    {
        var opts = ParseOptions(args, ["--snapshot", "--bars", "--profile", "--mark", "--schedule", "--schedule-json", "--out"], []);
        var profile = ValidationJson.ParseObjectFile(RequireOption(opts, "--profile"));
        var scheme = ValidationJson.RequireObject(profile["vrs_scheme"], "profile.vrs_scheme");
        var mark = RequireOption(opts, "--mark");
        var profileId = ValidationJson.GetOptionalString(profile, "profile_id") ?? ValidationJson.GetOptionalString(profile, "id") ?? "";

        JsonArray bars;
        JsonObject? vrs = null;

        if (opts.TryGetValue("--snapshot", out var snapPath))
        {
            var snap = ValidationJson.ParseObjectFile(snapPath);
            bars = VrsCompletenessValidator.BarsFromCollector(snap, scheme);
            var data = snap["data"] as JsonObject ?? snap;
            var schedName = opts.TryGetValue("--schedule", out var sn) ? sn : null;
            vrs = FindSchedule(data, schedName);
        }
        else if (opts.TryGetValue("--bars", out var barsPath))
        {
            bars = ValidationJson.ParseArrayFile(barsPath);
        }
        else
        {
            throw new ArgumentException("missing required option --snapshot or --bars");
        }

        if (opts.TryGetValue("--schedule-json", out var sjPath))
            vrs = ValidationJson.ParseNodeFile(sjPath) as JsonObject;

        var report = VrsCompletenessValidator.Check(bars, vrs, mark, scheme, profileId);
        EmitReport(report, opts);
        return string.Equals(ValidationJson.GetOptionalString(report, "status"), "PASS", StringComparison.Ordinal) ? 0 : 1;
    }

    private static int RunVrsAssortment(string[] args)
    {
        var opts = ParseOptions(args, ["--snapshot", "--profile", "--schedule", "--schedule-json", "--out"], []);
        var profile = ValidationJson.ParseObjectFile(RequireOption(opts, "--profile"));
        var scheme = ValidationJson.RequireObject(profile["vrs_scheme"], "profile.vrs_scheme");

        JsonObject? vrs;
        if (opts.TryGetValue("--schedule-json", out var sjPath))
        {
            vrs = ValidationJson.ParseObjectFile(sjPath);
        }
        else
        {
            var snap = ValidationJson.ParseObjectFile(RequireOption(opts, "--snapshot"));
            var data = snap["data"] as JsonObject ?? snap;
            var schedName = RequireOption(opts, "--schedule");
            vrs = FindSchedule(data, schedName)
                ?? throw new ArgumentException($"schedule '{schedName}' not found in snapshot");
        }

        var report = VrsCompletenessValidator.CheckAssortment(vrs, scheme);
        EmitReport(report, opts);
        return string.Equals(ValidationJson.GetOptionalString(report, "status"), "PASS", StringComparison.Ordinal) ? 0 : 1;
    }

    private static int RunTagParams(string[] args)
    {
        var opts = ParseOptions(
            args,
            ["--snapshot", "--profile", "--baseline", "--sheet", "--expect-other", "--words-lines", "--print-rules", "--schedule-report", "--pdf", "--out"],
            []);
        var snap = ValidationJson.ParseObjectFile(RequireOption(opts, "--snapshot"));
        if (snap.ContainsKey("ok") && ValidationJson.GetOptionalBool(snap, "ok") == false)
        {
            WriteStdoutJson(new JsonObject
            {
                ["status"] = "ERROR",
                ["error"] = ValidationJson.DeepClone(snap["error"]),
            });
            return 2;
        }
        var data = snap["data"] as JsonObject ?? snap;

        var profile = opts.TryGetValue("--profile", out var profPath) ? ValidationJson.ParseObjectFile(profPath) : null;
        JsonObject? baseline = null;
        if (opts.TryGetValue("--baseline", out var basePath))
        {
            var baseRaw = ValidationJson.ParseObjectFile(basePath);
            baseline = baseRaw["data"] as JsonObject ?? baseRaw;
        }
        var sheet = opts.TryGetValue("--sheet", out var sh) ? sh : null;
        var expectOther = opts.TryGetValue("--expect-other", out var eoPath) ? ValidationJson.ParseArrayFile(eoPath) : null;

        TagParamsValidator.WordsLinesInput? wordsLines = null;
        if (opts.TryGetValue("--words-lines", out var wlPath))
        {
            var wlObj = ValidationJson.ParseObjectFile(wlPath);
            var words = ValidationJson.RequireArray(wlObj["words"], "words_lines.words")
                .Select(x => ValidationJson.RequireString(x, "word")).ToList();
            var lines = ValidationJson.RequireArray(wlObj["lines"], "words_lines.lines")
                .Select(x => ValidationJson.RequireString(x, "line")).ToList();
            wordsLines = new TagParamsValidator.WordsLinesInput(words, lines);
        }

        var printRules = opts.TryGetValue("--print-rules", out var prPath) ? ValidationJson.ParseArrayFile(prPath) : null;
        var scheduleReport = opts.TryGetValue("--schedule-report", out var srPath) ? ValidationJson.ParseObjectFile(srPath) : null;
        var pdfPath = opts.TryGetValue("--pdf", out var pdf) ? pdf : null;

        var report = TagParamsPdfValidator.Check(data, profile, baseline, pdfPath, sheet, expectOther, wordsLines, printRules, scheduleReport);
        EmitReport(report, opts);
        return string.Equals(ValidationJson.GetOptionalString(report, "status"), "PASS", StringComparison.Ordinal) ? 0 : 1;
    }

    private static int RunPrintChecks(string[] args)
    {
        var opts = ParseOptions(args, ["--pdf", "--profile", "--page", "--out"], []);
        var pdfPath = RequireOption(opts, "--pdf");
        var profile = opts.TryGetValue("--profile", out var profPath) ? ValidationJson.ParseObjectFile(profPath) : null;
        var doc = PdfDocumentInspector.InspectFile(pdfPath);
        var pageNum = opts.TryGetValue("--page", out var pStr) ? int.Parse(pStr, CultureInfo.InvariantCulture) : 1;
        if (pageNum < 1 || pageNum > doc.Pages.Count)
            throw new ArgumentException($"page {pageNum} out of range 1..{doc.Pages.Count}");
        var page = doc.Pages[pageNum - 1];
        var rules = PrintChecksValidator.PrintQualityRules(page, profile);
        var rulesArr = new JsonArray();
        var allPass = true;
        foreach (var r in rules)
        {
            if (ValidationJson.GetOptionalString(r, "status") != "PASS")
                allPass = false;
            rulesArr.Add(r);
        }
        var report = new JsonObject
        {
            ["file"] = doc.FileName,
            ["sha256"] = doc.Sha256Hex,
            ["page"] = pageNum,
            ["size_mm"] = new JsonArray { ValidationJson.RoundEven(page.WidthMm, 3), ValidationJson.RoundEven(page.HeightMm, 3) },
            ["rules"] = rulesArr,
            ["ok"] = allPass,
        };
        EmitReport(report, opts);
        return allPass ? 0 : 1;
    }

    private static int RunPenWidths(string[] args)
    {
        var opts = ParseOptions(args, ["--pdf", "--out"], []);
        var pdfPath = RequireOption(opts, "--pdf");
        var report = PenWidthMeasurer.ToJsonReport(pdfPath);
        EmitReport(report, opts);
        return 0;
    }

    private static int RunPdfCompare(string[] args)
    {
        var opts = ParseOptions(args, ["--pdf-a", "--pdf-b", "--run-a", "--run-b", "--out"], []);
        var pdfA = RequireOption(opts, "--pdf-a");
        var pdfB = RequireOption(opts, "--pdf-b");
        var runA = opts.TryGetValue("--run-a", out var ra) ? ra : "";
        var runB = opts.TryGetValue("--run-b", out var rb) ? rb : "";
        var report = PdfRegressionComparer.ComparePdf(pdfA, pdfB, runA, runB);
        EmitReport(report, opts);
        return 0;
    }

    private static int RunTrimInventory(string[] args)
    {
        string? inPath = null;
        string? outPath = null;
        var prefixes = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a is "--in" or "--out" or "--prefix")
            {
                if (i + 1 >= args.Length)
                    throw new ArgumentException($"missing value for {a}");
                var val = args[++i];
                if (a == "--in") inPath = val;
                else if (a == "--out") outPath = val;
                else prefixes.Add(val);
            }
            else
            {
                throw new ArgumentException($"unrecognized option: {a}");
            }
        }
        if (string.IsNullOrEmpty(inPath))
            throw new ArgumentException("missing required option --in");
        var src = ValidationJson.ParseObjectFile(inPath);
        var trimmed = InventoryTrimmer.Trim(src, prefixes.Count > 0 ? prefixes : null);
        var opts = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(outPath)) opts["--out"] = outPath;
        EmitReport(trimmed, opts);
        return 0;
    }

    private static JsonObject? FindSchedule(JsonObject data, string? schedName)
    {
        var scheds = (data["schedules"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        if (!string.IsNullOrEmpty(schedName))
            return scheds.FirstOrDefault(s => string.Equals(ValidationJson.GetOptionalString(s, "name"), schedName, StringComparison.Ordinal));
        return scheds.FirstOrDefault();
    }

    private static JsonObject ParseInlineOrFileObject(string arg)
    {
        if (arg.TrimStart().StartsWith('{'))
            return ValidationJson.RequireObject(JsonNode.Parse(arg), "names");
        return ValidationJson.ParseObjectFile(arg);
    }

    private static void EmitReport(JsonObject report, Dictionary<string, string> opts)
    {
        if (opts.TryGetValue("--out", out var outPath) && !string.IsNullOrEmpty(outPath))
        {
            var dir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(outPath, report.ToJsonString(ValidationJson.WriteIndented), new UTF8Encoding(false));
        }
        WriteStdoutJson(report);
    }

    private static Dictionary<string, string> ParseOptions(string[] args, string[] valueOptions, string[] flagOptions)
    {
        var valueSet = new HashSet<string>(valueOptions, StringComparer.Ordinal);
        var flagSet = new HashSet<string>(flagOptions, StringComparer.Ordinal);
        var parsed = new Dictionary<string, string>(StringComparer.Ordinal);

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (flagSet.Contains(arg))
            {
                parsed[arg] = "true";
                continue;
            }
            if (valueSet.Contains(arg))
            {
                if (i + 1 >= args.Length)
                    throw new ArgumentException($"missing value for {arg}");
                parsed[arg] = args[++i];
                continue;
            }
            var eq = arg.IndexOf('=');
            if (eq > 0)
            {
                var key = arg[..eq];
                if (valueSet.Contains(key))
                {
                    parsed[key] = arg[(eq + 1)..];
                    continue;
                }
            }
            throw new ArgumentException($"unrecognized option: {arg}");
        }
        return parsed;
    }

    private static string RequireOption(Dictionary<string, string> opts, string key)
    {
        if (opts.TryGetValue(key, out var val) && !string.IsNullOrEmpty(val))
            return val;
        throw new ArgumentException($"missing required option {key}");
    }

    private static void WriteStdoutJson(JsonNode node)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Console.Out.WriteLine(node.ToJsonString(ValidationJson.WriteCompact));
    }

    private static int FailUsage(string message)
    {
        Console.Error.WriteLine(message);
        Console.Error.WriteLine(Usage);
        return 2;
    }
}
