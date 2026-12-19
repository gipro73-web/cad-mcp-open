namespace CadMcp.Host.Core.Collector;

/// <summary>
/// Decision returned by <see cref="CollectorDialogPolicy"/> for a Revit dialog shown during read-only collection.
/// </summary>
public sealed record CollectorDialogDecision(
    bool ShouldOverride,
    int? OverrideResult,
    bool IsBlocking,
    string Action,
    string Reason);

/// <summary>
/// Structured diagnostic record for any Revit dialog observed during read-only collection.
/// </summary>
public sealed record CollectorDialogRecord(
    string DialogId,
    string DialogType,
    string? Message,
    bool Overridden,
    int? OverrideResult,
    bool Blocking,
    string Action,
    string Reason);

/// <summary>
/// Fail-closed dialog policy for <c>CadMcp.RevitCollector</c> (DM04-OBS-02).
/// By default, NO dialog is automatically overridden (empty allowlist). Even if a caller configures a
/// narrow allowlist of documented safe informational read-only dialog IDs, security/load/save/close
/// dialogs are unconditionally refused and fail collection closed with diagnostics.
/// </summary>
public sealed class CollectorDialogPolicy
{
    private static readonly string[] ForbiddenIdTokens =
    [
        "security",
        "addin",
        "unsigned",
        "certificate",
        "trust",
        "load",
        "save",
        "close",
        "discard",
        "workshar",
        "central",
        "upgrade",
    ];

    private readonly Dictionary<string, int> _allowlist;

    /// <summary>Default fail-closed policy: zero automatic dialog overrides.</summary>
    public static CollectorDialogPolicy Default { get; } = new(null);

    public CollectorDialogPolicy(IReadOnlyDictionary<string, int>? explicitInformationalAllowlist)
    {
        _allowlist = new Dictionary<string, int>(StringComparer.Ordinal);
        if (explicitInformationalAllowlist is null)
            return;

        foreach (var (dialogId, result) in explicitInformationalAllowlist)
        {
            if (string.IsNullOrWhiteSpace(dialogId))
                throw new ArgumentException("Allowlisted dialog ID must be non-empty.", nameof(explicitInformationalAllowlist));
            if (IsForbiddenSecurityOrMutationDialog(dialogId))
                throw new ArgumentException($"Refusing to allowlist security/load/save/mutation dialog ID '{dialogId}'.", nameof(explicitInformationalAllowlist));
            _allowlist[dialogId.Trim()] = result;
        }
    }

    public IReadOnlyDictionary<string, int> Allowlist => _allowlist;

    public CollectorDialogDecision Evaluate(string? dialogId, string? dialogType = null, string? message = null)
    {
        var id = dialogId?.Trim() ?? "";
        if (string.IsNullOrEmpty(id))
        {
            return new CollectorDialogDecision(
                ShouldOverride: false,
                OverrideResult: null,
                IsBlocking: true,
                Action: "refused_fail_closed",
                Reason: "Dialog has no DialogId; blanket automatic acceptance is forbidden.");
        }

        if (IsForbiddenSecurityOrMutationDialog(id) || IsForbiddenSecurityOrMutationDialog(message))
        {
            return new CollectorDialogDecision(
                ShouldOverride: false,
                OverrideResult: null,
                IsBlocking: true,
                Action: "refused_security_or_mutation",
                Reason: $"Dialog '{id}' matches security/load/save/mutation guard; never auto-accepted.");
        }

        if (_allowlist.TryGetValue(id, out var permittedResult))
        {
            return new CollectorDialogDecision(
                ShouldOverride: true,
                OverrideResult: permittedResult,
                IsBlocking: false,
                Action: "allowlisted_informational_override",
                Reason: $"Dialog '{id}' is explicitly allowlisted with permitted result {permittedResult}.");
        }

        return new CollectorDialogDecision(
            ShouldOverride: false,
            OverrideResult: null,
            IsBlocking: true,
            Action: "refused_fail_closed",
            Reason: $"Unexpected dialog '{id}' ({dialogType ?? "unknown"}) is not allowlisted; failing closed.");
    }

    public static bool IsForbiddenSecurityOrMutationDialog(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        foreach (var token in ForbiddenIdTokens)
        {
            if (text.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
