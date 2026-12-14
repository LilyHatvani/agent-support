using System.Security.Cryptography;
using AgentSupport.Core.Authorization;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Standalone;
using Xunit;

namespace AgentSupport.Core.Tests.Database;

/// <summary>
/// The standalone core's schema (0003_standalone.sql) with the service's own rights: the setup token claims the instance
/// once and a new one reopens it, the bot's Discord accounts and a later sign-in meet in one account, only the instance's
/// owner makes communities, only a community's managers give roles and a community keeps an owner, the admin log is
/// append-only, sessions end, and the integrated tenant is made from its key.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class SupportStandaloneTests(SupportDatabaseFixture db) : IClassFixture<SupportDatabaseFixture>
{
    private SupportAccountStore Accounts => new(db.Runtime);
    private SupportCommunityStore Communities => new(db.Runtime);

    private static byte[] NewToken() => SHA256.HashData(RandomNumberGenerator.GetBytes(32));

    private static string DiscordId() => SupportDatabaseFixture.Unique().ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A fresh owner: a new setup token claimed by a new Discord login.</summary>
    private async Task<Guid> NewOwnerAsync() =>
        await Accounts.CompleteSetupAsync(NewToken(), "discord", DiscordId(), "Owner", TestContext.Current.CancellationToken);

    private async Task<(Guid Tenant, string Key, ulong Guild)> NewCommunityAsync(Guid owner)
    {
        var n = SupportDatabaseFixture.Unique();
        var guild = (ulong)(900_000_000_000_000_000 + n);
        var id = await Communities.CreateAsync(owner, $"c{n}", guild, $"Community {n}", TestContext.Current.CancellationToken);
        return (id, $"c{n}", guild);
    }

    [Fact]
    public async Task Setup_claims_the_instance_once_per_token_and_a_new_token_hands_it_to_whoever_completes_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var token = NewToken();
        var firstLogin = DiscordId();
        var owner = await Accounts.CompleteSetupAsync(token, "discord", firstLogin, "First", ct);
        Assert.Equal(owner, (await Accounts.InstanceAsync(ct)).OwnerAccountId);
        var (community, _, _) = await NewCommunityAsync(owner);

        // The same token again is spent, whoever brings it.
        var again = await Assert.ThrowsAsync<SupportRefusalException>(() => Accounts.CompleteSetupAsync(token, "discord", DiscordId(), null, ct));
        Assert.Equal((409, "setup_done"), (again.Status, again.Code));
        Assert.Equal(owner, (await Accounts.InstanceAsync(ct)).OwnerAccountId);

        // A new token reopens setup: the sign-in that completes it owns the instance, and its communities are all still there.
        var recovered = await Accounts.CompleteSetupAsync(NewToken(), "google", $"g-{DiscordId()}", "Second", ct);
        Assert.NotEqual(owner, recovered);
        Assert.Equal(recovered, (await Accounts.InstanceAsync(ct)).OwnerAccountId);
        Assert.NotNull(await Communities.GetAsync(community, ct));
        Assert.Equal(2L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_admin_events WHERE kind = 'instance_claimed' AND subject_account_id IN (@a, @b)",
            ("a", owner), ("b", recovered)));
    }

    [Fact]
    public async Task A_token_spent_once_never_claims_again_even_after_another_token_was_used()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = NewToken();
        var owner = await Accounts.CompleteSetupAsync(first, "discord", DiscordId(), "Owner", ct);
        var recovered = await Accounts.CompleteSetupAsync(NewToken(), "discord", DiscordId(), "Recovered", ct);

        // The configuration rolled back to the first token: it was spent, so it claims nothing.
        var rolledBack = await Assert.ThrowsAsync<SupportRefusalException>(() => Accounts.CompleteSetupAsync(first, "discord", DiscordId(), "Old token", ct));
        Assert.Equal((409, "setup_done"), (rolledBack.Status, rolledBack.Code));
        Assert.True(await Accounts.SetupSpentAsync(first, ct));
        Assert.Equal(recovered, (await Accounts.InstanceAsync(ct)).OwnerAccountId);
        Assert.NotEqual(owner, recovered);
    }

    [Fact]
    public async Task Two_owners_taking_each_others_role_at_once_leave_one_owner()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = await NewOwnerAsync();
        var (community, _, _) = await NewCommunityAsync(first);
        var second = await Accounts.SignInAsync("discord", DiscordId(), "Second", ct);
        await Communities.SetRoleAsync(community, first, second, CommunityRoles.Owner, ct);
        // The first is still the instance's owner, who manages every community: make the second the instance's owner's
        // peer only by role, so each one's right rests on the role the other is taking.
        await Accounts.CompleteSetupAsync(NewToken(), "discord", DiscordId(), "Someone else", ct);

        var outcomes = await Task.WhenAll(
            Try(() => Communities.SetRoleAsync(community, first, second, null, ct)),
            Try(() => Communities.SetRoleAsync(community, second, first, null, ct)));

        Assert.Equal(1, outcomes.Count(ok => ok));
        Assert.Single(await Communities.RoleHoldersAsync(community, ct), m => m.Role == CommunityRoles.Owner);

        static async Task<bool> Try(Func<Task> call)
        {
            try { await call(); return true; }
            catch (SupportRefusalException) { return false; }
        }
    }

    [Fact]
    public async Task A_Discord_member_the_bot_met_first_is_the_same_account_when_they_sign_in_with_Discord()
    {
        var ct = TestContext.Current.CancellationToken;
        var discord = DiscordId();
        var met = await Accounts.AccountForDiscordAsync(ulong.Parse(discord, System.Globalization.CultureInfo.InvariantCulture), null, ct);

        var signedIn = await Accounts.SignInAsync("discord", discord, "Member", ct);

        Assert.Equal(met, signedIn);
        Assert.Equal("Member", (await Accounts.AccountAsync(signedIn, ct))!.DisplayName);
        // A different provider account is a different person, whatever its name.
        Assert.NotEqual(signedIn, await Accounts.SignInAsync("google", $"g-{discord}", "Member", ct));
    }

    [Fact]
    public async Task A_login_bound_to_one_account_cannot_be_bound_to_another()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = await Accounts.SignInAsync("discord", DiscordId(), null, ct);
        var second = await Accounts.SignInAsync("discord", DiscordId(), null, ct);
        var google = $"g-{DiscordId()}";
        await Accounts.BindLoginAsync(first, "google", google, null, ct);

        var taken = await Assert.ThrowsAsync<SupportRefusalException>(() => Accounts.BindLoginAsync(second, "google", google, null, ct));

        Assert.Equal((409, "login_taken"), (taken.Status, taken.Code));
        Assert.Equal(first, await Accounts.SignInAsync("google", google, null, ct));
    }

    [Fact]
    public async Task Only_the_instance_owner_makes_a_community_and_it_is_active_with_its_own_issuer_and_its_maker_as_owner()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = await NewOwnerAsync();
        var stranger = await Accounts.SignInAsync("discord", DiscordId(), null, ct);

        var refused = await Assert.ThrowsAsync<SupportRefusalException>(() =>
            Communities.CreateAsync(stranger, $"x{SupportDatabaseFixture.Unique()}", 42, "Nope", ct));
        Assert.Equal((403, "not_instance_owner"), (refused.Status, refused.Code));

        var (id, key, guild) = await NewCommunityAsync(owner);
        var tenant = await new SupportTenantStore(db.Runtime).GetByKeyAsync(key, ct);
        Assert.NotNull(tenant);
        Assert.Equal(Tenants.SupportTenantKind.Community, tenant.Kind);
        Assert.Equal(Tenants.SupportTenantState.Active, tenant.State);
        Assert.Equal(Tenants.SupportCapabilitySource.Members, tenant.CapabilitySource);
        Assert.Equal(guild, tenant.GuildId);
        Assert.Equal($"community:{id:D}", tenant.IdentityIssuer);
        Assert.Equal(CommunityRoles.Owner, (await Communities.MemberAsync(id, owner, ct))!.Role);

        // The key and the server are each one community's.
        var sameKey = await Assert.ThrowsAsync<SupportRefusalException>(() => Communities.CreateAsync(owner, key, guild + 1, "Twin", ct));
        Assert.Equal("community_key_taken", sameKey.Code);
        var sameGuild = await Assert.ThrowsAsync<SupportRefusalException>(() =>
            Communities.CreateAsync(owner, $"y{SupportDatabaseFixture.Unique()}", guild, "Twin", ct));
        Assert.Equal("guild_taken", sameGuild.Code);
    }

    [Fact]
    public async Task Roles_are_given_only_by_a_communitys_managers_and_its_last_owner_stays()
    {
        var ct = TestContext.Current.CancellationToken;
        var owner = await NewOwnerAsync();
        var (community, _, _) = await NewCommunityAsync(owner);
        var staffer = await Accounts.SignInAsync("discord", DiscordId(), "Staffer", ct);
        var outsider = await Accounts.SignInAsync("discord", DiscordId(), "Outsider", ct);

        await Communities.SetRoleAsync(community, owner, staffer, CommunityRoles.Staff, ct);
        Assert.Equal(CommunityRoles.Staff, (await Communities.MemberAsync(community, staffer, ct))!.Role);

        // Staff and strangers don't manage: the community answers like a missing one.
        var byStaff = await Assert.ThrowsAsync<SupportRefusalException>(() => Communities.SetRoleAsync(community, staffer, outsider, CommunityRoles.Staff, ct));
        Assert.Equal(404, byStaff.Status);
        var byOutsider = await Assert.ThrowsAsync<SupportRefusalException>(() => Communities.RenameAsync(community, outsider, "Mine now", ct));
        Assert.Equal(404, byOutsider.Status);

        var last = await Assert.ThrowsAsync<SupportRefusalException>(() => Communities.SetRoleAsync(community, owner, owner, null, ct));
        Assert.Equal((409, "last_owner"), (last.Status, last.Code));

        await Communities.SetRoleAsync(community, owner, staffer, null, ct);
        Assert.Null(await Communities.MemberAsync(community, staffer, ct));
        Assert.Equal(2L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_admin_events WHERE tenant_id = @t AND subject_account_id = @s",
            ("t", community), ("s", staffer)));
    }

    [Fact]
    public async Task The_admin_log_is_never_changed_or_deleted()
    {
        var owner = await NewOwnerAsync();
        await NewCommunityAsync(owner);

        var update = await SupportDatabaseFixture.RefusedAsync(() => db.ExecuteAsync("UPDATE support.support_admin_events SET kind = kind"));
        var delete = await SupportDatabaseFixture.RefusedAsync(() => db.ExecuteAsync("DELETE FROM support.support_admin_events"));
        var truncate = await SupportDatabaseFixture.RefusedAsync(() => db.ExecuteAsync("TRUNCATE support.support_admin_events"));

        Assert.All(new[] { update, delete, truncate }, refused => Assert.Equal("events_append_only", refused.MessageText));
        // And the runtime can't reach the table at all, only the view.
        var direct = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync("SELECT * FROM support.support_admin_events"));
        Assert.Equal(Npgsql.PostgresErrorCodes.InsufficientPrivilege, direct.SqlState);
    }

    [Fact]
    public async Task A_session_is_found_until_it_ends_or_expires()
    {
        var ct = TestContext.Current.CancellationToken;
        var account = await Accounts.SignInAsync("discord", DiscordId(), null, ct);
        var live = RandomNumberGenerator.GetBytes(32);
        var expired = RandomNumberGenerator.GetBytes(32);
        await Accounts.StartSessionAsync(live, account, "discord", "1", DateTimeOffset.UtcNow.AddDays(30), ct);
        await Accounts.StartSessionAsync(expired, account, "discord", "1", DateTimeOffset.UtcNow.AddSeconds(-1), ct);

        Assert.Equal(account, (await Accounts.SessionAsync(live, ct))!.AccountId);
        Assert.Null(await Accounts.SessionAsync(expired, ct));

        await Accounts.EndSessionAsync(live, ct);
        Assert.Null(await Accounts.SessionAsync(live, ct));
    }
}

