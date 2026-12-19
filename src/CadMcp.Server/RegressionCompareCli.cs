using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CadMcp.Validation.Common;
using CadMcp.Validation.Pdf.Rules;

namespace CadMcp.Server;

/// <summary>
/// Minimal Python-free C# port of <c>tools/live/regression_compare.py</c> (DM-05 Part B):
/// compares normalized MCP JSONL run logs (with exact first-seen element ID mapping, documented
/// volatile exclusions <c>RECEIPT_VOLATILE</c>/<c>TARGET_VOLATILE</c>, and receipt change-set
/// normalization) paired directly with <see cref="PdfRegressionComparer"/>.
/// </summary>
internal static class RegressionCompareCli
{
    private const string Usage =
        "Usage:\n" +
        "  CadMcp.Server regression-compare --a <ridA> --b <ridB> (--logs <dir> | --pair <name> <logA> <logB> ...)\n" +
        "                                   [--pdf-a <path> --pdf-b <path>] [--receipts] --out <json>";

    private static readonly HashSet<string> IgnoredKeys = new(StringComparer.Ordinal)
    {
        "receipt", "ts", "ms", "request_id", "document_id", "expected_document_id", "idempotency_key",
        "started_utc", "finished_utc", "revit_build", "revit_version", "pid", "file", "path", "pdf_path",
        "output_path", "files", "document_title", "created_utc",
    };

    private static readonly Regex DocGuidRegex = new(
        "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}(?=-[0-9a-f]{8})",
        RegexOptions.Compiled);

    private static readonly HashSet<string> UnorderedKeys = new(StringComparer.Ordinal) { "subcategories" };
    private static readonly Regex IdKeyRegex = new("(^|_)(id|ids)$", RegexOptions.Compiled);

