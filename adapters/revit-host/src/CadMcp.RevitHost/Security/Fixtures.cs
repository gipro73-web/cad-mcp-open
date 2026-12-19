using CadMcp.Host.Core;

namespace CadMcp.RevitHost;

/// <summary>Disposable fixture documents (STABILIZATION-01 S3: was OpsTransfer.IsFixture, wrapped again in OpsTestHooks).
/// Used by schedule.copy_from_document (source document) and the test-session guard of test-only operations.</summary>
internal static class Fixtures
{
    internal static bool IsFixture(string path) =>
        WritePolicy.Load().IsDisposable(path) && path.IndexOf("\\fixtures\\", StringComparison.OrdinalIgnoreCase) >= 0;
}
