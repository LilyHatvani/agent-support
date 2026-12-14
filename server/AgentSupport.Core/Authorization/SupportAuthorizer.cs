using AgentSupport.Core.Tenants;
using AgentSupport.Core.Tickets;

namespace AgentSupport.Core.Authorization;

/// <summary>The engine's refusal codes for authorization (each also in <c>Support.Client</c>'s <c>SupportErrorCodes</c>).</summary>
public static class AuthorizationCodes
{
    /// <summary>404: no such tenant for this caller, no such ticket, or not theirs: one answer for all (no oracle).</summary>
    public const string NotFound = "not_found";

    /// <summary>401: a write whose token was minted more than 60 s ago; the console re-mints and retries once.</summary>
    public const string TokenStale = "token_stale";

    /// <summary>401: a service caller on a route outside its set (the secret gate's one answer).</summary>
    public const string Unauthorized = "unauthorized";

    /// <summary>400: a service request carrying a claim its caller or route may not make.</summary>
    public const string InvalidRequest = "invalid_request";

    /// <summary>403: staff route without the capability it needs (View-only staff on every write).</summary>
    public const string MissingCapability = "missing_capability";

    /// <summary>503: the adapter couldn't be asked; staff routes fail closed (requester routes are unaffected).</summary>
    public const string CapabilityCheckUnavailable = "capability_check_unavailable";

    /// <summary>409: a write while the tenant isn't active.</summary>
    public const string TenantNotActive = "tenant_not_active";

    /// <summary>409: a read while the tenant is still being migrated into (the console shows the moving notice).</summary>
    public const string TenantProvisioning = "tenant_provisioning";

    /// <summary>409: ingest into a tenant that is already active.</summary>
    public const string TenantActive = "tenant_active";
}

/// <summary>What the evaluator decided.</summary>
public abstract record SupportDecision
{
    private SupportDecision() { }

    /// <summary>
    /// Go ahead, in <paramref name="Tenant"/>, as <paramref name="Audience"/> (null for a service route), with the
    /// capability answer it was judged on (staff only).
    /// </summary>
    public sealed record Allowed(SupportTenant Tenant, SupportAudience? Audience, CapabilitySnapshot? Capabilities = null) : SupportDecision;

    public sealed record Refused(int HttpStatus, string Code) : SupportDecision;
}

/// <summary>
/// The authorization evaluator: tenant + audience + capability, in a fixed order, from nothing but what a
/// validated credential established and what the store and the adapter answered. No client field (tenant id, user id,
/// role, <c>isStaff</c>) is an input, with one named exception: the <c>bot</c> caller's Discord facts, a trusted
/// service claim under that caller's own secret, used only for Discord staff authority on its Discord routes
/// (<see cref="ServiceCallers.DiscordFactRoutes"/>).
/// </summary>
public static class SupportAuthorizer
{
    /// <summary>A write needs a token minted within this long (the CommunityTokenGate precedent).</summary>
    public static readonly TimeSpan WriteFreshness = TimeSpan.FromSeconds(60);

    /// <summary>
    /// A person's route. Order: tenant (404) → token freshness for a write (401) → tenant state (409) → for staff, the
    /// capability answer (503 when unavailable or too old for the access, 403 without the capability).
    /// </summary>
    public static SupportDecision AuthorizePerson(
        TenantResolution tenant,
        SupportCaller.Person caller,
        SupportAudience audience,
        AccessKind access,
        CapabilityLookup? capabilities,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(caller);

        if (tenant is not TenantResolution.Resolved { Tenant: var resolved }) return NotFound();
        if (access == AccessKind.Write && caller.IssuedAt < now - WriteFreshness)
            return new SupportDecision.Refused(401, AuthorizationCodes.TokenStale);

        if (StateRefusal(resolved.State, access == AccessKind.Write ? ServiceRouteClass.Write : ServiceRouteClass.Read) is { } refused)
            return refused;

        if (audience == SupportAudience.Requester) return new SupportDecision.Allowed(resolved, SupportAudience.Requester);

        var snapshot = capabilities switch
        {
            CapabilityLookup.Fresh fresh => fresh.Snapshot,
            // A read may reuse an answer up to 30 s old; a write never judges a reused one.
            CapabilityLookup.Cached cached when access == AccessKind.Read && cached.Age <= StaffCapabilityResolver.ReadReuse => cached.Snapshot,
            _ => null,
        };
        if (snapshot is null) return new SupportDecision.Refused(503, AuthorizationCodes.CapabilityCheckUnavailable);

        var needed = access == AccessKind.Write ? SupportCapabilities.TicketAct : SupportCapabilities.TicketView;
        return snapshot.Grants(needed)
            ? new SupportDecision.Allowed(resolved, SupportAudience.Staff, snapshot)
            : new SupportDecision.Refused(403, AuthorizationCodes.MissingCapability);
    }