    public static readonly IReadOnlyDictionary<string, string> ReceiptVolatile = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["request_id"] = "new for every call",
        ["idempotency_key"] = "contains the run id; compared as 'write' (a key was sent or not)",
        ["started_utc"] = "wall clock",
        ["finished_utc"] = "wall clock",
        ["reconciled_utc"] = "wall clock",
        ["reconciled_by_request"] = "request id of the reconciling call",
        ["intent_hash"] = "hash of operation + arguments + document fingerprint: every run has its own fixture document",
        ["document_fingerprint"] = "every run has its own fixture document",
    };

    public static readonly IReadOnlyDictionary<string, string> TargetVolatile = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["pid"] = "Revit process of the run",
        ["document_id"] = "every run has its own fixture document",
        ["document_title"] = "fixture name of the run",
        ["revit_build"] = "reported per phase (revit_build_a / revit_build_b)",
        ["revit_version"] = "reported per phase with the build",
    };

    private static readonly string[] ChangeLists = ["added", "modified", "deleted"];

    private sealed class FirstSeenIds
    {
        private readonly Dictionary<long, string> _map = new();

        public string Map(long id)
        {
            if (!_map.TryGetValue(id, out var token))
            {
                token = $"#{_map.Count}";
                _map[id] = token;
            }
            return token;
        }
    }

    // Typed normalized value preserving Python's strict int vs float distinction for diff_paths.
    private abstract record NormVal;
    private sealed record NNull : NormVal;
    private sealed record NBool(bool V) : NormVal;
    private sealed record NInt(long V) : NormVal;
    private sealed record NFloat(double V) : NormVal;
    private sealed record NStr(string V) : NormVal;
    private sealed record NList(List<NormVal> Items) : NormVal;
    private sealed record NDict(SortedDictionary<string, NormVal> Entries) : NormVal;

    private static readonly NNull NullSingleton = new();

    public static int Run(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.Error.WriteLine(Usage);
            return 0;
        }

        string? ridA = null;
        string? ridB = null;
        string? logsDir = null;
        var pairs = new List<(string Name, string LogA, string LogB)>();
        string? pdfA = null;
        string? pdfB = null;
        var receipts = false;
        string? outPath = null;

        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                var a = args[i];
                switch (a)
                {
                    case "--a": ridA = NextArg(args, ref i, a); break;
                    case "--b": ridB = NextArg(args, ref i, a); break;
                    case "--logs": logsDir = NextArg(args, ref i, a); break;
                    case "--pair":
                        var n = NextArg(args, ref i, a);
                        var la = NextArg(args, ref i, a);
                        var lb = NextArg(args, ref i, a);
                        pairs.Add((n, la, lb));
                        break;
                    case "--pdf-a": pdfA = NextArg(args, ref i, a); break;
                    case "--pdf-b": pdfB = NextArg(args, ref i, a); break;
                    case "--receipts": receipts = true; break;
                    case "--out": outPath = NextArg(args, ref i, a); break;
                    default: throw new ArgumentException($"unrecognized option: {a}");
                }
            }

            if (string.IsNullOrEmpty(ridA) || string.IsNullOrEmpty(ridB))
                throw new ArgumentException("--a and --b are required");
            if (string.IsNullOrEmpty(outPath))
                throw new ArgumentException("--out is required");
            if (pairs.Count == 0 && string.IsNullOrEmpty(logsDir))
                throw new ArgumentException("--logs or --pair is required");
            if (string.IsNullOrEmpty(pdfA) != string.IsNullOrEmpty(pdfB))
                throw new ArgumentException("--pdf-a and --pdf-b must be supplied together");
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            Console.Error.WriteLine(Usage);
            return 2;
        }

        try
        {
            var phases = new List<(string Name, string PathA, string PathB)>();
            if (pairs.Count > 0)
            {
                phases.AddRange(pairs);
            }
            else
            {
                var na = ridA.Split('-')[^1];
                var nb = ridB.Split('-')[^1];
                foreach (var ph in new[] { "model", "docsA", "docsB" })
                {
                    phases.Add((ph,
                        Path.Combine(logsDir!, $"b22_fm1_{ph}_run{na}.jsonl"),
                        Path.Combine(logsDir!, $"b22_fm1_{ph}_run{nb}.jsonl")));
                }
            }

            var excludedObj = new JsonObject();
            foreach (var (k, v) in ReceiptVolatile) excludedObj[k] = v;
            var excludedTargetObj = new JsonObject();
            foreach (var (k, v) in TargetVolatile) excludedTargetObj[k] = v;

            var phasesObj = new JsonObject();
            var res = new JsonObject
            {
                ["a"] = ridA,
                ["b"] = ridB,
                ["phases"] = phasesObj,
                ["receipts"] = new JsonObject
                {
                    ["compared"] = receipts,
                    ["excluded"] = excludedObj,
                    ["excluded_target"] = excludedTargetObj,
                },
            };

            foreach (var (ph, fa, fb) in phases)
            {
                var la = LoadJsonl(fa);
                var lb = LoadJsonl(fb);
                var (same, rows) = CompareLogs(la, lb, ridA, ridB, receipts);
                phasesObj[ph] = new JsonObject
                {
                    ["calls_a"] = la.Count,
                    ["calls_b"] = lb.Count,
                    ["identical"] = same,
                    ["different"] = rows,
                    ["revit_build_a"] = ExtractBuilds(la),
                    ["revit_build_b"] = ExtractBuilds(lb),
                };
            }

            if (!string.IsNullOrEmpty(pdfA) && !string.IsNullOrEmpty(pdfB))
            {
                res["pdf"] = PdfRegressionComparer.ComparePdf(pdfA, pdfB, ridA, ridB);
            }

            var outDir = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
            File.WriteAllText(outPath, res.ToJsonString(ValidationJson.WriteIndented) + "\n", new UTF8Encoding(false));

            Console.OutputEncoding = new UTF8Encoding(false);
            Console.Out.WriteLine(res.ToJsonString(ValidationJson.WriteCompact));
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or ArgumentException)
        {
            Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}");
            return 2;
        }
    }

    private static List<(string Label, JsonElement Record)> LoadJsonl(string path)
    {
        var order = new List<string>();
        var map = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement.Clone();
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("label", out var labelEl) ||
                labelEl.ValueKind != JsonValueKind.String ||
                string.IsNullOrEmpty(labelEl.GetString()))
            {
                throw new InvalidDataException($"JSONL record in '{Path.GetFileName(path)}' missing string 'label'.");
            }
            var label = labelEl.GetString()!;
            if (!map.ContainsKey(label)) order.Add(label);
            map[label] = root;
        }
        return order.Select(l => (l, map[l])).ToList();
    }

    private static JsonArray ExtractBuilds(List<(string Label, JsonElement Record)> log)
    {
        var set = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (_, rec) in log)
        {
            if (rec.TryGetProperty("envelope", out var env) && env.ValueKind == JsonValueKind.Object &&
                env.TryGetProperty("receipt", out var rcpt) && rcpt.ValueKind == JsonValueKind.Object &&
                rcpt.TryGetProperty("target", out var tgt) && tgt.ValueKind == JsonValueKind.Object &&
                tgt.TryGetProperty("revit_build", out var bld) && bld.ValueKind == JsonValueKind.String)
            {
                var s = bld.GetString();
                if (!string.IsNullOrEmpty(s)) set.Add(s);
            }
        }
        var arr = new JsonArray();
        foreach (var b in set) arr.Add(b);
        return arr;
    }

    private static (int Same, JsonArray Rows) CompareLogs(
        List<(string Label, JsonElement Record)> laList,
        List<(string Label, JsonElement Record)> lbList,
        string ridA,
        string ridB,
        bool receipts)
    {
        var la = laList.ToDictionary(x => x.Label, x => x.Record, StringComparer.Ordinal);
        var lb = lbList.ToDictionary(x => x.Label, x => x.Record, StringComparer.Ordinal);

        var labels = new List<string>(laList.Select(x => x.Label));
        foreach (var (lab, _) in lbList)
            if (!la.ContainsKey(lab)) labels.Add(lab);

        var ia = new FirstSeenIds();
        var ib = new FirstSeenIds();
        var rows = new JsonArray();
        var same = 0;

        foreach (var lab in labels)
        {
            var hasA = la.TryGetValue(lab, out var a);
            var hasB = lb.TryGetValue(lab, out var b);
            if (!hasA || !hasB)
            {
                rows.Add(new JsonObject
                {
                    ["label"] = lab,
                    ["status"] = "only_in_" + (!hasB ? "a" : "b"),
                });
                continue;
            }

            var envA = TryProp(a, "envelope");
            var envB = TryProp(b, "envelope");
            var bodyA = ResultOrError(envA);
            var bodyB = ResultOrError(envB);

            var ra = Norm(bodyA, ia, ridA, "");
            var rb = Norm(bodyB, ib, ridB, "");
            var diffs = new List<(string Path, NormVal A, NormVal B)>();
            DiffPaths(ra, rb, "", diffs);

            if (receipts)
            {
                var rcptA = TryProp(envA, "receipt");
                var rcptB = TryProp(envB, "receipt");
                var resA = TryProp(envA, "result");
                var resB = TryProp(envB, "result");
                var nra = NormReceipt(rcptA, ia, ridA, resA);
                var nrb = NormReceipt(rcptB, ib, ridB, resB);
                DiffPaths(nra, nrb, ".receipt", diffs);
            }

            var passA = TryBool(a, "pass");
            var passB = TryBool(b, "pass");
            if (passA != passB || diffs.Count > 0)
            {
                var diffArr = new JsonArray();
                foreach (var (p, x, y) in diffs.Take(12))
                {
                    diffArr.Add(new JsonObject
                    {
                        ["path"] = p,
                        ["a"] = ToJson(x),
                        ["b"] = ToJson(y),
                    });
                }
                rows.Add(new JsonObject
                {
                    ["label"] = lab,
                    ["tool"] = TryStr(a, "tool"),
                    ["pass_a"] = passA,
                    ["pass_b"] = passB,
                    ["differences"] = diffArr,
                    ["difference_count"] = diffs.Count,
                });
            }
            else
            {
                same++;
            }
        }

        return (same, rows);
    }

    private static JsonElement? TryProp(JsonElement? el, string name)
    {
        if (el is null || el.Value.ValueKind != JsonValueKind.Object) return null;
        return el.Value.TryGetProperty(name, out var prop) ? prop : null;
    }

    private static bool? TryBool(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var p) &&
        p.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? p.GetBoolean()
            : null;

    private static string? TryStr(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var p) &&
        p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    private static JsonElement? ResultOrError(JsonElement? env)
    {
        var res = TryProp(env, "result");
        if (IsPythonTruthy(res)) return res;
        return TryProp(env, "error");
    }

    private static bool IsPythonTruthy(JsonElement? el)
    {
        if (el is null) return false;
        return el.Value.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.False => false,
            JsonValueKind.True => true,
            JsonValueKind.Number => el.Value.GetDouble() != 0.0,
            JsonValueKind.String => !string.IsNullOrEmpty(el.Value.GetString()),
            JsonValueKind.Array => el.Value.GetArrayLength() > 0,
            JsonValueKind.Object => el.Value.EnumerateObject().MoveNext(),
            _ => false,
        };
    }

    private static NormVal Norm(JsonElement? el, FirstSeenIds ids, string rid, string key)
    {
        if (el is null || el.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return NullSingleton;

        var v = el.Value;
        switch (v.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var d = new SortedDictionary<string, NormVal>(StringComparer.Ordinal);
                foreach (var prop in v.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    if (IgnoredKeys.Contains(prop.Name)) continue;
                    d[prop.Name] = Norm(prop.Value, ids, rid, prop.Name);
                }
                return new NDict(d);
            }
            case JsonValueKind.Array:
            {
                if (IdKeyRegex.IsMatch(key))
                {
                    var items = new List<NormVal>();
                    foreach (var x in v.EnumerateArray())
                        items.Add(MapIdOrRaw(x, ids));
                    return new NList(items);
                }
                if (UnorderedKeys.Contains(key))
                {
                    var items = v.EnumerateArray().Select(x => Norm(x, ids, rid, "")).ToList();
                    items.Sort((a, b) => string.CompareOrdinal(SortKey(a), SortKey(b)));
                    return new NList(items);
                }
                var list = new List<NormVal>();
                foreach (var x in v.EnumerateArray())
                    list.Add(Norm(x, ids, rid, key));
                return new NList(list);
            }
            case JsonValueKind.True:
                return new NBool(true);
            case JsonValueKind.False:
                return new NBool(false);
            case JsonValueKind.Number:
            {
                var raw = v.GetRawText();
                var isFloat = raw.Contains('.') || raw.Contains('e') || raw.Contains('E');
                if (!isFloat && v.TryGetInt64(out var lv))
                    return IdKeyRegex.IsMatch(key) ? new NStr(ids.Map(lv)) : new NInt(lv);
                return new NFloat(ValidationJson.RoundEven(v.GetDouble(), 6));
            }
            case JsonValueKind.String:
            {
                var s = v.GetString() ?? "";
                if (!string.IsNullOrEmpty(rid))
                    s = s.Replace(rid, "<run>", StringComparison.Ordinal);
                s = DocGuidRegex.Replace(s, "<doc>");
                return new NStr(s);
            }
            default:
                return NullSingleton;
        }
    }

    private static NormVal NormReceipt(JsonElement? receiptEl, FirstSeenIds ids, string rid, JsonElement? envelopeResult)
    {
        if (receiptEl is null || receiptEl.Value.ValueKind != JsonValueKind.Object)
            return Norm(receiptEl, ids, rid, "");

        var r = receiptEl.Value;
        // Build filtered JsonObject matching Python's norm_receipt before calling Norm
        var obj = new JsonObject();
        foreach (var prop in r.EnumerateObject())
        {
            if (ReceiptVolatile.ContainsKey(prop.Name)) continue;
            obj[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
        }

        var hasIdemKey = r.TryGetProperty("idempotency_key", out var ik) && ik.ValueKind != JsonValueKind.Null;
        obj["write"] = hasIdemKey;

        if (r.TryGetProperty("result", out var rr) && rr.ValueKind != JsonValueKind.Null &&
            envelopeResult.HasValue && JsonElementsDeepEqual(rr, envelopeResult.Value))
        {
            obj["result"] = "<the call's result>";
        }

        if (r.TryGetProperty("target", out var tgt) && tgt.ValueKind == JsonValueKind.Object)
        {
            var tObj = new JsonObject();
            foreach (var tp in tgt.EnumerateObject())
            {
                if (TargetVolatile.ContainsKey(tp.Name)) continue;
                tObj[tp.Name] = JsonNode.Parse(tp.Value.GetRawText());
            }
            obj["target"] = tObj;
        }

        JsonElement? origChanges = null;
        if (r.TryGetProperty("changes", out var ch) && ch.ValueKind == JsonValueKind.Object)
        {
            origChanges = ch;
            var cObj = new JsonObject();
            foreach (var cp in ch.EnumerateObject())
            {
                if (ChangeLists.Contains(cp.Name, StringComparer.Ordinal)) continue;
                if (cp.Name == "truncated" && cp.Value.ValueKind == JsonValueKind.Array && cp.Value.GetArrayLength() == 0) continue;
                cObj[cp.Name] = JsonNode.Parse(cp.Value.GetRawText());
            }
            obj["changes"] = cObj;
        }

        using var filteredDoc = JsonDocument.Parse(obj.ToJsonString());
        var n = (NDict)Norm(filteredDoc.RootElement, ids, rid, "");

        if (origChanges.HasValue && n.Entries.TryGetValue("changes", out var chNode) && chNode is NDict chDict)
        {
            foreach (var k in ChangeLists)
            {
                if (origChanges.Value.TryGetProperty(k, out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    var mapped = new List<NormVal>();
                    foreach (var x in arr.EnumerateArray())
                        mapped.Add(MapIdOrRaw(x, ids));
                    mapped.Sort((a, b) => string.CompareOrdinal(SortKey(a), SortKey(b)));
                    chDict.Entries[k] = new NList(mapped);
                }
            }
        }

        return n;
    }

    private static NormVal MapIdOrRaw(JsonElement x, FirstSeenIds ids)
    {
        if (x.ValueKind == JsonValueKind.Number)
        {
            var raw = x.GetRawText();
            if (!raw.Contains('.') && !raw.Contains('e') && !raw.Contains('E') && x.TryGetInt64(out var lv))
                return new NStr(ids.Map(lv));
            return new NFloat(x.GetDouble());
        }
        return x.ValueKind switch
        {
            JsonValueKind.True => new NBool(true),
            JsonValueKind.False => new NBool(false),
            JsonValueKind.String => new NStr(x.GetString() ?? ""),
            _ => NullSingleton,
        };
    }

    private static string SortKey(NormVal v) => v switch
    {
        NStr s => s.V,
        NInt i => i.V.ToString(CultureInfo.InvariantCulture),
        NFloat f => f.V.ToString("G", CultureInfo.InvariantCulture),
        NBool b => b.V ? "True" : "False",
        NNull => "None",
        _ => ToJson(v)?.ToJsonString() ?? "",
    };

    private static void DiffPaths(NormVal a, NormVal b, string path, List<(string, NormVal, NormVal)> diffs)
    {
        if (a.GetType() != b.GetType())
        {
            diffs.Add((path, a, b));
            return;
        }
        switch (a)
        {
            case NDict da when b is NDict db:
            {
                var keys = new SortedSet<string>(da.Entries.Keys, StringComparer.Ordinal);
                keys.UnionWith(db.Entries.Keys);
                foreach (var k in keys)
                {
                    var inA = da.Entries.TryGetValue(k, out var va);
                    var inB = db.Entries.TryGetValue(k, out var vb);
                    if (!inA || !inB)
                    {
                        diffs.Add(($"{path}.{k}", inA ? va! : new NStr("<absent>"), inB ? vb! : new NStr("<absent>")));
                    }
                    else
                    {
                        DiffPaths(va!, vb!, $"{path}.{k}", diffs);
                    }
                }
                break;
            }
            case NList la when b is NList lb:
            {
                if (la.Items.Count != lb.Items.Count)
                {
                    diffs.Add((path + "[len]", new NInt(la.Items.Count), new NInt(lb.Items.Count)));
                    return;
                }
                for (var i = 0; i < la.Items.Count; i++)
                    DiffPaths(la.Items[i], lb.Items[i], $"{path}[{i}]", diffs);
                break;
            }
            case NNull:
                break;
            case NBool ba when b is NBool bb:
                if (ba.V != bb.V) diffs.Add((path, a, b));
                break;
            case NInt ia when b is NInt ib:
                if (ia.V != ib.V) diffs.Add((path, a, b));
                break;
            case NFloat fa when b is NFloat fb:
                if (fa.V != fb.V) diffs.Add((path, a, b));
                break;
            case NStr sa when b is NStr sb:
                if (!string.Equals(sa.V, sb.V, StringComparison.Ordinal)) diffs.Add((path, a, b));
                break;
        }
    }

    private static JsonNode? ToJson(NormVal v) => v switch
    {
        NNull => null,
        NBool b => JsonValue.Create(b.V),
        NInt i => JsonValue.Create(i.V),
        NFloat f => JsonValue.Create(f.V),
        NStr s => JsonValue.Create(s.V),
        NList l => new JsonArray(l.Items.Select(ToJson).ToArray()),
        NDict d => BuildDict(d),
        _ => null,
    };

    private static JsonObject BuildDict(NDict d)
    {
        var o = new JsonObject();
        foreach (var (k, v) in d.Entries) o[k] = ToJson(v);
        return o;
    }

    private static bool JsonElementsDeepEqual(JsonElement a, JsonElement b)
    {
        if (a.ValueKind != b.ValueKind) return false;
        switch (a.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
            case JsonValueKind.True:
            case JsonValueKind.False:
                return true;
            case JsonValueKind.String:
                return string.Equals(a.GetString(), b.GetString(), StringComparison.Ordinal);
            case JsonValueKind.Number:
                return a.GetDouble() == b.GetDouble();
            case JsonValueKind.Array:
            {
                if (a.GetArrayLength() != b.GetArrayLength()) return false;
                var ea = a.EnumerateArray();
                var eb = b.EnumerateArray();
                while (ea.MoveNext() && eb.MoveNext())
                    if (!JsonElementsDeepEqual(ea.Current, eb.Current)) return false;
                return true;
            }
            case JsonValueKind.Object:
            {
                var pa = a.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
                var pb = b.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
                if (pa.Count != pb.Count) return false;
                foreach (var (k, va) in pa)
                    if (!pb.TryGetValue(k, out var vb) || !JsonElementsDeepEqual(va, vb)) return false;
                return true;
            }
            default:
                return false;
        }
    }

    private static string NextArg(string[] args, ref int i, string flag)
    {
        if (i + 1 >= args.Length) throw new ArgumentException($"missing value for {flag}");
        return args[++i];
    }
}
