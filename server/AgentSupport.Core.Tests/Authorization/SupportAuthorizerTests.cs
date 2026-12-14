using AgentSupport.Core.Authorization;
using AgentSupport.Core.Tenants;
using AgentSupport.Core.Tickets;
using Xunit;

namespace AgentSupport.Core.Tests.Authorization;

/// <summary>
/// The tenant rule and the authorization evaluator, refusals
/// first: every wrong caller, tenant, state and capability answer has its exact status and code.
/// </summary>
public sealed class SupportAuthorizerTests
{
    private const string TrustedIssuer = "https://account.test";
    private static readonly DateTimeOffset Now = new(2026, 11, 6, 10, 0, 0, TimeSpan.Zero);
    private static readonly Guid Person = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");

    private static SupportTenant Tenant(
        SupportTenantState state = SupportTenantState.Active,
        string key = "main",
        SupportTenantKind kind = SupportTenantKind.Integrated,
        string? issuer = TrustedIssuer) => new()
    {
        Id = Guid.Parse("00000000-0000-0000-0000-0000000000e0"),
        Key = key,
        Kind = kind,
        GuildId = kind == SupportTenantKind.Community ? 123UL : null,
        State = state,
        Discoverable = kind == SupportTenantKind.Community,
        IdentityIssuer = issuer,
        CapabilitySource = kind == SupportTenantKind.Integrated ? SupportCapabilitySource.Adapter : SupportCapabilitySource.Members,
        AttachmentCeilingBytes = 50L * 1024 * 1024,
    };

    private static SupportCaller.Person Caller(TimeSpan? age = null) => new(TrustedIssuer, "42", Person, Now - (age ?? TimeSpan.FromSeconds(5)));

    private static CapabilityLookup Fresh(params string[] capabilities) =>
        new CapabilityLookup.Fresh(new CapabilitySnapshot(AccountStanding.Ok, capabilities.ToHashSet()));

    private static TenantResolution Resolved(SupportTenant tenant) => new TenantResolution.Resolved(tenant);

    private static SupportDecision.Refused Refused(SupportDecision decision) => Assert.IsType<SupportDecision.Refused>(decision);

    // ---- the tenant comes from the issuer ----

    [Fact]
    public void An_identity_resolves_only_to_the_tenant_its_issuer_is_bound_to()
    {
        var integrated = Tenant();

        Assert.Same(integrated, Assert.IsType<TenantResolution.Resolved>(TenantResolver.ForPerson(TrustedIssuer, "main", integrated)).Tenant);
        // naming any other tenant key: not found, never forbidden (no existence oracle)
        Assert.IsType<TenantResolution.NotFound>(TenantResolver.ForPerson(TrustedIssuer, "some-guild", integrated));
        Assert.IsType<TenantResolution.NotFound>(TenantResolver.ForPerson(TrustedIssuer, "MAIN", integrated));
    }

    [Fact]
    public void A_tenant_the_issuer_isnt_bound_to_is_not_found_even_if_the_store_answered_it()
    {
        Assert.IsType<TenantResolution.NotFound>(TenantResolver.ForPerson("https://evil.example", "main", Tenant()));
        Assert.IsType<TenantResolution.NotFound>(TenantResolver.ForPerson(TrustedIssuer, "main", Tenant(issuer: null)));
        Assert.IsType<TenantResolution.NotFound>(TenantResolver.ForPerson(TrustedIssuer, "main", null));
    }

    [Fact]
    public void Platform_service_callers_reach_only_the_integrated_tenant()
    {
        Assert.IsType<TenantResolution.Resolved>(TenantResolver.ForServiceCaller("main", Tenant()));
        Assert.IsType<TenantResolution.NotFound>(TenantResolver.ForServiceCaller("guild-x", Tenant(key: "guild-x", kind: SupportTenantKind.Community)));
        Assert.IsType<TenantResolution.NotFound>(TenantResolver.ForServiceCaller("main", null));
    }

    [Fact]
    public void An_unresolved_tenant_is_404_for_people_and_service_callers_alike()
    {
        var person = Refused(SupportAuthorizer.AuthorizePerson(TenantResolution.NotFound.Instance, Caller(), SupportAudience.Requester, AccessKind.Read, null, Now));
        var service = Refused(SupportAuthorizer.AuthorizeService(TenantResolution.NotFound.Instance, new SupportCaller.Service(ServiceCallers.Platform), ServiceRoute.Summary));

        Assert.Equal((404, AuthorizationCodes.NotFound), (person.HttpStatus, person.Code));
        Assert.Equal((404, AuthorizationCodes.NotFound), (service.HttpStatus, service.Code));
    }