/// <summary>The integrated tenant made from its configured key on a database of its own (its fixture's seed removed first).</summary>
[Trait("Category", "RequiresPostgres")]
public sealed class SupportIntegratedTenantCreationTests(SupportDatabaseFixture db) : IClassFixture<SupportDatabaseFixture>
{
    [Fact]
    public async Task The_integrated_tenant_is_made_provisioning_from_its_key_once_and_never_beside_another_or_over_a_community()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenants = new SupportTenantStore(db.Runtime);
        await db.ExecuteAsync("DELETE FROM support.support_tenants WHERE id = @id", ("id", SupportDatabaseFixture.IntegratedTenantId));

        Assert.True(await tenants.EnsureIntegratedAsync("desk", ct));
        var made = await tenants.GetByKeyAsync("desk", ct);
        Assert.NotNull(made);
        Assert.Equal(Tenants.SupportTenantKind.Integrated, made.Kind);
        Assert.Equal(Tenants.SupportTenantState.Provisioning, made.State);
        Assert.Null(made.IdentityIssuer);

        // The same key again changes nothing; another key while one exists, or a community's key, is refused.
        Assert.False(await tenants.EnsureIntegratedAsync("desk", ct));
        var second = await Assert.ThrowsAsync<SupportRefusalException>(() => tenants.EnsureIntegratedAsync("other", ct));
        Assert.Equal("integrated_tenant_exists", second.Code);
        var (_, communityKey, _) = await db.NewTenantAsync();
        var overCommunity = await Assert.ThrowsAsync<SupportRefusalException>(() => tenants.EnsureIntegratedAsync(communityKey, ct));
        Assert.Equal("tenant_key_taken", overCommunity.Code);
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM support.support_tenants WHERE kind = 'integrated'"));
    }
}

