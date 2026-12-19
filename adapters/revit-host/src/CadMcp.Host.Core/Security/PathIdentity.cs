using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace CadMcp.Host.Core;

/// <summary>
/// POST-STAB-FIX-01 (REAUD-008): the file a document path names must be reached by that very path. The allowed-root and
/// scope checks of <see cref="WritePolicy"/> compare path strings; a junction, a directory or file symbolic link, a subst
/// or mapped drive letter or a hard link lets a string under an allowed root reach a file somewhere
/// else (a customer model). The host therefore honours a write scope only for a document whose path IS its canonical
/// identity: the file exists, is a regular file with exactly one link, and the system's final path of the opened file
/// equals the normalized path (case-insensitive). Anything else — including any failure to find out — refuses (fail
/// closed). Restriction for operators: open stand / fixture copies by their real local path.
/// </summary>
public interface IPathIdentity
{
    /// <summary>Null when <paramref name="path"/> is the canonical identity of an existing regular file; otherwise the
    /// reason it is not (the caller refuses).</summary>
    string? Refusal(string path);
}

public static class PathIdentity
{
    /// <summary>The system check: Windows file identity; elsewhere the host does not run and nothing is verified (refused).</summary>
    public static IPathIdentity Default { get; } = OperatingSystem.IsWindows() ? new WindowsPathIdentity() : new UnverifiablePathIdentity();
}

internal sealed class UnverifiablePathIdentity : IPathIdentity
{
    public string? Refusal(string path) => "the canonical identity of a document path is verified only on Windows";
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsPathIdentity : IPathIdentity
{
    private const uint FileReadAttributes = 0x80;
    private const uint FileShareAll = 0x1 | 0x2 | 0x4;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileAttributeDirectory = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh, FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition,
                                                    uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation info);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] buffer, uint size, uint flags);

    public string? Refusal(string path)
    {
        string lexical;
        try { lexical = WritePolicy.NormalizePath(path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return "not a file path: " + e.Message; }
        if (lexical.StartsWith(@"\\", StringComparison.Ordinal)) return "a network or device path";
        using var h = CreateFile(lexical, FileReadAttributes, FileShareAll, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
        if (h.IsInvalid) return $"the file cannot be opened to verify it (Win32 error {Marshal.GetLastPInvokeError()})";
        if (!GetFileInformationByHandle(h, out var info)) return $"the file information cannot be read (Win32 error {Marshal.GetLastPInvokeError()})";
        if ((info.FileAttributes & FileAttributeDirectory) != 0) return "a directory, not a document file";
        if (info.NumberOfLinks != 1) return $"the file has {info.NumberOfLinks} hard links (another name reaches the same data)";
        var buf = new char[1024];
        var n = GetFinalPathNameByHandle(h, buf, (uint)buf.Length, 0);
        if (n >= buf.Length)
        {
            buf = new char[n + 1];
            n = GetFinalPathNameByHandle(h, buf, (uint)buf.Length, 0);
        }
        if (n == 0 || n >= buf.Length) return $"the final path cannot be resolved (Win32 error {Marshal.GetLastPInvokeError()})";
        var final = new string(buf, 0, (int)n);
        if (final.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return "the file is on a network share";
        if (final.StartsWith(@"\\?\", StringComparison.Ordinal)) final = final[4..];
        return string.Equals(final.TrimEnd('\\'), lexical, StringComparison.OrdinalIgnoreCase)
            ? null
            : "the path reaches the file through another location (junction, symbolic link, subst or mapped drive)";
    }
}
