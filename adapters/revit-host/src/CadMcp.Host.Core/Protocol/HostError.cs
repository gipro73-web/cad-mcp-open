using System.Text.Json.Nodes;

namespace CadMcp.Host.Core;

/// <summary>Structured, non-retryable-by-default host error. Codes are stable API.</summary>
public sealed class HostError : Exception
{
    public string Code { get; }
    public JsonObject? Details { get; }
    public bool Retryable { get; }

    public HostError(string code, string message, JsonObject? details = null, bool retryable = false) : base(message)
    {
        Code = code;
        Details = details;
        Retryable = retryable;
    }

    public JsonObject ToJson() => new()
    {
        ["code"] = Code,
        ["message"] = Message,
        ["retryable"] = Retryable,
        ["details"] = Details?.DeepClone(),
    };
}

/// <summary>Stable error codes (kept in one place so facade/tests share them).</summary>
public static class ErrorCodes
{
    public const string SessionRequired = "SESSION_REQUIRED";
    public const string ProtocolMismatch = "PROTOCOL_MISMATCH";
    public const string BadRequest = "BAD_REQUEST";
    public const string UnknownOperation = "UNKNOWN_OPERATION";
    public const string NoDocument = "NO_ACTIVE_DOCUMENT";
    public const string DocumentUnconfirmed = "DOCUMENT_UNCONFIRMED";
    public const string DocumentChanged = "DOCUMENT_CHANGED";
    public const string WriteNotApproved = "WRITE_NOT_APPROVED";
    public const string IdempotencyKeyRequired = "IDEMPOTENCY_KEY_REQUIRED";
    public const string IdempotencyConflict = "IDEMPOTENCY_CONFLICT";
    public const string OperationPending = "OPERATION_PENDING";
    public const string TimeoutQueued = "TIMEOUT_QUEUED";
    public const string NotFound = "NOT_FOUND";
    public const string Ambiguous = "AMBIGUOUS";
    public const string AlphabetMismatch = "NAME_ALPHABET_MISMATCH";
    public const string IdNameMismatch = "ID_NAME_MISMATCH";
    public const string NameConflict = "NAME_CONFLICT";
    public const string NotOwned = "NOT_OWNED";
    public const string ManualEditDetected = "MANUAL_EDIT_DETECTED";
    public const string UnitMismatch = "UNIT_MISMATCH";
    public const string MaterialMismatch = "MATERIAL_MISMATCH";
    public const string PostconditionFailed = "POSTCONDITION_FAILED";
    public const string ParameterReadOnly = "PARAMETER_READ_ONLY";
    public const string InvalidHost = "INVALID_HOST";
    public const string TransactionNotCommitted = "TRANSACTION_NOT_COMMITTED";
    public const string RevitApiError = "REVIT_API_ERROR";
    public const string Unsupported = "UNSUPPORTED";
    public const string CascadeBlocked = "CASCADE_BLOCKED";          // IA-07: unwanted cascade, whole operation rolled back
    public const string OutcomeUnknown = "OUTCOME_UNKNOWN";          // IA-06: in-doubt write that cannot be reconciled; blocking
    public const string ReceiptWriteFailed = "RECEIPT_WRITE_FAILED"; // IA-06: committed in Revit, receipt not durable
}
