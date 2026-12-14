namespace AgentSupport.Client.Wire;

// The adapter: the service → the platform, routes under /api/internal/support/ on the platform's private endpoint, with
// SUPPORT_ADAPTER_SECRET. The service is the caller, the platform the server; both build against these shapes.

/// <remarks>
/// The route prefix (the internal prefix + <c>/support/</c>) is the platform's to map, and the service's
/// base URL for it is its own configuration (<c>SUPPORT_ADAPTER_URL</c>, the URL registry's to classify): neither is typed in
/// this BCL-only client.
/// </remarks>
public static class SupportAdapter
{
    public const string SecretVariable = "SUPPORT_ADAPTER_SECRET";

    /// <summary>
    /// The header the adapter secret travels in: its own, never the platform hosts' shared-secret header, so the
    /// two secrets can't be mistaken for one another. The platform accepts it only under its adapter family and strips it on
    /// every path.
    /// </summary>
    public const string SecretHeader = "X-Support-Adapter-Secret";

    /// <summary>
    /// Optional on <c>notifications</c>: the outbox delivery's id, so a re-leased delivery creates its
    /// notification once. At most <see cref="MaxIdempotencyKeyLength"/> printable ASCII characters.
    /// </summary>
    public const string IdempotencyKeyHeader = "Idempotency-Key";

    public const int MaxIdempotencyKeyLength = 48;

    /// <summary>The adapter's route family under the platform's internal prefix: one path segment.</summary>
    public const string FamilySegment = "support";

    /// <summary>The service's call deadline for the adapter (5 s, no redirects, no proxy).</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary><c>identities/profile</c> takes at most this many subjects.</summary>
    public const int MaxProfileSubjects = 100;
}

/// <summary>
/// The adapter's answer vocabulary, as the platform writes it. Support.Core's <c>Capabilities</c> / standing
/// constants must equal these (the client references nothing of the engine, so the tests pin the equality).
/// </summary>
public static class SupportAdapterVocabulary
{
    public const string StandingOk = "ok";
    public const string StandingBanned = "banned";

    /// <summary>No the platform account holds the subject now. The platform hard-deletes accounts, so a subject Support learned from a valid token and no longer finds is deleted.</summary>
    public const string StandingDeleted = "deleted";

    /// <summary>The subject isn't a platform account id at all.</summary>
    public const string StandingUnknown = "unknown";

    public const string TicketView = "ticket.view";
    public const string TicketAct = "ticket.act";

    /// <summary><c>entity-refs/resolve</c>: the reference isn't one the adapter can parse.</summary>
    public const string RefInvalid = "invalid";

    /// <summary><c>entity-refs/resolve</c>: missing, deleted, private and not-yours are one answer (no existence oracle).</summary>
    public const string RefNotFound = "not_found";

    /// <summary><c>user-events</c> / <c>staff-events</c> kinds: the two ticket frames the platform event stream carries.</summary>
    public const string EventTicketStatus = "ticket_status";
    public const string EventTicketMessage = "ticket_message";

    /// <summary><c>notifications</c> kinds.</summary>
    public const string NotifyStaffReply = "staff_reply";
    public const string NotifyStatusChange = "status_change";
}

/// <summary><c>POST capabilities</c>.</summary>
public sealed record CapabilitiesRequest(string Sub);

/// <summary>
/// Live rights + roles + bans, no cache on the platform side. <see cref="Standing"/> is <c>ok|banned|deleted|unknown</c>;
/// anything but <c>ok</c> carries no capability. <see cref="Capabilities"/> holds <c>ticket.view</c> / <c>ticket.act</c>.
/// </summary>
public sealed record CapabilitiesResponse(string Standing, IReadOnlyList<string> Capabilities, string? DisplayName, string? AvatarUrl = null);

/// <summary><c>POST entity-refs/resolve</c>: each ref judged as the actor, now.</summary>
public sealed record EntityRefsResolveRequest(string ActorSub, IReadOnlyList<string> Refs);

/// <summary><see cref="Ok"/> only if the actor may see it now; <see cref="Reason"/> says why not.</summary>
public sealed record EntityRefResolution(string Ref, bool Ok, string? Label = null, string? Reason = null);

public sealed record EntityRefsResolveResponse(IReadOnlyList<EntityRefResolution> Results);

/// <summary><c>POST identities/profile</c> (at most <see cref="SupportAdapter.MaxProfileSubjects"/>).</summary>
public sealed record IdentitiesProfileRequest(IReadOnlyList<string> Subs);

/// <summary>A display name per subject, or <see cref="Deleted"/>.</summary>
public sealed record IdentityProfile(string Sub, string? DisplayName, bool Deleted);

public sealed record IdentitiesProfileResponse(IReadOnlyList<IdentityProfile> Profiles);

/// <summary><c>POST staff-members</c>: the accounts holding Tickets ≥ Act now (the assignee picker).</summary>
public sealed record StaffMember(string Sub, string? DisplayName);

public sealed record StaffMembersResponse(IReadOnlyList<StaffMember> Members);

/// <summary><c>POST staff-events</c>: re-published on the platform stream with <c>staff: TRUE</c> (Today keeps updating live).</summary>
public sealed record StaffEventRequest(string Kind, long Number, string? Status = null);

/// <summary><c>POST user-events</c>: <c>ticket_status|ticket_message</c> on the requester's the platform event stream.</summary>
public sealed record UserEventRequest(string Sub, string Kind, long Number, string? Status = null);

/// <summary>
/// <c>POST notifications</c>: <c>staff_reply|status_change</c>, a platform system notification linking
/// <c>support./tickets/{n}</c>. A masked or unknown author: <see cref="TriggeredBySub"/> null.
/// </summary>
public sealed record NotificationRequest(string Sub, string Kind, long Number, string? Status = null, string? TriggeredBySub = null);
