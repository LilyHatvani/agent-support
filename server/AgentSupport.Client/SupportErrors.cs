using System.Text.Json.Serialization;

namespace AgentSupport.Client;

/// <summary>Every error Support answers: <c>{ "code": "…", "message": "…", "currentStatus"?: "…" }</c>.</summary>
public sealed record SupportErrorBody
{
    [JsonPropertyName("code")]
    public required string Code { get; init; }

    [JsonPropertyName("message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; init; }

    /// <summary>A refused transition's 409 carries the ticket's current status.</summary>
    [JsonPropertyName("currentStatus")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CurrentStatus { get; init; }
}

/// <summary>Every error code the plan names, in one place for both sides.</summary>
public static class SupportErrorCodes
{
    // Authorization (Support.Core AuthorizationCodes holds the same values; a contract test pins them equal).
    public const string NotFound = "not_found";
    public const string TokenStale = "token_stale";
    public const string Unauthorized = "unauthorized";
    public const string InvalidRequest = "invalid_request";
    public const string MissingCapability = "missing_capability";
    public const string CapabilityCheckUnavailable = "capability_check_unavailable";
    public const string TenantNotActive = "tenant_not_active";
    public const string TenantProvisioning = "tenant_provisioning";
    public const string TenantActive = "tenant_active";

    // The status machine (Support.Core LifecycleCodes).
    public const string InvalidTransition = "transition_not_allowed";
    public const string TicketClosed = "ticket_closed";
    public const string TicketRedacted = "ticket_redacted";
    public const string TicketNotClosed = "ticket_not_closed";
    public const string ReopenAlreadyRequested = "reopen_already_requested";
    public const string NoReopenRequest = "reopen_not_requested";
    public const string NoteRequired = "note_required";
    public const string InternalRequiresStaff = "internal_requires_staff";

    // References.
    public const string InvalidRef = "ref_invalid";
    public const string TooManyRefs = "too_many_refs";
    public const string RefNotAllowed = "ref_not_allowed";

    /// <summary>
    /// 409 on <c>activate</c>: the migrator's attestation doesn't say the platform's ticket store is frozen (<c>support</c>) and a
    /// final delta changed nothing item 5).
    /// </summary>
    public const string ActivationUnattested = "activation_unattested";

    // The platform's mint.
    public const string SupportTokenUnavailable = "support_token_unavailable";

    /// <summary>The service gate is unconfigured (fail closed).</summary>
    public const string InternalApiDisabled = "internal_api_disabled";
}

/// <summary>Support answered a refusal (<see cref="Status"/>, <see cref="Code"/>).</summary>
public class SupportServiceException(int status, string code, string message, string? currentStatus = null, Exception? inner = null)
    : Exception(message, inner)
{
    public int Status { get; } = status;
    public string Code { get; } = code;

    /// <summary>A refused transition's current status, when the answer carried one.</summary>
    public string? CurrentStatus { get; } = currentStatus;
}

/// <summary>Support couldn't be reached, didn't answer in time, or answered 503.</summary>
public sealed class SupportServiceUnavailableException(int status, string code, string message, Exception? inner = null)
    : SupportServiceException(status, code, message, null, inner);