    // ---- people ----

    [Fact]
    public void A_requester_needs_no_staff_capability_and_is_unaffected_by_the_adapter_being_down()
    {
        var decision = SupportAuthorizer.AuthorizePerson(
            Resolved(Tenant()), Caller(), SupportAudience.Requester, AccessKind.Write, CapabilityLookup.Unavailable.Instance, Now);

        var allowed = Assert.IsType<SupportDecision.Allowed>(decision);
        Assert.Equal(SupportAudience.Requester, allowed.Audience);
    }

    [Fact]
    public void A_write_with_a_token_older_than_a_minute_is_stale_but_a_read_is_not()
    {
        var stale = Refused(SupportAuthorizer.AuthorizePerson(
            Resolved(Tenant()), Caller(TimeSpan.FromSeconds(61)), SupportAudience.Requester, AccessKind.Write, null, Now));
        Assert.Equal((401, AuthorizationCodes.TokenStale), (stale.HttpStatus, stale.Code));

        Assert.IsType<SupportDecision.Allowed>(SupportAuthorizer.AuthorizePerson(
            Resolved(Tenant()), Caller(TimeSpan.FromSeconds(60)), SupportAudience.Requester, AccessKind.Write, null, Now));
        Assert.IsType<SupportDecision.Allowed>(SupportAuthorizer.AuthorizePerson(
            Resolved(Tenant()), Caller(TimeSpan.FromSeconds(290)), SupportAudience.Requester, AccessKind.Read, null, Now));
    }

    [Theory]
    [InlineData(SupportTenantState.Provisioning, AccessKind.Read, AuthorizationCodes.TenantProvisioning)]
    [InlineData(SupportTenantState.Provisioning, AccessKind.Write, AuthorizationCodes.TenantNotActive)]
    [InlineData(SupportTenantState.Suspended, AccessKind.Write, AuthorizationCodes.TenantNotActive)]
    public void A_tenant_that_isnt_active_refuses_people_by_state(SupportTenantState state, AccessKind access, string code)
    {
        foreach (var audience in new[] { SupportAudience.Requester, SupportAudience.Staff })
        {
            var refused = Refused(SupportAuthorizer.AuthorizePerson(
                Resolved(Tenant(state)), Caller(), audience, access, Fresh(SupportCapabilities.TicketView, SupportCapabilities.TicketAct), Now));
            Assert.Equal((409, code), (refused.HttpStatus, refused.Code));
        }
    }

    [Fact]
    public void A_suspended_tenant_still_serves_reads()
    {
        Assert.IsType<SupportDecision.Allowed>(SupportAuthorizer.AuthorizePerson(
            Resolved(Tenant(SupportTenantState.Suspended)), Caller(), SupportAudience.Staff, AccessKind.Read, Fresh(SupportCapabilities.TicketView), Now));
    }

    [Fact]
    public void View_only_staff_read_but_every_write_is_403()
    {
        var view = Fresh(SupportCapabilities.TicketView);

        Assert.IsType<SupportDecision.Allowed>(SupportAuthorizer.AuthorizePerson(Resolved(Tenant()), Caller(), SupportAudience.Staff, AccessKind.Read, view, Now));
        var write = Refused(SupportAuthorizer.AuthorizePerson(Resolved(Tenant()), Caller(), SupportAudience.Staff, AccessKind.Write, view, Now));
        Assert.Equal((403, AuthorizationCodes.MissingCapability), (write.HttpStatus, write.Code));
    }

    [Fact]
    public void A_person_with_no_capability_is_refused_the_staff_inbox()
    {
        var refused = Refused(SupportAuthorizer.AuthorizePerson(Resolved(Tenant()), Caller(), SupportAudience.Staff, AccessKind.Read, Fresh(), Now));
        Assert.Equal(403, refused.HttpStatus);
    }

    [Theory]
    [InlineData(AccountStanding.Banned)]
    [InlineData(AccountStanding.Deleted)]
    [InlineData(AccountStanding.Unknown)]
    public void Capabilities_mean_nothing_for_an_account_not_in_good_standing(AccountStanding standing)
    {
        var lookup = new CapabilityLookup.Fresh(new CapabilitySnapshot(standing, new HashSet<string> { SupportCapabilities.TicketView, SupportCapabilities.TicketAct }));
        var refused = Refused(SupportAuthorizer.AuthorizePerson(Resolved(Tenant()), Caller(), SupportAudience.Staff, AccessKind.Read, lookup, Now));
        Assert.Equal((403, AuthorizationCodes.MissingCapability), (refused.HttpStatus, refused.Code));
    }

