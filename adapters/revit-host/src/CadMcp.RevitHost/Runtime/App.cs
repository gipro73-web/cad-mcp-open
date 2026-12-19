using Autodesk.Revit.UI;
using CadMcp.Host.Core;

namespace CadMcp.RevitHost;

/// <summary>Revit entry point. Starts the local pipe transport and the ExternalEvent executor.</summary>
public sealed class App : IExternalApplication
{
    internal static HostRuntime? Runtime;
    internal static HostLifecycleController? Lifecycle;

    public Result OnStartup(UIControlledApplication application)
    {
        try
        {
            // STABILIZATION-01 S2 (AUD-013): the dispatch registry is verified before the transport starts. A duplicate,
            // missing or not-allowed handler (e.g. a test hook in a production build) leaves the host without a pipe.
            try
            {
                var reg = Ops.Registry;
                HostLog.Write($"operation registry: build {Ops.Build.Name}, {reg.Operations.Count} of {OperationCatalog.All.Count} catalog operations exposed");
            }
            catch (OperationRegistryException ex)
            {
                HostLog.Write("startup refused (host transport not started): " + string.Join(" | ", ex.Problems));
                return Result.Succeeded;
            }
            Runtime = new HostRuntime(application);
            Runtime.Start();
            Lifecycle = HostLifecycleController.TryCreate(application, Runtime);
            Lifecycle?.Start();
            HostLog.Write($"started pid={Environment.ProcessId} pipe={Runtime.PipeName}");
            // KR-06: optional updater for derived tag parameters (acts only on documents with a tag parameter map)
            try
            {
                TagParamUpdater.Register(application.ActiveAddInId);
                application.ControlledApplication.DocumentOpened += (_, a) =>
                {
                    try { TagParamUpdater.SyncDocumentTriggers(a.Document); } catch (Exception ex) { HostLog.Write("tag triggers: " + ex); }
                };
                // AUD-022: per-document updater state and trigger bookkeeping end with the document
                application.ControlledApplication.DocumentClosing += (_, a) =>
                {
                    try { TagParamUpdater.ForgetDocument(a.Document); } catch (Exception ex) { HostLog.Write("tag updater forget: " + ex); }
                };
                HostLog.Write("tag parameter updater registered (optional)");
            }
            catch (Exception ex) { HostLog.Write("tag parameter updater not registered: " + ex.Message); }
        }
        catch (Exception ex)
        {
            HostLog.Write("startup failed: " + ex);
        }
        return Result.Succeeded;
    }

    public Result OnShutdown(UIControlledApplication application)
    {
        try { Lifecycle?.Stop(); } catch { }
        try { TagParamUpdater.Unregister(application.ActiveAddInId); } catch { }
        try { Runtime?.Stop(); } catch { }
        HostLog.Write("stopped");
        return Result.Succeeded;
    }
}

internal static class HostPaths
{
    public static string Root =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CadMcp", "host");
}

/// <summary>Plain diagnostic log; never contains document content beyond ids/titles, no secrets.</summary>
internal static class HostLog
{
    private static readonly object Gate = new();

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(HostPaths.Root);
                File.AppendAllText(Path.Combine(HostPaths.Root, "host.log"),
                    DateTime.UtcNow.ToString("o") + " " + message + Environment.NewLine);
            }
        }
        catch { }
    }
}
