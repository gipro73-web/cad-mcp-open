using System.IO.Pipes;
using System.Runtime.Versioning;
using CadMcp.Host.Core;

namespace CadMcp.Server.Transport;

/// <summary>
/// Local Windows named-pipe client using overlapped (asynchronous) I/O so every read and write
/// can be abandoned at a deadline without leaking or deadlocking on a hung host.
/// Fails closed off Windows.
/// </summary>
public sealed class WindowsPipeIo : IPipeIo
{
    private const int ErrorBrokenPipe = 109;
    private const int ErrorPipeNotConnected = 233;

    private NamedPipeClientStream? _stream;

    private WindowsPipeIo(NamedPipeClientStream stream)
    {
        _stream = stream;
    }

    public static string Discover(int? pid = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new TransportException("HOST_UNAVAILABLE", "The Revit host transport is available on Windows only.");

        var names = Directory.GetFiles(@"\\.\pipe\")
            .Select(p => p.StartsWith(@"\\.\pipe\", StringComparison.OrdinalIgnoreCase) ? p[@"\\.\pipe\".Length..] : Path.GetFileName(p))
            .Where(n => n.StartsWith(Protocol.PipePrefix, StringComparison.Ordinal))
            .ToList();

        if (pid.HasValue)
        {
            var want = $"{Protocol.PipePrefix}{pid.Value}";
            if (!names.Contains(want, StringComparer.Ordinal))
                throw new TransportException("HOST_UNAVAILABLE", $"No CadMcp host pipe for Revit pid {pid.Value}.");
            return want;
        }

        if (names.Count == 0)
            throw new TransportException("HOST_UNAVAILABLE", "No running Revit with the CadMcp host was found.");
        if (names.Count > 1)
        {
            names.Sort(StringComparer.Ordinal);
            throw new TransportException("TARGET_AMBIGUOUS", $"Several Revit hosts are running ({string.Join(", ", names)}); pass --pid.");
        }

        return names[0];
    }

    public static IPipeIo Open(string pipeName, int connectWaitMs = PipeHostClient.DefaultConnectWaitMs)
    {
        if (!OperatingSystem.IsWindows())
            throw new TransportException("HOST_UNAVAILABLE", "The Revit host transport is available on Windows only.");

        return OpenWindows(pipeName, connectWaitMs);
    }

    [SupportedOSPlatform("windows")]
    private static IPipeIo OpenWindows(string pipeName, int connectWaitMs)
    {
        var deadline = Environment.TickCount64 + Math.Max(1, connectWaitMs);
        Exception? last = null;

        while (true)
        {
            var remaining = (int)Math.Max(1, deadline - Environment.TickCount64);
            var slice = Math.Min(remaining, 250);
            var stream = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                stream.Connect(slice);
                return new WindowsPipeIo(stream);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException)
            {
                stream.Dispose();
                last = ex;
                if (Environment.TickCount64 >= deadline)
                    throw new TransportException("HOST_UNAVAILABLE", $"Cannot open {pipeName}: {ex.Message}", innerException: ex);
                Thread.Sleep(Math.Min(100, (int)Math.Max(1, deadline - Environment.TickCount64)));
            }
            catch (Exception ex)
            {
                stream.Dispose();
                throw new TransportException("HOST_UNAVAILABLE", $"Cannot open {pipeName}: {ex.Message}", innerException: ex);
            }
        }
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var stream = _stream ?? throw new IOException("pipe closed");
        if (timeout <= TimeSpan.Zero)
            throw new PipeTimeoutException();

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            await stream.WriteAsync(data, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new PipeTimeoutException("Pipe write timed out.", ex);
        }
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var stream = _stream ?? throw new IOException("pipe closed");
        if (timeout <= TimeSpan.Zero)
            throw new PipeTimeoutException();

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            return await stream.ReadAsync(buffer, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new PipeTimeoutException("Pipe read timed out.", ex);
        }
        catch (IOException ex) when (IsBrokenPipe(ex, stream))
        {
            return 0;
        }
        catch (ObjectDisposedException)
        {
            return 0;
        }
    }

    private static bool IsBrokenPipe(IOException ex, NamedPipeClientStream stream)
    {
        var win32 = ex.HResult & 0xFFFF;
        return win32 is ErrorBrokenPipe or ErrorPipeNotConnected || !stream.IsConnected;
    }

    public void Close()
    {
        var stream = Interlocked.Exchange(ref _stream, null);
        if (stream is not null)
        {
            try { stream.Dispose(); }
            catch (IOException) { }
        }
    }

    public void Dispose() => Close();
}
