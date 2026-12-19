using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CadMcp.Engineering.Plans;

namespace CadMcp.Engineering.Profiles;

public sealed record ProfileFailure(string File, string Problem, string? Schema = null, string? Where = null, int? Item = null)
{
    public JsonObject ToJson()
    {
        var obj = new JsonObject { ["file"] = File };
        if (Schema is not null) obj["schema"] = Schema;
        if (Where is not null) obj["where"] = Where;
        if (Item.HasValue) obj["item"] = Item.Value;
        obj["problem"] = Problem;
        return obj;
    }
}

public sealed record ProfileValidationResult(
    string Status,
    IReadOnlyList<ProfileFailure> Failures,
    IReadOnlyDictionary<string, IReadOnlyList<string>> AppliedSchemas)
{
    public JsonObject ToJson()
    {
        var fails = new JsonArray();
        foreach (var f in Failures)
            fails.Add(f.ToJson());

        var applied = new JsonObject();
        foreach (var (k, v) in AppliedSchemas.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var arr = new JsonArray();
            foreach (var sp in v)
                arr.Add(JsonValue.Create(sp));
            applied[k] = arr;
        }

        return new JsonObject
        {
            ["status"] = Status,
            ["failures"] = fails,
            ["schemas_applied"] = applied,
        };
    }
}

