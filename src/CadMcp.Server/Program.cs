using CadMcp.Server;
using CadMcp.Server.Transport;
using ModelContextProtocol.Server;

if (args.Length > 0 && string.Equals(args[0], "plan", StringComparison.Ordinal))
{
    return PlanCli.Run(args[1..]);
}

if (args.Length > 0 && string.Equals(args[0], "validate", StringComparison.Ordinal))
{
    return ValidateCli.Run(args[1..]);
}

if (args.Length > 0 && string.Equals(args[0], "mcp-run", StringComparison.Ordinal))
{
    return await McpRunCli.RunAsync(args[1..]).ConfigureAwait(false);
}

if (args.Length > 0 && string.Equals(args[0], "regression-compare", StringComparison.Ordinal))
{
    return RegressionCompareCli.Run(args[1..]);
}

if (args.Length > 0 && string.Equals(args[0], "verify-session", StringComparison.Ordinal))
{
    return VerifySessionCli.Run(args[1..]);
}

if (!CliOptions.TryParse(args, out var opts, out var error))
{
    Console.Error.WriteLine(error);
    Console.Error.WriteLine(CliOptions.Usage);
    return 2;
}

if (opts.ShowHelp)
{
    Console.Error.WriteLine(CliOptions.Usage);
    return 0;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

using IHostTransport host = opts.Fake
    ? new FakeHost()
    : new PipeHostClient(pid: opts.Pid);

var serverOptions = McpFacade.CreateOptions(host, opts.Toolset);
await using var transport = new StdioServerTransport(McpFacade.ServerName);
await using var server = McpServer.Create(transport, serverOptions);

try
{
    await server.RunAsync(cts.Token).ConfigureAwait(false);
}
catch (OperationCanceledException) when (cts.IsCancellationRequested)
{
    // Clean shutdown on Ctrl+C / SIGTERM.
}

return 0;
