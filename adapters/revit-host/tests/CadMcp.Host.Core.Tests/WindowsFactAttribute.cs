using Xunit;

namespace CadMcp.Host.Core.Tests;

/// <summary>
/// A fact about Windows path semantics (drive letters, backslash separators, "..", case-insensitive comparison) as
/// WritePolicy resolves them with <see cref="Path.GetFullPath(string)"/>. The host runs only inside Revit on Windows, where
/// these facts are checked; on another system the same strings are not paths at all, so the fact is reported as skipped
/// with this reason, never as passed (STABILIZATION-01 S5, Linux CI).
/// </summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "Windows path semantics: the host runs only inside Revit on Windows";
    }
}