    /// <summary>
    /// A requester route on one ticket: theirs, or the uniform 404. <paramref name="ticket"/> is what the
    /// tenant-filtered store found under the number, or null.
    /// </summary>
    public static bool RequesterOwns(SupportTicketRecord? ticket, SupportCaller.Person caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return ticket is not null && ticket.RequesterIdentityId == caller.IdentityId;
    }

    /// <summary>
    /// A platform service caller's route. Order: the route is in the caller's set (401, the secret gate's answer)
    /// → its claims are ones this caller and route may make (400) → the tenant is the reserved one (404) → the tenant's
    /// state admits the route's class (409).
    /// </summary>
    public static SupportDecision AuthorizeService(TenantResolution tenant, SupportCaller.Service caller, ServiceRoute route)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(caller);

        if (!ServiceCallers.Holds(caller.CallerId, route)) return new SupportDecision.Refused(401, AuthorizationCodes.Unauthorized);

        if (caller.DiscordFacts is not null
            && !(caller.CallerId == ServiceCallers.Bot && ServiceCallers.DiscordFactRoutes.Contains(route)))
            return new SupportDecision.Refused(400, AuthorizationCodes.InvalidRequest);
        // The migrator copies history; it never acts as a person.
        if (caller.ActorSub is not null && caller.CallerId == ServiceCallers.Importer)
            return new SupportDecision.Refused(400, AuthorizationCodes.InvalidRequest);

        if (tenant is not TenantResolution.Resolved { Tenant: var resolved }) return NotFound();
        // A caller that asserts a person may do so only on the integrated tenant.
        if (caller.ActorSub is not null && resolved.Kind != SupportTenantKind.Integrated) return NotFound();

        return (SupportDecision?)StateRefusal(resolved.State, ServiceCallers.ClassOf(route)) ?? new SupportDecision.Allowed(resolved, Audience: null);
    }

    /// <summary>
    /// Whether the caller's actor is Discord staff on this route: only <c>bot</c>, only on its Discord
    /// routes, only with facts for the server <paramref name="roles"/> configures. A person token never reaches here.
    /// </summary>
    public static bool IsDiscordStaff(SupportCaller.Service caller, ServiceRoute route, DiscordStaffRoles? roles)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return caller.CallerId == ServiceCallers.Bot
               && ServiceCallers.DiscordFactRoutes.Contains(route)
               && caller.DiscordFacts is { } facts
               && DiscordStaffRule.IsStaff(facts, roles);
    }

    /// <summary>
    /// The author role of a message captured in a ticket's Discord channel ("Authorship on the Discord
    /// transport"): staff per, the ticket's requester, or a participant. Null when the author has no the platform identity
    /// (an unlinked Discord account): today's bot drops that message, and so does Support.
    /// </summary>
    public static MessageAuthorRole? DiscordAuthorRole(
        SupportCaller.Service caller, DiscordStaffRoles? roles, SupportTicketRecord ticket, Guid? authorIdentityId)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(ticket);
        if (authorIdentityId is null) return null;
        if (IsDiscordStaff(caller, ServiceRoute.DiscordMessageCapture, roles)) return MessageAuthorRole.Staff;
        return authorIdentityId == ticket.RequesterIdentityId ? MessageAuthorRole.Requester : MessageAuthorRole.Participant;
    }

    /// <summary>
    /// A service filing that names a ticket appends to it only when the asserted person is its requester (today's
    /// check, <c>IntakeCommandExecutor</c>); otherwise the same 404 as a missing ticket. The store re-checks under the
    /// ticket's row lock.
    /// </summary>
    public static bool ActorOwns(SupportTicketRecord? ticket, Guid? actorIdentityId) =>
        ticket is not null && actorIdentityId is { } actor && ticket.RequesterIdentityId == actor;

    /// <summary>The tenant-state rule of for one route class.</summary>
    public static SupportDecision.Refused? StateRefusal(SupportTenantState state, ServiceRouteClass routeClass) => (state, routeClass) switch
    {
        (_, ServiceRouteClass.Always) => null,
        (SupportTenantState.Provisioning, ServiceRouteClass.Ingest) => null,
        (SupportTenantState.Active, ServiceRouteClass.Ingest) => new(409, AuthorizationCodes.TenantActive),
        (_, ServiceRouteClass.Ingest) => new(409, AuthorizationCodes.TenantNotActive),
        (SupportTenantState.Provisioning, ServiceRouteClass.Read) => new(409, AuthorizationCodes.TenantProvisioning),
        (_, ServiceRouteClass.Read) => null,
        (SupportTenantState.Active, ServiceRouteClass.Write) => null,
        (_, ServiceRouteClass.Write) => new(409, AuthorizationCodes.TenantNotActive),
        _ => throw new ArgumentOutOfRangeException(nameof(routeClass), routeClass, null),
    };

    private static SupportDecision.Refused NotFound() => new(404, AuthorizationCodes.NotFound);
}
