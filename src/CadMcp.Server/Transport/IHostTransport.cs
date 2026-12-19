using System.Text.Json.Nodes;

namespace CadMcp.Server.Transport;

public static class TransportOutcomes
{
    public const string NotSent = "not_sent";
    public const string NoModelChange = "no_model_change";
    public const string Unknown = "unknown";
}

public interface IHostTransport : IDisposable
{
    Task<JsonObject> RequestAsync(
        string op,
        JsonObject args,
        string? idempotencyKey = null,
        string? expectedDocumentId = null,
        int? timeoutMs = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Transport failure with explicit outcome classification matching core/cadmcp/transport.py (REAUD-002):
/// <c>not_sent</c> (refused before anything was written), <c>no_model_change</c> (read or host line rejection),
/// or <c>unknown</c> (write that may have reached the host; caller must query revit_operation_status).
/// </summary>
public sealed class TransportException : Exception
{
    public string Code { get; }
    public string? RequestId { get; }
    public string Outcome { get; }

    public TransportException(
        string code,
        string message,
        string? requestId = null,
        string outcome = TransportOutcomes.NotSent,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
        RequestId = requestId;
        Outcome = outcome;
    }
}

/// <summary>
/// A pipe read or write did not finish before its deadline (pending I/O cancelled).
/// </summary>
public sealed class PipeTimeoutException : Exception
{
    public PipeTimeoutException(string message = "Pipe I/O timed out.", Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public interface IPipeIo : IDisposable
{
    ValueTask WriteAsync(ReadOnlyMemory<byte> data, TimeSpan timeout, CancellationToken cancellationToken);
    /// <summary>Reads up to <paramref name="buffer"/> bytes; returns 0 when the host closed the connection.</summary>
    ValueTask<int> ReadAsync(Memory<byte> buffer, TimeSpan timeout, CancellationToken cancellationToken);
    void Close();
}