/// <summary>
/// Zero-dependency Draft 2020-12 JSON Schema subset validator plus semantic profile checks
/// matching <c>tools/ci/validate_profiles.py</c> and <c>tests/python/test_profile_schemas.py</c>.
/// Fails closed on any unsupported JSON Schema keyword.
/// </summary>
public static class ProfileSchemaValidator
{
    public const string Draft202012MetaSchema = "https://json-schema.org/draft/2020-12/schema";
    public const string CadMcpIdPrefix = "urn:cadmcp:schema:";

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly ConcurrentDictionary<string, Regex> PatternCache = new(StringComparer.Ordinal);
    private static readonly Regex GuidRegex = new(@"\A[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\z", RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex PythonNamedGroupRe = new(@"\(\?P<([A-Za-z_][A-Za-z0-9_]*)>", RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);
    private static readonly IReadOnlySet<string> ValidBindings = new HashSet<string>(StringComparer.Ordinal) { "type", "instance" };

    /// <summary>
    /// Complete allowlist of JSON Schema Draft 2020-12 keywords handled by <see cref="ProfileSchemaValidator"/>.
    /// Any other keyword fails closed during schema verification and validation.
    /// </summary>
    public static readonly IReadOnlySet<string> SupportedKeywords = new HashSet<string>(StringComparer.Ordinal)
    {
        // Meta / annotation keywords
        "$schema",
        "$id",
        "$defs",
        "title",
        "description",
        "default",
        "x-cadmcp-profile-schema",
        "x-cadmcp-applies-to",
        // Reference
        "$ref",
        // Composition / applicators
        "allOf",
        "anyOf",
        "oneOf",
        "not",
        "if",
        "then",
        "else",
        // Type & value
        "type",
        "const",
        "enum",
        // Object
        "required",
        "properties",
        "patternProperties",
        "additionalProperties",
        "minProperties",
        "propertyNames",
        // Array
        "items",
        "minItems",
        "maxItems",
        "uniqueItems",
        // String
        "minLength",
        "maxLength",
        "pattern",
        // Number
        "minimum",
        "maximum",
        "exclusiveMinimum",
        "exclusiveMaximum",
    };

    public static IReadOnlyList<string> FindUnsupportedKeywords(JsonObject schema)
    {
        var unsupported = new List<string>();
        WalkKeywords(schema, "$", unsupported);
        return unsupported;
    }

    public static bool SchemaTargets(JsonObject schema, string path, JsonNode? profile)
    {
        if (profile is JsonObject obj &&
            schema["x-cadmcp-profile-schema"] is JsonArray kinds &&
            JsonUtil.GetOptionalString(obj, "schema") is string profileSchema)
        {
            foreach (var k in kinds)
            {
                if (k is JsonValue kv && kv.GetValueKind() == JsonValueKind.String &&
                    string.Equals(kv.GetValue<string>(), profileSchema, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        if (JsonUtil.GetOptionalString(schema, "x-cadmcp-applies-to") is string rx && rx.Length > 0)
        {
            var regex = PatternCache.GetOrAdd("FULL:" + rx, _ => new Regex(@"\A(?:" + rx + @")\z", RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout));
            if (regex.IsMatch(path))
                return true;
        }

        return false;
    }

    public static IReadOnlyList<ProfileFailure> CheckTagProfile(string path, JsonObject profile)
    {
        var failures = new List<ProfileFailure>();
        var guids = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);

        var combined = new List<JsonNode?>();
        if (profile["params"] is JsonArray paramsArr)
            combined.AddRange(paramsArr);
        if (profile["retired"] is JsonArray retiredArr)
            combined.AddRange(retiredArr);

        for (var i = 0; i < combined.Count; i++)
        {
            if (combined[i] is not JsonObject p)
                continue;
            var g = JsonUtil.GetOptionalString(p, "guid") ?? "";
            var n = JsonUtil.GetOptionalString(p, "name") ?? "";
            if (!GuidRegex.IsMatch(g))
                failures.Add(new ProfileFailure(path, $"non-canonical GUID '{g}'", Item: i));
            if (!guids.Add(g))
                failures.Add(new ProfileFailure(path, $"duplicate GUID {g}", Item: i));
            if (!names.Add(n))
                failures.Add(new ProfileFailure(path, $"duplicate name {n}", Item: i));

            if (p.TryGetPropertyValue("binding", out var bindNode))
            {
                var binding = bindNode is JsonValue bv && bv.GetValueKind() == JsonValueKind.String ? bv.GetValue<string>() : bindNode?.ToJsonString() ?? "null";
                if (!ValidBindings.Contains(binding))
                    failures.Add(new ProfileFailure(path, $"unknown binding '{binding}'", Item: i));
            }
        }

        if (profile["params"] is not JsonArray pList || pList.Count == 0)
        {
            failures.Add(new ProfileFailure(path, "tag parameter profile without params"));
        }
        else if (profile["sources"] is JsonObject sources)
        {
            for (var i = 0; i < pList.Count; i++)
            {
                if (pList[i] is JsonObject p)
                {
                    var src = JsonUtil.GetOptionalString(p, "source");
                    if (src is null || !sources.ContainsKey(src))
                        failures.Add(new ProfileFailure(path, $"source '{src}' not documented in sources", Item: i));
                }
            }
        }

        var regexItems = new List<(string Where, JsonNode? Pattern)>();
        if (profile["tag_families"] is JsonObject tagFamilies)
        {
            foreach (var (k, v) in tagFamilies)
            {
                if (v is JsonObject vo)
                {
                    regexItems.Add(($"tag_families.{k}.step_types_regex", vo["step_types_regex"]));
                    regexItems.Add(($"tag_families.{k}.count_types_regex", vo["count_types_regex"]));
                }
            }
        }
        if (profile["drawing_formats"] is JsonArray dfArr)
        {
            for (var i = 0; i < dfArr.Count; i++)
            {
                if (dfArr[i] is JsonObject x)
                    regexItems.Add(($"drawing_formats[{i}].type_regex", x["type_regex"]));
            }
        }
        if (profile["drawing_forbidden"] is JsonArray fbArr)
        {
            for (var i = 0; i < fbArr.Count; i++)
            {
                if (fbArr[i] is JsonObject x)
                    regexItems.Add(($"drawing_forbidden[{i}].regex", x["regex"]));
            }
        }

        failures.AddRange(CheckRegexProblems(path, regexItems, null));
        return failures;
    }

    public static IReadOnlyList<ProfileFailure> CheckVrsScheme(string path, JsonObject vrsScheme)
    {
        var items = new List<(string Where, JsonNode? Pattern)>
        {
            ("vrs_scheme.cell_field_re", vrsScheme["cell_field_re"]),
            ("vrs_scheme.class_total_field_re", vrsScheme["class_total_field_re"]),
        };
        var requiredGroups = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["vrs_scheme.cell_field_re"] = new(StringComparer.Ordinal) { "d", "cls" },
            ["vrs_scheme.class_total_field_re"] = new(StringComparer.Ordinal) { "cls" },
        };
        return CheckRegexProblems(path, items, requiredGroups);
    }

    public static IReadOnlyList<ProfileFailure> CheckRebarAssortment(string path, JsonObject rebarAssortment)
    {
        var failures = new List<ProfileFailure>();
        if (rebarAssortment["classes"] is not JsonObject classes)
            return failures;

        foreach (var (cls, specNode) in classes)
        {
            if (specNode is not JsonObject spec)
                continue;
            var sourceCodes = spec["source_codes"] as JsonObject;
            if (spec["source_classes"] is JsonArray srcClasses)
            {
                foreach (var srcNode in srcClasses)
                {
                    var src = srcNode is JsonValue sv && sv.GetValueKind() == JsonValueKind.String ? sv.GetValue<string>() : null;
                    if (src is not null && (sourceCodes is null || !sourceCodes.ContainsKey(src)))
                        failures.Add(new ProfileFailure(path, $"source class '{src}' has no source code", Where: $"rebar_assortment.classes.{cls}"));
                }
            }
        }
        return failures;
    }

    /// <summary>
    /// Formal JSON Schema + semantic validation across a map of schemas and profiles (exact parity with <c>validate_profiles.validate_formal</c>).
    /// </summary>
    public static ProfileValidationResult ValidateFormal(
        IReadOnlyDictionary<string, JsonObject> schemas,
        IReadOnlyDictionary<string, JsonNode?> profiles)
    {
        var failures = new List<ProfileFailure>();
        var registry = new Dictionary<string, JsonObject>(StringComparer.Ordinal);

        foreach (var (sp, schema) in schemas.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var meta = JsonUtil.GetOptionalString(schema, "$schema");
            if (!string.Equals(meta, Draft202012MetaSchema, StringComparison.Ordinal))
                failures.Add(new ProfileFailure(sp, $"invalid JSON Schema: $schema must be {Draft202012MetaSchema}"));

            var id = JsonUtil.GetOptionalString(schema, "$id") ?? "";
            if (!id.StartsWith(CadMcpIdPrefix, StringComparison.Ordinal))
                failures.Add(new ProfileFailure(sp, "schema without $id urn:cadmcp:schema:<name>"));
            else
                registry[id] = schema;

            var unsupported = FindUnsupportedKeywords(schema);
            foreach (var kw in unsupported)
                failures.Add(new ProfileFailure(sp, $"invalid JSON Schema: unsupported keyword at {kw}"));
        }

        if (failures.Count > 0)
            return new ProfileValidationResult("FAIL", failures, new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal));

        var applied = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var (p, d) in profiles.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var matched = new List<string>();
            foreach (var (sp, s) in schemas.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (SchemaTargets(s, p, d))
                    matched.Add(sp);
            }
            applied[p] = matched;

            if (matched.Count != 1)
            {
                var listStr = "[" + string.Join(", ", matched.Select(x => $"'{x}'")) + "]";
                failures.Add(new ProfileFailure(p, $"covered by {matched.Count} formal schemas {listStr} (exactly one required)"));
            }

            foreach (var sp in matched)
            {
                var schemaDoc = schemas[sp];
                var errors = new List<(string Where, string Problem)>();
                ValidateNode(registry, schemaDoc, schemaDoc, d, "", errors, 0);
                foreach (var (where, problem) in errors)
                    failures.Add(new ProfileFailure(p, problem.Length > 300 ? problem[..300] : problem, Schema: sp, Where: where));
            }

            if (d is JsonObject obj)
            {
                if (obj["vrs_scheme"] is JsonObject vrs)
                    failures.AddRange(CheckVrsScheme(p, vrs));
                if (obj["rebar_assortment"] is JsonObject ra)
                    failures.AddRange(CheckRebarAssortment(p, ra));
            }
        }

        return new ProfileValidationResult(failures.Count > 0 ? "FAIL" : "PASS", failures, applied);
    }

    /// <summary>
    /// Full validation of a single profile (formal schema + tag-profile checks when applicable).
    /// </summary>
    public static ProfileValidationResult ValidateProfile(
        IReadOnlyDictionary<string, JsonObject> schemas,
        string path,
        JsonNode? profile)
    {
        var formal = ValidateFormal(schemas, new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { [path] = profile });
        var failures = new List<ProfileFailure>(formal.Failures);
        if (profile is JsonObject obj &&
            (JsonUtil.GetOptionalString(obj, "schema") ?? "").StartsWith("cadmcp.tag_parameters_profile/", StringComparison.Ordinal))
        {
            failures.AddRange(CheckTagProfile(path, obj));
        }
        return new ProfileValidationResult(failures.Count > 0 ? "FAIL" : formal.Status, failures, formal.AppliedSchemas);
    }

    /// <summary>
    /// Validates all <c>*.schema.json</c> and <c>*.json</c> files in the specified schema and profile directories,
    /// including unique <c>profile_id</c>/<c>id</c> checks, formal schemas, and tag/VRS/assortment semantic checks.
    /// </summary>
    public static JsonObject ValidateDirectory(string schemasDir, string profilesDir)
    {
        var schemas = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(schemasDir, "*.schema.json").OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal))
        {
            var key = "schemas/" + Path.GetFileName(file);
            schemas[key] = JsonUtil.ParseObjectFile(file);
        }

