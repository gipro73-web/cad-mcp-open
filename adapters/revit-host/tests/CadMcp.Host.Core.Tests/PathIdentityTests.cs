using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using CadMcp.Host.Core;
using Xunit;

namespace CadMcp.Host.Core.Tests;

/// <summary>Scope-logic tests that use path strings without files: the identity check is replaced by an accepting one.
/// The real check is <see cref="PathIdentityTests"/>.</summary>
internal static class TestPaths
{
    public static readonly IPathIdentity Lexical = new AcceptAll();

    private sealed class AcceptAll : IPathIdentity
    {
        public string? Refusal(string path) => null;
    }
}

/// <summary>Symbolic links need SeCreateSymbolicLinkPrivilege or Developer Mode: probed once, skipped (never passed) without.</summary>
public sealed class SymlinkFactAttribute : FactAttribute
{
    public SymlinkFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) { Skip = "Windows only"; return; }
        var probe = Path.Combine(Path.GetTempPath(), "cadmcp-symprobe-" + Guid.NewGuid().ToString("N"));
        try { File.CreateSymbolicLink(probe, Path.GetTempPath()); }
        catch (Exception e) { Skip = "cannot create a symbolic link without SeCreateSymbolicLinkPrivilege / Developer Mode: " + e.GetType().Name; }
        finally { try { File.Delete(probe); } catch (IOException) { } }
    }
}

/// <summary>8.3 short names exist only where the volume creates them: probed, skipped (never passed) without.</summary>
public sealed class ShortNameFactAttribute : FactAttribute
{
    public ShortNameFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) { Skip = "Windows only"; return; }
        var dir = Path.Combine(Path.GetTempPath(), "cadmcp-8dot3-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            if (string.Equals(PathIdentityTests.ShortPath(dir), dir, StringComparison.OrdinalIgnoreCase))
                Skip = "8.3 short names are not created on this volume";
        }
        finally { Directory.Delete(dir); }
    }
}

/// <summary>subst creates a drive letter for the whole logon session: run only on request (CADMCP_TEST_SUBST=1), removed at once.</summary>
public sealed class SubstFactAttribute : FactAttribute
{
    public SubstFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Windows only";
        else if (Environment.GetEnvironmentVariable("CADMCP_TEST_SUBST") != "1") Skip = "set CADMCP_TEST_SUBST=1 to create a temporary subst drive";
    }
}