    [Fact]
    public void Staff_routes_fail_closed_when_the_adapter_cant_answer()
    {
        foreach (var access in new[] { AccessKind.Read, AccessKind.Write })
        {
            var refused = Refused(SupportAuthorizer.AuthorizePerson(
                Resolved(Tenant()), Caller(), SupportAudience.Staff, access, CapabilityLookup.Unavailable.Instance, Now));
            Assert.Equal((503, AuthorizationCodes.CapabilityCheckUnavailable), (refused.HttpStatus, refused.Code));
        }
    }

    [Fact]
    public void A_reused_answer_serves_reads_up_to_30_seconds_and_never_a_write()
    {
        var snapshot = new CapabilitySnapshot(AccountStanding.Ok, new HashSet<string> { SupportCapabilities.TicketView, SupportCapabilities.TicketAct });

        Assert.IsType<SupportDecision.Allowed>(SupportAuthorizer.AuthorizePerson(
            Resolved(Tenant()), Caller(), SupportAudience.Staff, AccessKind.Read, new CapabilityLookup.Cached(snapshot, TimeSpan.FromSeconds(30)), Now));
        Assert.Equal(503, Refused(SupportAuthorizer.AuthorizePerson(
            Resolved(Tenant()), Caller(), SupportAudience.Staff, AccessKind.Read, new CapabilityLookup.Cached(snapshot, TimeSpan.FromSeconds(31)), Now)).HttpStatus);
        Assert.Equal(503, Refused(SupportAuthorizer.AuthorizePerson(
            Resolved(Tenant()), Caller(), SupportAudience.Staff, AccessKind.Write, new CapabilityLookup.Cached(snapshot, TimeSpan.FromSeconds(1)), Now)).HttpStatus);
    }

    [Fact]
    public void A_requester_owns_only_their_own_ticket()
    {
        var ticket = new SupportTicketRecord
        {
            Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), Number = 7, RequesterIdentityId = Person, Status = TicketStatus.Open,
            Priority = "normal", Subject = "s", Origin = "web", CreatedVia = "web", CreatedAt = Now, UpdatedAt = Now,
        };

