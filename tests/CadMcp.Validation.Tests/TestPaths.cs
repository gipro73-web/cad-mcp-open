using System.Text.Json.Nodes;
using CadMcp.Validation.Common;

namespace CadMcp.Validation.Tests;

internal static class TestPaths
{
    public static string RepoRoot { get; } = FindRepoRoot();

    public static string PathFromRoot(params string[] parts) =>
        Path.Combine(new[] { RepoRoot }.Concat(parts).ToArray());

    public static JsonObject LoadJsonObject(params string[] parts) =>
        ValidationJson.ParseObjectFile(PathFromRoot(parts));

    public static JsonArray LoadJsonArray(params string[] parts) =>
        ValidationJson.ParseArrayFile(PathFromRoot(parts));

    public static JsonObject Clone(JsonObject obj) =>
        (JsonObject)obj.DeepClone();

    public static Dictionary<string, JsonObject> RulesById(JsonObject report)
    {
        var map = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var r in (report["rules"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            map[ValidationJson.RequireString(r["rule"], "rule")] = r;
        return map;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CadMcp.Server.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root containing CadMcp.Server.slnx.");
    }
}
