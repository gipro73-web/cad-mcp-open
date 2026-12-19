using CadMcp.Server.Catalog;

namespace CadMcp.Server;

public sealed record CliOptions(int? Pid, bool Fake, string Toolset, bool ShowHelp)
{
    public const string Usage =
        "Usage: CadMcp.Server [--pid <revit pid>] [--fake] [--toolset production|test|experimental|all]";

    public static bool TryParse(string[] args, out CliOptions options, out string? error)
    {
        int? pid = null;
        var fake = false;
        var toolset = ToolCatalog.DefaultToolset;
        var help = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "-h":
                case "--help":
                    help = true;
                    break;
                case "--fake":
                    fake = true;
                    break;
                case "--pid":
                    if (i + 1 >= args.Length || !int.TryParse(args[++i], out var parsedPid))
                    {
                        options = default!;
                        error = "argument --pid: expected integer Revit process id.";
                        return false;
                    }
                    pid = parsedPid;
                    break;
                case "--toolset":
                    if (i + 1 >= args.Length)
                    {
                        options = default!;
                        error = $"argument --toolset: expected one of {string.Join(", ", ToolCatalog.ValidToolsets)}.";
                        return false;
                    }
                    var candidate = args[++i];
                    if (!ToolCatalog.IsValidToolset(candidate))
                    {
                        options = default!;
                        error = $"argument --toolset: invalid choice '{candidate}' (choose from {string.Join(", ", ToolCatalog.ValidToolsets)}).";
                        return false;
                    }
                    toolset = candidate;
                    break;
                default:
                    if (arg.StartsWith("--pid=", StringComparison.Ordinal))
                    {
                        if (!int.TryParse(arg.AsSpan("--pid=".Length), out var eqPid))
                        {
                            options = default!;
                            error = "argument --pid: expected integer Revit process id.";
                            return false;
                        }
                        pid = eqPid;
                    }
                    else if (arg.StartsWith("--toolset=", StringComparison.Ordinal))
                    {
                        var eqToolset = arg["--toolset=".Length..];
                        if (!ToolCatalog.IsValidToolset(eqToolset))
                        {
                            options = default!;
                            error = $"argument --toolset: invalid choice '{eqToolset}' (choose from {string.Join(", ", ToolCatalog.ValidToolsets)}).";
                            return false;
                        }
                        toolset = eqToolset;
                    }
                    else
                    {
                        options = default!;
                        error = $"unrecognized argument: {arg}";
                        return false;
                    }
                    break;
            }
        }

        options = new CliOptions(pid, fake, toolset, help);
        error = null;
        return true;
    }
}