        Assert.True(SupportAuthorizer.RequesterOwns(ticket, Caller()));
        Assert.False(SupportAuthorizer.RequesterOwns(ticket, Caller() with { IdentityId = Guid.NewGuid() }));
        Assert.False(SupportAuthorizer.RequesterOwns(null, Caller()));
        Assert.True(SupportAuthorizer.ActorOwns(ticket, Person));
        Assert.False(SupportAuthorizer.ActorOwns(ticket, null));
    }

    // ---- service callers ----

    [Fact]
    public void Each_service_caller_holds_only_its_own_routes()
    {
        foreach (var caller in ServiceCallers.All)
        {
            foreach (var route in Enum.GetValues<ServiceRoute>())
            {
                var decision = SupportAuthorizer.AuthorizeService(Resolved(Tenant(SupportTenantState.Provisioning)), new SupportCaller.Service(caller), route);
                if (ServiceCallers.RoutesOf(caller).Contains(route)) continue;
                var refused = Refused(decision);
                Assert.Equal((401, AuthorizationCodes.Unauthorized), (refused.HttpStatus, refused.Code));
            }
        }
        // and an unknown caller holds nothing
        Assert.Equal(401, Refused(SupportAuthorizer.AuthorizeService(Resolved(Tenant()), new SupportCaller.Service("guest"), ServiceRoute.Summary)).HttpStatus);
        // every route belongs to exactly one caller
        Assert.All(Enum.GetValues<ServiceRoute>(), route => Assert.Single(ServiceCallers.All, caller => ServiceCallers.Holds(caller, route)));
    }

    [Fact]
    public void Discord_facts_are_a_claim_only_the_bot_may_make_and_only_on_its_discord_routes()
    {
        var facts = new DiscordStaffFacts(5, IsAdministrator: true, []);

        Assert.IsType<SupportDecision.Allowed>(SupportAuthorizer.AuthorizeService(
            Resolved(Tenant()), new SupportCaller.Service(ServiceCallers.Bot, "42", facts), ServiceRoute.DiscordTicketAction));
        Assert.Equal((400, AuthorizationCodes.InvalidRequest), Pair(SupportAuthorizer.AuthorizeService(
            Resolved(Tenant()), new SupportCaller.Service(ServiceCallers.Bot, null, facts), ServiceRoute.DeliveryClaim)));
        Assert.Equal((400, AuthorizationCodes.InvalidRequest), Pair(SupportAuthorizer.AuthorizeService(
            Resolved(Tenant()), new SupportCaller.Service(ServiceCallers.Platform, "42", facts), ServiceRoute.Filings)));
        Assert.Equal((400, AuthorizationCodes.InvalidRequest), Pair(SupportAuthorizer.AuthorizeService(
            Resolved(Tenant(SupportTenantState.Provisioning)), new SupportCaller.Service(ServiceCallers.Importer, "42"), ServiceRoute.IngestBatch)));
    }

    private static (int, string) Pair(SupportDecision decision)
    {
        var refused = Refused(decision);
        return (refused.HttpStatus, refused.Code);
    }

    [Fact]
    public void The_tenant_state_admits_each_route_class_as_621_says()
    {
        SupportDecision Run(SupportTenantState state, string caller, ServiceRoute route) =>
            SupportAuthorizer.AuthorizeService(Resolved(Tenant(state)), new SupportCaller.Service(caller), route);

        // provisioning: ingest only, plus the always-served routes
        Assert.IsType<SupportDecision.Allowed>(Run(SupportTenantState.Provisioning, ServiceCallers.Importer, ServiceRoute.IngestBatch));
        Assert.IsType<SupportDecision.Allowed>(Run(SupportTenantState.Provisioning, ServiceCallers.Importer, ServiceRoute.Activate));
        Assert.Equal((409, AuthorizationCodes.TenantNotActive), Pair(Run(SupportTenantState.Provisioning, ServiceCallers.Platform, ServiceRoute.Filings)));
        Assert.Equal((409, AuthorizationCodes.TenantNotActive), Pair(Run(SupportTenantState.Provisioning, ServiceCallers.Bot, ServiceRoute.DeliveryClaim)));
        Assert.Equal((409, AuthorizationCodes.TenantProvisioning), Pair(Run(SupportTenantState.Provisioning, ServiceCallers.Platform, ServiceRoute.PersonUnread)));
        Assert.IsType<SupportDecision.Allowed>(Run(SupportTenantState.Provisioning, ServiceCallers.Importer, ServiceRoute.IngestCheckpoint));
        Assert.IsType<SupportDecision.Allowed>(Run(SupportTenantState.Provisioning, ServiceCallers.Platform, ServiceRoute.ErasureCreate));

        // active: ingest refused, everything else served
        Assert.Equal((409, AuthorizationCodes.TenantActive), Pair(Run(SupportTenantState.Active, ServiceCallers.Importer, ServiceRoute.IngestAttachment)));
        Assert.IsType<SupportDecision.Allowed>(Run(SupportTenantState.Active, ServiceCallers.Platform, ServiceRoute.Filings));
        Assert.IsType<SupportDecision.Allowed>(Run(SupportTenantState.Active, ServiceCallers.Bot, ServiceRoute.DiscordMessageCapture));

        // suspended: reads and erasure keep running, writes don't
        Assert.IsType<SupportDecision.Allowed>(Run(SupportTenantState.Suspended, ServiceCallers.Platform, ServiceRoute.Summary));
        Assert.IsType<SupportDecision.Allowed>(Run(SupportTenantState.Suspended, ServiceCallers.Platform, ServiceRoute.ErasureGet));
        Assert.Equal((409, AuthorizationCodes.TenantNotActive), Pair(Run(SupportTenantState.Suspended, ServiceCallers.Bot, ServiceRoute.DeliveryDelivered)));
        Assert.Equal((409, AuthorizationCodes.TenantNotActive), Pair(Run(SupportTenantState.Suspended, ServiceCallers.Importer, ServiceRoute.IngestBatch)));
    }

    [Fact]
    public void M5as_routes_are_their_callers_and_stay_dark_while_the_tenant_is_provisioning()
    {
        SupportDecision Run(SupportTenantState state, string caller, ServiceRoute route) =>
            SupportAuthorizer.AuthorizeService(Resolved(Tenant(state)), new SupportCaller.Service(caller), route);

        // The relay's deferral is the bot's, a write: refused until cutover activates the tenant, like the claim.
        Assert.True(ServiceCallers.Holds(ServiceCallers.Bot, ServiceRoute.DeliveryDeferred));
        Assert.Equal((409, AuthorizationCodes.TenantNotActive), Pair(Run(SupportTenantState.Provisioning, ServiceCallers.Bot, ServiceRoute.DeliveryDeferred)));
        Assert.IsType<SupportDecision.Allowed>(Run(SupportTenantState.Active, ServiceCallers.Bot, ServiceRoute.DeliveryDeferred));
        Assert.Equal((401, AuthorizationCodes.Unauthorized), Pair(Run(SupportTenantState.Active, ServiceCallers.Platform, ServiceRoute.DeliveryDeferred)));

        // "Ask the reporter"'s status read is the platform's, a read: served active or suspended, not while provisioning.
        Assert.True(ServiceCallers.Holds(ServiceCallers.Platform, ServiceRoute.PlatformTicketStatus));
        Assert.Equal((409, AuthorizationCodes.TenantProvisioning), Pair(Run(SupportTenantState.Provisioning, ServiceCallers.Platform, ServiceRoute.PlatformTicketStatus)));
        Assert.IsType<SupportDecision.Allowed>(Run(SupportTenantState.Suspended, ServiceCallers.Platform, ServiceRoute.PlatformTicketStatus));
        Assert.Equal((401, AuthorizationCodes.Unauthorized), Pair(Run(SupportTenantState.Active, ServiceCallers.Bot, ServiceRoute.PlatformTicketStatus)));
    }

    // ----: Discord staff authority ----

    private static readonly DiscordStaffRoles GuildRoles = new(GuildId: 5, AdminRoleId: 900, SupportRoleId: 901);

    [Theory]
    [InlineData(true, new ulong[0], true)]
    [InlineData(false, new ulong[] { 901 }, true)]
    [InlineData(false, new ulong[] { 900, 7 }, true)]
    [InlineData(false, new ulong[] { 7, 8 }, false)]
    public void Discord_staff_are_the_administrator_or_the_configured_role(bool administrator, ulong[] roles, bool expected)
    {
        var caller = new SupportCaller.Service(ServiceCallers.Bot, "42", new DiscordStaffFacts(5, administrator, roles));
        Assert.Equal(expected, SupportAuthorizer.IsDiscordStaff(caller, ServiceRoute.DiscordTicketAction, GuildRoles));
    }

    [Fact]
    public void Discord_facts_grant_nothing_from_another_guild_another_caller_or_another_route()
    {
        var otherGuild = new SupportCaller.Service(ServiceCallers.Bot, "42", new DiscordStaffFacts(6, false, [901]));
        var platform = new SupportCaller.Service(ServiceCallers.Platform, "42", new DiscordStaffFacts(5, true, []));
        var bot = new SupportCaller.Service(ServiceCallers.Bot, "42", new DiscordStaffFacts(5, true, []));

        Assert.False(SupportAuthorizer.IsDiscordStaff(otherGuild, ServiceRoute.DiscordTicketAction, GuildRoles));
        Assert.False(SupportAuthorizer.IsDiscordStaff(platform, ServiceRoute.DiscordTicketAction, GuildRoles));
        Assert.False(SupportAuthorizer.IsDiscordStaff(bot, ServiceRoute.DeliveryClaim, GuildRoles));
        Assert.False(SupportAuthorizer.IsDiscordStaff(bot with { DiscordFacts = null }, ServiceRoute.DiscordTicketAction, GuildRoles));
    }

    [Fact]
    public void A_captured_message_is_staff_requester_or_participant_and_an_unlinked_author_is_dropped()
    {
        var requester = Guid.NewGuid();
        var ticket = new SupportTicketRecord
        {
            Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), Number = 9, RequesterIdentityId = requester, Status = TicketStatus.Open,
            Priority = "normal", Subject = "s", Origin = "discord", CreatedVia = "discord", CreatedAt = Now, UpdatedAt = Now,
        };
        SupportCaller.Service Bot(bool admin) => new(ServiceCallers.Bot, "42", new DiscordStaffFacts(5, admin, []));

        Assert.Equal(MessageAuthorRole.Staff, SupportAuthorizer.DiscordAuthorRole(Bot(true), GuildRoles, ticket, Guid.NewGuid()));
        Assert.Equal(MessageAuthorRole.Requester, SupportAuthorizer.DiscordAuthorRole(Bot(false), GuildRoles, ticket, requester));
        Assert.Equal(MessageAuthorRole.Participant, SupportAuthorizer.DiscordAuthorRole(Bot(false), GuildRoles, ticket, Guid.NewGuid()));
        Assert.Null(SupportAuthorizer.DiscordAuthorRole(Bot(true), GuildRoles, ticket, null));
    }
}
