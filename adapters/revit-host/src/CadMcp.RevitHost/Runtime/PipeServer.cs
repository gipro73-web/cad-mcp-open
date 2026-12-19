using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using CadMcp.Host.Core;

namespace CadMcp.RevitHost;

/// <summary>
/// Local NDJSON transport. The pipe DACL grants access only to the current Windows user and
/// explicitly denies the NETWORK logon SID; no token or secret is written to disk. Limitation:
/// any process of the same Windows user can connect — host-side allowlist, read-only default,
/// operator write scopes and document checks are therefore enforced here, not in the facade.
/// </summary>
internal sealed class PipeServer
{
    private readonly string _name;
    private readonly HostRuntime _runtime;
    private volatile bool _running;
    private Thread? _accept;

    public PipeServer(string name, HostRuntime runtime)
    {
        _name = name;
        _runtime = runtime;
    }

    public void Start()
    {
        _running = true;
        _accept = new Thread(AcceptLoop) { IsBackground = true, Name = "CadMcp.PipeAccept" };
        _accept.Start();
    }

    public void Stop()
    {
        _running = false;
        try
        {
            using var c = new NamedPipeClientStream(".", _name, PipeDirection.InOut);
            c.Connect(200); // unblock WaitForConnection
        }
        catch { }
    }

    private NamedPipeServerStream CreateInstance()
    {
        var me = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("no user SID");
        var sec = new PipeSecurity();
        sec.SetOwner(me);
        sec.AddAccessRule(new PipeAccessRule(me, PipeAccessRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        return NamedPipeServerStreamAcl.Create(_name, PipeDirection.InOut, 4, PipeTransmissionMode.Byte,
            PipeOptions.None, 0, 0, sec);
    }

    private void AcceptLoop()
    {
        while (_running)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = CreateInstance();
                server.WaitForConnection();
                if (!_running) { server.Dispose(); break; }
                var conn = server;
                new Thread(() => Serve(conn)) { IsBackground = true, Name = "CadMcp.PipeConn" }.Start();
            }
            catch (Exception ex)
            {
                HostLog.Write("accept error: " + ex.Message);
                server?.Dispose();
                Thread.Sleep(250);
            }
        }
    }

    private void Serve(NamedPipeServerStream stream)
    {
        var session = new Session();
        try
        {
            using (stream)
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false), 8192, leaveOpen: true) { AutoFlush = true, NewLine = "\n" })
            {
                // S4 (AUD-025): request lines are bounded in UTF-8 bytes (read through a buffer), responses by PipeFraming
                var input = new BufferedStream(stream, 8192);
                while (_running && stream.IsConnected)
                {
                    var line = PipeFraming.ReadLine(input, Protocol.MaxLineBytes, out var overflow);
                    if (line == null) break;
                    if (overflow)
                    {
                        writer.WriteLine(Protocol.Fail(null, new HostError(ErrorCodes.BadRequest,
                            $"Request exceeds {Protocol.MaxLineBytes} bytes (UTF-8); the connection is closed.")).ToJsonString());
                        break;
                    }
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    JsonObject? req;
                    try { req = JsonNode.Parse(line) as JsonObject; }
                    catch { req = null; }
                    var resp = req == null
                        ? Protocol.Fail(null, new HostError(ErrorCodes.BadRequest, "Request must be one JSON object per line."))
                        : _runtime.Handle(req, session);
                    var text = PipeFraming.BoundResponse(resp, Protocol.MaxResponseBytes, out var bytes, out var omitted);
                    if (omitted)
                        HostLog.Write($"response {(string?)resp["id"]} ({(string?)req?["op"]}) of {bytes} bytes exceeds {Protocol.MaxResponseBytes}: payload omitted, outcome kept");
                    writer.WriteLine(text);
                }
            }
        }
        catch (IOException) { }
        catch (Exception ex) { HostLog.Write("serve error: " + ex.Message); }
    }
}
