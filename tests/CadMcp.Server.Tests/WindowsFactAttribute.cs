using Xunit;

namespace CadMcp.Server.Tests;

/// <summary>
/// Real Windows Named Pipe tests execute only on Windows; on Linux they are reported as skipped
/// with this reason, never counted as passed (matching CadMcp.Host.Core.Tests.WindowsFactAttribute).
/// </summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "Windows named pipes: executed on Windows gate only";
    }
}

public sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "Windows named pipes: executed on Windows gate only";
    }
}