        var profiles = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        var failures = new List<ProfileFailure>();
        foreach (var file in Directory.GetFiles(profilesDir, "*.json").OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal))
        {
            var key = "profiles/" + Path.GetFileName(file);
            try
            {
                profiles[key] = JsonNode.Parse(File.ReadAllText(file, Encoding.UTF8));
            }
            catch (JsonException ex)
            {
                failures.Add(new ProfileFailure(key, $"invalid JSON: {ex.Message}"));
            }
        }

        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (p, d) in profiles.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (d is not JsonObject obj)
            {
                failures.Add(new ProfileFailure(p, "profile is not a JSON object"));
                continue;
            }
            var pid = JsonUtil.GetOptionalString(obj, "profile_id") ?? JsonUtil.GetOptionalString(obj, "id");
            if (string.IsNullOrEmpty(pid))
            {
                failures.Add(new ProfileFailure(p, "profile without profile_id/id"));
            }
            else if (ids.TryGetValue(pid, out var existing))
            {
                failures.Add(new ProfileFailure(p, $"duplicate profile id {pid} (also {existing})"));
            }
            else
            {
                ids[pid] = p;
            }

            if ((JsonUtil.GetOptionalString(obj, "schema") ?? "").StartsWith("cadmcp.tag_parameters_profile/", StringComparison.Ordinal))
                failures.AddRange(CheckTagProfile(p, obj));
        }

        var formal = ValidateFormal(schemas, profiles);
        failures.AddRange(formal.Failures);

        var idsJson = new JsonObject();
        foreach (var (k, v) in ids.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            idsJson[k] = v;

        var formalJson = formal.ToJson();
        var failsArr = new JsonArray();
        foreach (var f in failures)
            failsArr.Add(f.ToJson());

        return new JsonObject
        {
            ["status"] = failures.Count > 0 ? "FAIL" : "PASS",
            ["formal_schemas"] = formal.Status,
            ["counts"] = new JsonObject
            {
                ["schemas"] = schemas.Count,
                ["profiles"] = profiles.Count,
                ["failures"] = failures.Count,
            },
            ["profile_ids"] = idsJson,
            ["schemas_applied"] = formalJson["schemas_applied"]!.DeepClone(),
            ["failures"] = failsArr,
        };
    }

    private static IReadOnlyList<ProfileFailure> CheckRegexProblems(
        string path,
        IEnumerable<(string Where, JsonNode? Pattern)> items,
        IReadOnlyDictionary<string, HashSet<string>>? requiredGroups)
    {
        var failures = new List<ProfileFailure>();
        foreach (var (where, rxNode) in items)
        {
            if (rxNode is null || (rxNode is JsonValue jv && jv.GetValueKind() == JsonValueKind.Null))
                continue;
            if (rxNode is not JsonValue sv || sv.GetValueKind() != JsonValueKind.String)
            {
                failures.Add(new ProfileFailure(path, "regex does not compile: expected string", Where: where));
                continue;
            }

            var rawPattern = sv.GetValue<string>();
            var translated = PythonNamedGroupRe.Replace(rawPattern, "(?<$1>");
            Regex compiled;
            try
            {
                compiled = new Regex(translated, RegexOptions.CultureInvariant, RegexTimeout);
            }
            catch (ArgumentException ex)
            {
                failures.Add(new ProfileFailure(path, $"regex does not compile: {ex.Message}", Where: where));
                continue;
            }

            if (requiredGroups is not null && requiredGroups.TryGetValue(where, out var expected))
            {
                var actual = new HashSet<string>(compiled.GetGroupNames(), StringComparer.Ordinal);
                var missing = expected.Where(g => !actual.Contains(g)).OrderBy(g => g, StringComparer.Ordinal).ToList();
                if (missing.Count > 0)
                {
                    var listStr = "[" + string.Join(", ", missing.Select(g => $"'{g}'")) + "]";
                    failures.Add(new ProfileFailure(path, $"regex lacks named group(s) {listStr}", Where: where));
                }
            }
        }
        return failures;
    }

    private static void WalkKeywords(JsonObject schema, string path, List<string> unsupported)
    {
        foreach (var (key, val) in schema)
        {
            if (!SupportedKeywords.Contains(key))
            {
                unsupported.Add($"{path}.{key}");
                continue;
            }

            if (key is "properties" or "patternProperties" or "$defs" && val is JsonObject mapObj)
            {
                foreach (var (entryKey, subNode) in mapObj)
                {
                    if (subNode is JsonObject subSchema)
                        WalkKeywords(subSchema, $"{path}.{key}[{entryKey}]", unsupported);
                }
            }
            else if (key is "additionalProperties" or "items" or "not" or "if" or "then" or "else" or "propertyNames" && val is JsonObject childSchema)
            {
                WalkKeywords(childSchema, $"{path}.{key}", unsupported);
            }
            else if (key is "allOf" or "anyOf" or "oneOf" && val is JsonArray arr)
            {
                for (var i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is JsonObject itemSchema)
                        WalkKeywords(itemSchema, $"{path}.{key}[{i}]", unsupported);
                }
            }
        }
    }

    private static void ValidateNode(
        IReadOnlyDictionary<string, JsonObject> registry,
        JsonObject currentDoc,
        JsonObject schema,
        JsonNode? value,
        string path,
        List<(string Where, string Problem)> errors,
        int depth)
    {
        if (depth > 64)
        {
            errors.Add((path, "maximum JSON Schema recursion depth exceeded"));
            return;
        }
        if (schema.Count == 0)
            return;

        var hasUnsupported = false;
        foreach (var (key, _) in schema)
        {
            if (!SupportedKeywords.Contains(key))
            {
                errors.Add((path, $"unsupported JSON Schema keyword '{key}'"));
                hasUnsupported = true;
            }
        }
        if (hasUnsupported)
            return;

        if (JsonUtil.GetOptionalString(schema, "$ref") is string refUri)
        {
            if (!TryResolveRef(registry, currentDoc, refUri, out var targetDoc, out var targetSchema))
            {
                errors.Add((path, $"unresolvable $ref '{refUri}'"));
                return;
            }
            ValidateNode(registry, targetDoc, targetSchema, value, path, errors, depth + 1);
        }

        if (schema["allOf"] is JsonArray allOf)
        {
            foreach (var sub in allOf)
            {
                if (sub is JsonObject subSchema)
                    ValidateNode(registry, currentDoc, subSchema, value, path, errors, depth + 1);
            }
        }

        if (schema["anyOf"] is JsonArray anyOf)
        {
            var matched = false;
            foreach (var sub in anyOf)
            {
                if (sub is not JsonObject subSchema) continue;
                var subErrors = new List<(string, string)>();
                ValidateNode(registry, currentDoc, subSchema, value, path, subErrors, depth + 1);
                if (subErrors.Count == 0)
                {
                    matched = true;
                    break;
                }
            }
            if (!matched)
                errors.Add((path, "value is not valid under any of the schemas in anyOf"));
        }

        if (schema["oneOf"] is JsonArray oneOf)
        {
            var matches = 0;
            foreach (var sub in oneOf)
            {
                if (sub is not JsonObject subSchema) continue;
                var subErrors = new List<(string, string)>();
                ValidateNode(registry, currentDoc, subSchema, value, path, subErrors, depth + 1);
                if (subErrors.Count == 0)
                    matches++;
            }
            if (matches != 1)
                errors.Add((path, $"value is not valid under exactly one schema in oneOf (matched {matches})"));
        }

        if (schema["not"] is JsonObject notSchema)
        {
            var subErrors = new List<(string, string)>();
            ValidateNode(registry, currentDoc, notSchema, value, path, subErrors, depth + 1);
            if (subErrors.Count == 0)
                errors.Add((path, $"value should not be valid under 'not' schema ({value?.ToJsonString() ?? "null"})"));
        }

        if (schema["if"] is JsonObject ifSchema)
        {
            var ifErrors = new List<(string, string)>();
            ValidateNode(registry, currentDoc, ifSchema, value, path, ifErrors, depth + 1);
            if (ifErrors.Count == 0)
            {
                if (schema["then"] is JsonObject thenSchema)
                    ValidateNode(registry, currentDoc, thenSchema, value, path, errors, depth + 1);
            }
            else if (schema["else"] is JsonObject elseSchema)
            {
                ValidateNode(registry, currentDoc, elseSchema, value, path, errors, depth + 1);
            }
        }

        if (schema["type"] is JsonNode typeNode)
        {
            if (!MatchesType(typeNode, value))
            {
                errors.Add((path, $"expected type {typeNode.ToJsonString()}, got {DescribeKind(value)}"));
                return;
            }
        }

        if (schema.TryGetPropertyValue("const", out var constVal))
        {
            if (!JsonUtil.JsonValuesEqual(constVal, value))
            {
                errors.Add((path, $"{value?.ToJsonString() ?? "null"} does not equal const {constVal?.ToJsonString() ?? "null"}"));
                return;
            }
        }

        if (schema["enum"] is JsonArray enumValues)
        {
            if (!enumValues.Any(e => JsonUtil.JsonValuesEqual(e, value)))
            {
                errors.Add((path, $"{value?.ToJsonString() ?? "null"} is not one of the allowed enum values"));
                return;
            }
        }

        if (value is JsonObject obj)
        {
            ValidateObject(registry, currentDoc, schema, obj, path, errors, depth);
        }
        else if (value is JsonArray arr)
        {
            ValidateArray(registry, currentDoc, schema, arr, path, errors, depth);
        }
        else if (value is JsonValue jv)
        {
            var kind = jv.GetValueKind();
            if (kind == JsonValueKind.String)
                ValidateString(schema, jv.GetValue<string>(), path, errors);
            else if (kind == JsonValueKind.Number)
                ValidateNumber(schema, jv, path, errors);
        }
    }

    private static void ValidateObject(
        IReadOnlyDictionary<string, JsonObject> registry,
        JsonObject currentDoc,
        JsonObject schema,
        JsonObject obj,
        string path,
        List<(string Where, string Problem)> errors,
        int depth)
    {
        if (schema["minProperties"] is JsonValue minPropsVal && JsonUtil.TryGetInt64(minPropsVal, out var minProps) && obj.Count < minProps)
            errors.Add((path, $"object has {obj.Count} properties, minimum is {minProps}"));

        if (schema["required"] is JsonArray required)
        {
            foreach (var req in required)
            {
                var propName = req?.GetValue<string>();
                if (propName is not null && !obj.ContainsKey(propName))
                    errors.Add((path, $"'{propName}' is a required property"));
            }
        }

        if (schema["propertyNames"] is JsonObject propNamesSchema)
        {
            foreach (var (key, _) in obj)
            {
                var childPath = AppendPath(path, key);
                ValidateNode(registry, currentDoc, propNamesSchema, JsonValue.Create(key), childPath, errors, depth + 1);
            }
        }

        var properties = schema["properties"] as JsonObject;
        var patternProperties = schema["patternProperties"] as JsonObject;
        var additional = schema["additionalProperties"];

        foreach (var (key, propVal) in obj)
        {
            var childPath = AppendPath(path, key);
            var matched = false;

            if (properties is not null && properties.TryGetPropertyValue(key, out var propSchemaNode))
            {
                matched = true;
                if (propSchemaNode is JsonObject propSchema)
                    ValidateNode(registry, currentDoc, propSchema, propVal, childPath, errors, depth + 1);
            }

            if (patternProperties is not null)
            {
                foreach (var (pat, patSchemaNode) in patternProperties)
                {
                    var rx = GetPatternRegex(pat);
                    if (rx.IsMatch(key))
                    {
                        matched = true;
                        if (patSchemaNode is JsonObject patSchema)
                            ValidateNode(registry, currentDoc, patSchema, propVal, childPath, errors, depth + 1);
                    }
                }
            }

            if (!matched)
            {
                if (additional is JsonValue addBool && addBool.GetValueKind() == JsonValueKind.False)
                    errors.Add((path, $"Additional properties are not allowed ('{key}' was unexpected)"));
                else if (additional is JsonObject addSchema)
                    ValidateNode(registry, currentDoc, addSchema, propVal, childPath, errors, depth + 1);
            }
        }
    }

    private static void ValidateArray(
        IReadOnlyDictionary<string, JsonObject> registry,
        JsonObject currentDoc,
        JsonObject schema,
        JsonArray arr,
        string path,
        List<(string Where, string Problem)> errors,
        int depth)
    {
        if (schema["minItems"] is JsonValue minVal && JsonUtil.TryGetInt64(minVal, out var minItems) && arr.Count < minItems)
            errors.Add((path, $"array length {arr.Count} is less than minItems {minItems}"));
        if (schema["maxItems"] is JsonValue maxVal && JsonUtil.TryGetInt64(maxVal, out var maxItems) && arr.Count > maxItems)
            errors.Add((path, $"array length {arr.Count} exceeds maxItems {maxItems}"));

        if (schema["uniqueItems"] is JsonValue uniqVal && uniqVal.GetValueKind() == JsonValueKind.True)
        {
            for (var i = 0; i < arr.Count; i++)
            {
                for (var j = i + 1; j < arr.Count; j++)
                {
                    if (JsonUtil.JsonValuesEqual(arr[i], arr[j]))
                    {
                        errors.Add((path, $"array contains duplicate items at indices {i} and {j}"));
                        i = arr.Count;
                        break;
                    }
                }
            }
        }

        if (schema["items"] is JsonObject itemSchema)
        {
            for (var i = 0; i < arr.Count; i++)
                ValidateNode(registry, currentDoc, itemSchema, arr[i], AppendPath(path, i.ToString(CultureInfo.InvariantCulture)), errors, depth + 1);
        }
    }

    private static void ValidateString(JsonObject schema, string str, string path, List<(string Where, string Problem)> errors)
    {
        var runeCount = CountRunes(str);
        if (schema["minLength"] is JsonValue minVal && JsonUtil.TryGetInt64(minVal, out var minLen) && runeCount < minLen)
            errors.Add((path, $"string length {runeCount} is less than minLength {minLen}"));
        if (schema["maxLength"] is JsonValue maxVal && JsonUtil.TryGetInt64(maxVal, out var maxLen) && runeCount > maxLen)
            errors.Add((path, $"string length {runeCount} exceeds maxLength {maxLen}"));
        if (schema["pattern"] is JsonValue patVal && patVal.GetValueKind() == JsonValueKind.String)
        {
            var pattern = patVal.GetValue<string>();
            var regex = GetPatternRegex(pattern);
            if (!regex.IsMatch(str))
                errors.Add((path, $"'{str}' does not match '{pattern}'"));
        }
    }

    private static void ValidateNumber(JsonObject schema, JsonValue jv, string path, List<(string Where, string Problem)> errors)
    {
        if (!JsonUtil.TryGetDouble(jv, out var num) || !double.IsFinite(num))
        {
            errors.Add((path, "number must be finite"));
            return;
        }
        if (schema["minimum"] is JsonValue minVal && JsonUtil.TryGetDouble(minVal, out var min) && num < min)
            errors.Add((path, $"{num.ToString(CultureInfo.InvariantCulture)} is less than the minimum of {min.ToString(CultureInfo.InvariantCulture)}"));
        if (schema["maximum"] is JsonValue maxVal && JsonUtil.TryGetDouble(maxVal, out var max) && num > max)
            errors.Add((path, $"{num.ToString(CultureInfo.InvariantCulture)} is greater than the maximum of {max.ToString(CultureInfo.InvariantCulture)}"));
        if (schema["exclusiveMinimum"] is JsonValue exMinVal && JsonUtil.TryGetDouble(exMinVal, out var exMin) && num <= exMin)
            errors.Add((path, $"{num.ToString(CultureInfo.InvariantCulture)} is less than or equal to the minimum of {exMin.ToString(CultureInfo.InvariantCulture)}"));
        if (schema["exclusiveMaximum"] is JsonValue exMaxVal && JsonUtil.TryGetDouble(exMaxVal, out var exMax) && num >= exMax)
            errors.Add((path, $"{num.ToString(CultureInfo.InvariantCulture)} is greater than or equal to the maximum of {exMax.ToString(CultureInfo.InvariantCulture)}"));
    }

    private static bool TryResolveRef(
        IReadOnlyDictionary<string, JsonObject> registry,
        JsonObject currentDoc,
        string refUri,
        out JsonObject targetDoc,
        out JsonObject targetSchema)
    {
        string basePart;
        string fragment;
        var hashIdx = refUri.IndexOf('#');
        if (hashIdx >= 0)
        {
            basePart = refUri[..hashIdx];
            fragment = refUri[(hashIdx + 1)..];
        }
        else
        {
            basePart = refUri;
            fragment = "";
        }

        if (basePart.Length == 0)
        {
            targetDoc = currentDoc;
        }
        else if (!registry.TryGetValue(basePart, out targetDoc!))
        {
            targetSchema = default!;
            return false;
        }

        if (fragment.Length == 0 || fragment == "/")
        {
            targetSchema = targetDoc;
            return true;
        }

        if (!fragment.StartsWith('/'))
        {
            targetSchema = default!;
            return false;
        }

        JsonNode? cur = targetDoc;
        foreach (var rawSeg in fragment[1..].Split('/'))
        {
            var seg = Uri.UnescapeDataString(rawSeg).Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (cur is JsonObject obj && obj.TryGetPropertyValue(seg, out var next))
            {
                cur = next;
            }
            else if (cur is JsonArray arr && int.TryParse(seg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx) && idx >= 0 && idx < arr.Count)
            {
                cur = arr[idx];
            }
            else
            {
                targetSchema = default!;
                return false;
            }
        }

        if (cur is JsonObject resolved)
        {
            targetSchema = resolved;
            return true;
        }

        targetSchema = default!;
        return false;
    }

    private static Regex GetPatternRegex(string pattern) =>
        PatternCache.GetOrAdd("PAT:" + pattern, _ =>
        {
            var normalized = pattern.EndsWith('$') && !pattern.EndsWith(@"\$", StringComparison.Ordinal)
                ? pattern[..^1] + @"\z"
                : pattern;
            return new Regex(normalized, RegexOptions.CultureInvariant | RegexOptions.Compiled, RegexTimeout);
        });

    private static bool MatchesType(JsonNode typeNode, JsonNode? value)
    {
        if (typeNode is JsonValue single && single.GetValueKind() == JsonValueKind.String)
            return MatchesSingleType(single.GetValue<string>(), value);
        if (typeNode is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is JsonValue v && v.GetValueKind() == JsonValueKind.String && MatchesSingleType(v.GetValue<string>(), value))
                    return true;
            }
            return false;
        }
        return false;
    }

    private static bool MatchesSingleType(string expected, JsonNode? value) => expected switch
    {
        "null" => value is null || (value is JsonValue v && v.GetValueKind() == JsonValueKind.Null),
        "object" => value is JsonObject,
        "array" => value is JsonArray,
        "string" => value is JsonValue v && v.GetValueKind() == JsonValueKind.String,
        "boolean" => value is JsonValue v && (v.GetValueKind() == JsonValueKind.True || v.GetValueKind() == JsonValueKind.False),
        "number" => value is JsonValue v && v.GetValueKind() == JsonValueKind.Number && JsonUtil.TryGetDouble(v, out var d) && double.IsFinite(d),
        "integer" => value is JsonValue v && v.GetValueKind() == JsonValueKind.Number && JsonUtil.IsIntegralJsonNumber(v),
        _ => false,
    };

    private static int CountRunes(string s)
    {
        var count = 0;
        foreach (var _ in s.EnumerateRunes())
            count++;
        return count;
    }

    private static string AppendPath(string parent, string seg) =>
        parent.Length == 0 ? seg : $"{parent}/{seg}";

    private static string DescribeKind(JsonNode? node) => node switch
    {
        null => "null",
        JsonObject => "object",
        JsonArray => "array",
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.Number => JsonUtil.IsIntegralJsonNumber(v) ? "integer" : "number",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValueKind.Null => "null",
            _ => "unknown",
        },
        _ => "unknown",
    };
}
