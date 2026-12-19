using System.Text.Json.Nodes;
using CadMcp.Engineering.Plans;

namespace CadMcp.Engineering.Tests;

internal static class TestPaths
{
    public static string RepoRoot { get; } = FindRepoRoot();

    public static string PathFromRoot(params string[] parts) =>
        Path.Combine(new[] { RepoRoot }.Concat(parts).ToArray());

    public static JsonObject LoadJsonObject(params string[] parts) =>
        JsonUtil.ParseObjectFile(PathFromRoot(parts));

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