/// <summary>The capability rule for a community tenant's people (no database: the rule itself).</summary>
public sealed class CommunityCapabilitiesTests
{
    private const ulong Guild = 111;
    private const ulong SupportRole = 222;

    private static CommunityMember Member(string? role = null, bool? admin = null, ulong[]? roles = null) =>
        new(Guid.NewGuid(), "Someone", role, admin, roles, admin is null ? null : DateTimeOffset.UtcNow);

    private static readonly DiscordStaffRoles Roles = new(Guild, null, SupportRole);

    [Theory]
    [InlineData(CommunityRoles.Owner, true, true)]
    [InlineData(CommunityRoles.Staff, true, false)]
    public void A_role_given_in_the_console_works_tickets_and_only_an_owner_manages(string role, bool works, bool manages)
    {
        var caps = CommunityCapabilities.For(Member(role), Guild, Roles, isInstanceOwner: false);
        Assert.Equal(works, caps.Grants(SupportCapabilities.TicketAct) && caps.Grants(SupportCapabilities.TicketView));
        Assert.Equal(manages, caps.Grants(CommunityCapabilities.Manage));
    }

    [Fact]
    public void The_servers_rule_makes_staff_from_what_the_bot_saw_and_nothing_else_does()
    {
        Assert.True(CommunityCapabilities.For(Member(admin: true, roles: []), Guild, Roles, false).Grants(SupportCapabilities.TicketAct));
        Assert.True(CommunityCapabilities.For(Member(admin: false, roles: [SupportRole]), Guild, Roles, false).Grants(SupportCapabilities.TicketAct));
        Assert.False(CommunityCapabilities.For(Member(admin: false, roles: [999]), Guild, Roles, false).Grants(SupportCapabilities.TicketView));
        // With no role configured for the server, only its Administrators are staff.
        Assert.False(CommunityCapabilities.For(Member(admin: false, roles: [SupportRole]), Guild, null, false).Grants(SupportCapabilities.TicketView));
        // Server staff don't manage the community.
        Assert.False(CommunityCapabilities.For(Member(admin: true, roles: []), Guild, Roles, false).Grants(CommunityCapabilities.Manage));
    }

    [Fact]
    public void Nobody_known_and_the_instance_owner_alone_work_no_tickets()
    {
        Assert.Empty(CommunityCapabilities.For(null, Guild, Roles, false).Capabilities);
        var owner = CommunityCapabilities.For(null, Guild, Roles, isInstanceOwner: true);
        Assert.True(owner.Grants(CommunityCapabilities.Manage));
        Assert.False(owner.Grants(SupportCapabilities.TicketView));
    }
}