/// <summary>
/// POST-STAB-FIX-01 (REAUD-008): a write scope is honoured only when the document path is the file's canonical identity.
/// Real files, junctions and hard links in a temporary folder (no administrator rights, no real models).
/// </summary>
public sealed class PathIdentityTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "cadmcp-r8-" + Guid.NewGuid().ToString("N")[..12]);
    private string Stand => Path.Combine(_base, "stand");
    private string Fixture => Path.Combine(Stand, "fixtures", "QA.rvt");
    private string Customer => Path.Combine(_base, "outside", "customer", "Project.rvt");

    public PathIdentityTests()
    {
        if (!OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Fixture)!);
        Directory.CreateDirectory(Path.GetDirectoryName(Customer)!);
        File.WriteAllBytes(Fixture, Array.Empty<byte>());
        File.WriteAllBytes(Customer, Array.Empty<byte>());
    }

    public void Dispose()
    {
        // links are removed as links (Directory.Delete does not follow junctions); everything is under the temporary folder
        try { if (Directory.Exists(_base)) Directory.Delete(_base, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string link, string existing, IntPtr security);

    [DllImport("kernel32.dll", EntryPoint = "GetShortPathNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathName(string longPath, [Out] char[] buffer, uint size);

    internal static string ShortPath(string p)
    {
        var buf = new char[1024];
        var n = GetShortPathName(p, buf, (uint)buf.Length);
        return n == 0 || n >= buf.Length ? p : new string(buf, 0, (int)n);
    }

    private static void Cmd(string args)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c " + args) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.WaitForExit(30000);
        Assert.True(p.ExitCode == 0, args + ": " + p.StandardError.ReadToEnd() + p.StandardOutput.ReadToEnd());
    }

    private static string Junction(string link, string target)
    {
        Cmd($"mklink /J \"{link}\" \"{target}\"");
        return link;
    }

    private WritePolicy Policy(string root, string doc, string guid = "abc", string expires = "2099-01-01T00:00:00Z", IPathIdentity? identity = null)
    {
        var p = Path.Combine(_base, "policy-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(p, new JsonObject
        {
            ["schema"] = "cadmcp-host-policy-v1", ["write_enabled"] = true, ["allowed_roots"] = new JsonArray(root),
            ["scopes"] = new JsonArray(new JsonObject
            {
                ["document_path"] = doc, ["creation_guid"] = guid, ["operations"] = new JsonArray("model.*"), ["expires_utc"] = expires,
                ["approved_by"] = "operator",
            }),
        }.ToJsonString());
        return WritePolicy.Load(p, identity);          // null: the system identity check (PathIdentity.Default)
    }

    private static string? Refused(WritePolicy pol, string doc, string guid = "abc")
    {
        try { pol.Authorize("model.create_level", doc, guid, DateTimeOffset.UtcNow); return null; }
        catch (HostError e) { Assert.Equal(ErrorCodes.WriteNotApproved, e.Code); return (string?)e.Details?["path_identity"] ?? e.Message; }
    }

    [WindowsFact]
    public void RealFileByItsRealPathIsAuthorizedCaseInsensitively()
    {
        var pol = Policy(Stand, Fixture);
        Assert.Null(Refused(pol, Fixture));
        Assert.Null(Refused(pol, Fixture.ToUpperInvariant()));
        Assert.True(pol.IsDisposable(Fixture));
        Assert.Null(PathIdentity.Default.Refusal(Fixture));
    }

    [WindowsFact]
    public void MissingFileOrDirectoryIsRefused()
    {
        var missing = Path.Combine(Stand, "fixtures", "absent.rvt");
        Assert.Contains("cannot be opened", Refused(Policy(Stand, missing), missing));
        Assert.False(Policy(Stand, missing).IsDisposable(missing));
        var dir = Path.Combine(Stand, "fixtures");
        Assert.Contains("directory", PathIdentity.Default.Refusal(dir));
    }

    [WindowsFact]
    public void JunctionInsideTheRootToAnotherFolderIsRefused()
    {
        var link = Junction(Path.Combine(Stand, "fixtures", "jlink"), Path.GetDirectoryName(Customer)!);
        var viaLink = Path.Combine(link, "Project.rvt");
        Assert.True(File.Exists(viaLink));                                  // the customer model is reachable under the root
        Assert.True(WritePolicy.IsUnder(viaLink, Stand));                    // lexically inside: the old check passed
        var pol = Policy(Stand, viaLink);
        Assert.Contains("another location", Refused(pol, viaLink));
        Assert.Null(Refused(Policy(Stand, viaLink, identity: TestPaths.Lexical), viaLink));   // before REAUD-008: authorized
        Assert.False(pol.IsDisposable(viaLink));
        Assert.NotNull(Refused(pol, Customer));                              // the real path is outside the root
    }

    [WindowsFact]
    public void RootThatIsItselfAJunctionIsRefused()
    {
        var root = Junction(Path.Combine(_base, "standj"), Path.GetDirectoryName(Customer)!);
        var doc = Path.Combine(root, "Project.rvt");
        Assert.Contains("another location", Refused(Policy(root, doc), doc));
        Assert.Null(Refused(Policy(root, doc, identity: TestPaths.Lexical), doc));             // before REAUD-008: authorized
    }

    [WindowsFact]
    public void HardLinkIsRefused()
    {
        var link = Path.Combine(Stand, "fixtures", "HL.rvt");
        Assert.True(CreateHardLink(link, Customer, IntPtr.Zero), "CreateHardLink: Win32 error " + Marshal.GetLastPInvokeError());
        Assert.Contains("hard links", Refused(Policy(Stand, link), link));
        Assert.Null(Refused(Policy(Stand, link, identity: TestPaths.Lexical), link));           // before REAUD-008: authorized
        Assert.Contains("hard links", PathIdentity.Default.Refusal(Fixture.Replace("QA.rvt", "HL.rvt")));
    }

    [WindowsFact]
    public void DotDotOutsideTheRootIsRefusedEvenWhenTheScopeNamesIt()
    {
        var dotted = Path.Combine(Stand, "..", "outside", "customer", "Project.rvt");
        Assert.True(File.Exists(dotted));
        var pol = Policy(Stand, dotted);
        Assert.Contains("outside every allowed root", Refused(pol, dotted));
        Assert.False(pol.IsDisposable(dotted));
    }

    [WindowsFact]
    public void ExpiredScopeWrongGuidAndOutsideRootStayRefusedForARealFile()
    {
        Assert.Contains("no unexpired operator scope", Refused(Policy(Stand, Fixture, expires: "2020-01-01T00:00:00Z"), Fixture));
        Assert.Contains("no unexpired operator scope", Refused(Policy(Stand, Fixture), Fixture, guid: "wrong"));
        Assert.Contains("outside every allowed root", Refused(Policy(Stand, Customer), Customer));
    }

    [SymlinkFact]
    public void FileAndDirectorySymbolicLinksAreRefused()
    {
        var fileLink = Path.Combine(Stand, "fixtures", "SL.rvt");
        File.CreateSymbolicLink(fileLink, Customer);
        Assert.Contains("another location", Refused(Policy(Stand, fileLink), fileLink));
        var dirLink = Path.Combine(Stand, "fixtures", "sdir");
        Directory.CreateSymbolicLink(dirLink, Path.GetDirectoryName(Customer)!);
        var viaDir = Path.Combine(dirLink, "Project.rvt");
        Assert.Contains("another location", Refused(Policy(Stand, viaDir), viaDir));
    }

    [ShortNameFact]
    public void ShortNameIsTheSameCanonicalPathNotAnEscape()
    {
        // Path.GetFullPath expands 8.3 names, so a short name is normalized to the long path of the SAME file: it is
        // authorized exactly when the long path is (scope and root compared after expansion), never more
        var longDir = Path.Combine(Stand, "fixtures", "long folder name for 8dot3");
        Directory.CreateDirectory(longDir);
        var doc = Path.Combine(longDir, "QA.rvt");
        File.WriteAllBytes(doc, Array.Empty<byte>());
        var shortDoc = Path.Combine(ShortPath(longDir), "QA.rvt");
        Assert.NotEqual(doc, shortDoc, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(WritePolicy.NormalizePath(doc), WritePolicy.NormalizePath(shortDoc), StringComparer.OrdinalIgnoreCase);
        Assert.Null(Refused(Policy(Stand, doc), shortDoc));
        Assert.Null(Refused(Policy(Stand, shortDoc), doc));
        Assert.Contains("no unexpired operator scope", Refused(Policy(Stand, Fixture), shortDoc));
        Assert.Null(PathIdentity.Default.Refusal(shortDoc));
    }

    [SubstFact]
    public void SubstDriveIsRefused()
    {
        var letter = "PQRSTUVWXYZ".Select(c => c + ":").First(d => !Directory.Exists(d + "\\"));
        Cmd($"subst {letter} \"{Stand}\"");
        try
        {
            var viaSubst = letter + "\\fixtures\\QA.rvt";
            Assert.True(File.Exists(viaSubst));
            Assert.Contains("another location", Refused(Policy(letter + "\\", viaSubst), viaSubst));
        }
        finally { Cmd($"subst {letter} /d"); }
    }

    [Fact]
    public void NothingIsVerifiedOutsideWindows()
    {
        Assert.NotNull(new UnverifiablePathIdentity().Refusal(@"C:\stand\QA.rvt"));
        Assert.NotNull(PathIdentity.Default);
    }
}
