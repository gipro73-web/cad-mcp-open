using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CadMcp.Engineering.Drawing;
using CadMcp.Engineering.Plans;
using CadMcp.Engineering.Profiles;

namespace CadMcp.Server;

/// <summary>
/// Minimal Python-free CLI entry point for DM-02 pure engineering plan generation and profile validation
/// (<c>CadMcp.Server plan &lt;subcommand&gt; ...</c>). Does not expose any new MCP tools.
/// </summary>
internal static class PlanCli
{
    private const string Usage =
        "Usage:\n" +
        "  CadMcp.Server plan pad-footing --input <json> --profile <json> --run-id <id> [--decisions <json>] [--out <path>]\n" +
        "  CadMcp.Server plan isolated-footing --input <json> --profile <json> --run-id <id> [--synthetic]\n" +
        "  CadMcp.Server plan rebar-assortment --profile <json> --target-class <cls> --bar-types <json> [--source-params <json>] [--diameters <csv>] [--dry-run true|false]\n" +
        "  CadMcp.Server plan sheet-format --format-a <0..4> [--multiplicity <int>] [--portrait] [--profile <json>] [--cell <name>]\n" +
        "  CadMcp.Server plan validate-profiles --schemas-dir <dir> --profiles-dir <dir>";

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
                "pad-footing" => RunPadFooting(rest),
                "isolated-footing" => RunIsolatedFooting(rest),
                "rebar-assortment" => RunRebarAssortment(rest),
                "sheet-format" => RunSheetFormat(rest),
                "validate-profiles" => RunValidateProfiles(rest),
                _ => FailUsage($"unknown plan subcommand: {subcommand}"),
            };
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or IOException or JsonException or FormatException)
        {
            Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    private static int RunPadFooting(string[] args)
    {
        var opts = ParseOptions(args, new[] { "--input", "--profile", "--run-id", "--decisions", "--out" }, Array.Empty<string>());
        var inp = JsonUtil.ParseObjectFile(RequireOption(opts, "--input"));
        var profile = JsonUtil.ParseObjectFile(RequireOption(opts, "--profile"));
        var runId = RequireOption(opts, "--run-id");
        var decisions = opts.TryGetValue("--decisions", out var decPath) ? JsonUtil.ParseObjectFile(decPath) : null;

        var plan = KzhPadFooting.Build(inp, profile, runId, decisions);
        if (opts.TryGetValue("--out", out var outPath))
        {
            var calls = plan["calls"]!;
            var meta = new JsonObject();
            foreach (var (k, v) in plan)
            {
                if (k != "calls")
                    meta[k] = JsonUtil.DeepCloneNode(v);
            }
            var dir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(outPath, calls.ToJsonString(JsonUtil.WriteIndented), new UTF8Encoding(false));
            var planMetaPath = Path.ChangeExtension(outPath, ".plan.json");
            File.WriteAllText(planMetaPath, meta.ToJsonString(JsonUtil.WriteIndented), new UTF8Encoding(false));
        }

        WriteStdoutJson(plan);
        return 0;
    }

    private static int RunIsolatedFooting(string[] args)
    {
        var opts = ParseOptions(args, new[] { "--input", "--profile", "--run-id" }, new[] { "--synthetic" });
        var inp = JsonUtil.ParseObjectFile(RequireOption(opts, "--input"));
        var profile = JsonUtil.ParseObjectFile(RequireOption(opts, "--profile"));
        var runId = RequireOption(opts, "--run-id");
        var synthetic = opts.ContainsKey("--synthetic");

        var plan = KzhIsolatedFooting.Build(inp, profile, runId, synthetic);
        WriteStdoutJson(plan.ToJson());
        return 0;
    }

    private static int RunRebarAssortment(string[] args)
    {
        var opts = ParseOptions(args, new[] { "--profile", "--target-class", "--bar-types", "--source-params", "--diameters", "--dry-run" }, Array.Empty<string>());
        var profile = JsonUtil.ParseObjectFile(RequireOption(opts, "--profile"));
        var targetClass = RequireOption(opts, "--target-class");
        var barTypes = JsonUtil.ParseArrayFile(RequireOption(opts, "--bar-types"));
        var sourceParams = opts.TryGetValue("--source-params", out var spPath) ? JsonUtil.ParseObjectFile(spPath) : null;

        IReadOnlyList<double>? diameters = null;
        if (opts.TryGetValue("--diameters", out var dCsv) && !string.IsNullOrWhiteSpace(dCsv))
        {
            var parsed = new List<double>();
            foreach (var token in dCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                parsed.Add(double.Parse(token, CultureInfo.InvariantCulture));
            diameters = parsed;
        }

        var dryRun = true;
        if (opts.TryGetValue("--dry-run", out var dryStr))
            dryRun = bool.Parse(dryStr);

        var result = RebarAssortment.BuildRequest(profile, targetClass, barTypes, sourceParams, diameters, dryRun);
        WriteStdoutJson(result);
        return 0;
    }

    private static int RunSheetFormat(string[] args)
    {
        var opts = ParseOptions(args, new[] { "--format-a", "--multiplicity", "--profile", "--cell" }, new[] { "--portrait" });
        var formatA = int.Parse(RequireOption(opts, "--format-a"), CultureInfo.InvariantCulture);
        var mult = opts.TryGetValue("--multiplicity", out var mStr) ? int.Parse(mStr, CultureInfo.InvariantCulture) : 1;
        var portrait = opts.ContainsKey("--portrait");

        var (w, h) = SheetFormat.FrameSize(formatA, mult, portrait);
        var output = new JsonObject
        {
            ["width"] = JsonUtil.NumberNode(w),
            ["height"] = JsonUtil.NumberNode(h),
        };

        if (opts.TryGetValue("--profile", out var profPath))
        {
            var profile = JsonUtil.ParseObjectFile(profPath);
            var doc = JsonUtil.RequireObject(profile["documentation"], "documentation");
            var tb = JsonUtil.RequireObject(doc["title_block"], "documentation.title_block");
            var keepOuts = new JsonArray();
            foreach (var rect in SheetFormat.KeepOuts(w, h, tb))
                keepOuts.Add(SheetFormat.ToJsonArray(rect));
            output["keep_outs"] = keepOuts;

            if (opts.TryGetValue("--cell", out var cellName))
                output["cell_rect"] = SheetFormat.ToJsonArray(SheetFormat.CellRect(w, h, tb, cellName));
        }

        WriteStdoutJson(output);
        return 0;
    }

    private static int RunValidateProfiles(string[] args)
    {
        var opts = ParseOptions(args, new[] { "--schemas-dir", "--profiles-dir" }, Array.Empty<string>());
        var schemasDir = RequireOption(opts, "--schemas-dir");
        var profilesDir = RequireOption(opts, "--profiles-dir");

        var report = ProfileSchemaValidator.ValidateDirectory(schemasDir, profilesDir);
        WriteStdoutJson(report);
        return string.Equals(JsonUtil.GetOptionalString(report, "status"), "PASS", StringComparison.Ordinal) ? 0 : 1;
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
        Console.Out.WriteLine(node.ToJsonString(JsonUtil.WriteCompact));
    }

    private static int FailUsage(string message)
    {
        Console.Error.WriteLine(message);
        Console.Error.WriteLine(Usage);
        return 2;
    }
}
