using Dapper;
using AgentSupport.Core.Authorization;
using AgentSupport.Core.Persistence;
using Npgsql;

namespace AgentSupport.Core.Standalone;

/// <summary>A community tenant as the console lists it (<c>support.vw_support_communities</c>).</summary>
public sealed record CommunitySummary(Guid TenantId, string Key, ulong GuildId, string Name, string State);

/// <summary>A role given in a community's console: <c>owner</c> manages it and its staff, <c>staff</c> works its tickets.</summary>
public static class CommunityRoles
{
    public const string Owner = "owner";
    public const string Staff = "staff";

    public static bool IsRole(string? role) => role is Owner or Staff;
}

/// <summary>A person's standing in one community (<c>support.vw_support_community_members</c>).</summary>
public sealed record CommunityMember(
    Guid AccountId, string? DisplayName, string? Role, bool? DiscordAdmin, IReadOnlyList<ulong>? DiscordRoleIds, DateTimeOffset? FactsAt)
{
    /// <summary>What the community's bot saw of them in the server, or null when it hasn't.</summary>
    public DiscordStaffFacts? Facts(ulong guildId) =>
        FactsAt is null || DiscordAdmin is not { } admin ? null : new DiscordStaffFacts(guildId, admin, DiscordRoleIds ?? []);
}

/// <summary>
/// The capabilities a person holds in a community tenant (the members source, not the adapter): read fresh on every
/// request, per (tenant, account), so nothing one community answered is ever reused for another.
/// </summary>
public static class CommunityCapabilities
{
    /// <summary>Manage the community: its name, its staff, its Discord settings. Its owners and the instance's owner.</summary>
    public const string Manage = "community.manage";

    /// <summary>
    /// <list type="bullet">
    /// <item>A role given here (<c>owner</c> or <c>staff</c>): view and work tickets.</item>
    /// <item>Staff by the server's rule (its Administrator permission, or the support or admin role set for it), from what
    /// the bot last saw: view and work tickets, as on Discord.</item>
    /// <item><c>owner</c>, and the instance's owner: manage. The instance's owner works tickets only with a role or the
    /// server's rule, like anyone else.</item>
    /// </list>
    /// </summary>
    public static CapabilitySnapshot For(CommunityMember? member, ulong guildId, DiscordStaffRoles? roles, bool isInstanceOwner)
    {
        var granted = new HashSet<string>(StringComparer.Ordinal);
        var byRole = member?.Role is CommunityRoles.Owner or CommunityRoles.Staff;
        var byServer = member?.Facts(guildId) is { } facts && DiscordStaffRule.IsStaff(facts, roles);
        if (byRole || byServer)
        {
            granted.Add(SupportCapabilities.TicketView);
            granted.Add(SupportCapabilities.TicketAct);
        }
        if (member?.Role == CommunityRoles.Owner || isInstanceOwner) granted.Add(Manage);
        return new CapabilitySnapshot(AccountStanding.Ok, granted, member?.DisplayName);
    }
}

/// <summary>Community tenants, their names and their members (<c>0003_standalone.sql</c>).</summary>
public sealed class SupportCommunityStore(NpgsqlDataSource dataSource)
{
    /// <summary>Makes a community tenant (active, its maker its first owner). Only the instance's owner may (403 otherwise).</summary>
    public Task<Guid> CreateAsync(Guid actorAccountId, string key, ulong guildId, string name, CancellationToken cancellationToken) =>
        SupportDb.CallAsync(async () =>
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            return await connection.QuerySingleAsync<Guid>(new CommandDefinition(
                "SELECT support.fn_support_create_community(@actor, @key, @guild, @name)",
                new { actor = actorAccountId, key, guild = unchecked((long)guildId), name }, cancellationToken: cancellationToken));
        });

    public Task RenameAsync(Guid tenantId, Guid actorAccountId, string name, CancellationToken cancellationToken) =>
        SupportDb.CallAsync(async () =>
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT support.fn_support_rename_community(@tenant, @actor, @name)",
                new { tenant = tenantId, actor = actorAccountId, name }, cancellationToken: cancellationToken));
            return true;
        });

    /// <summary>Gives (<c>owner</c> / <c>staff</c>) or takes (null) a person's role. 409 <c>last_owner</c> for the last owner.</summary>
    public Task SetRoleAsync(Guid tenantId, Guid actorAccountId, Guid accountId, string? role, CancellationToken cancellationToken) =>
        SupportDb.CallAsync(async () =>
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT support.fn_support_set_member_role(@tenant, @actor, @account, @role)",
                new { tenant = tenantId, actor = actorAccountId, account = accountId, role }, cancellationToken: cancellationToken));
            return true;
        });

    /// <summary>The server's staff roles, by a manager (NULL keeps a role, 0 clears it). 404 for anyone else.</summary>
    public Task SetStaffRolesAsync(Guid tenantId, Guid actorAccountId, ulong applicationId, ulong? supportRoleId, ulong? adminRoleId,
        CancellationToken cancellationToken) =>
        SupportDb.CallAsync(async () =>
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT support.fn_support_set_community_staff_roles(@tenant, @actor, @app, @support, @admin)",
                new
                {
                    tenant = tenantId, actor = actorAccountId, app = unchecked((long)applicationId),
                    support = supportRoleId is { } s ? unchecked((long)s) : (long?)null, admin = adminRoleId is { } a ? unchecked((long)a) : (long?)null,
                }, cancellationToken: cancellationToken));
            return true;
        });

    /// <summary>What the community's bot saw of a member in its server (AS4 calls it).</summary>
    public Task SetFactsAsync(Guid tenantId, Guid accountId, bool discordAdmin, IReadOnlyCollection<ulong> roleIds, CancellationToken cancellationToken) =>
        SupportDb.CallAsync(async () =>
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT support.fn_support_set_member_facts(@tenant, @account, @admin, @roles)",
                new { tenant = tenantId, account = accountId, admin = discordAdmin, roles = roleIds.Select(r => unchecked((long)r)).ToArray() },
                cancellationToken: cancellationToken));
            return true;
        });

    public async Task<CommunitySummary?> GetAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<CommunityRow>(new CommandDefinition(
            "SELECT tenant_id, key, guild_id, state, name FROM support.vw_support_communities WHERE tenant_id = @tenantId",
            new { tenantId }, cancellationToken: cancellationToken));
        return row is null ? null : ToSummary(row);
    }

    public async Task<CommunitySummary?> GetByKeyAsync(string key, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<CommunityRow>(new CommandDefinition(
            "SELECT tenant_id, key, guild_id, state, name FROM support.vw_support_communities WHERE key = @key",
            new { key }, cancellationToken: cancellationToken));
        return row is null ? null : ToSummary(row);
    }

    /// <summary>The community a Discord server is (one per server), or null.</summary>
    public async Task<CommunitySummary?> GetByGuildAsync(ulong guildId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<CommunityRow>(new CommandDefinition(
            "SELECT tenant_id, key, guild_id, state, name FROM support.vw_support_communities WHERE guild_id = @guild",
            new { guild = unchecked((long)guildId) }, cancellationToken: cancellationToken));
        return row is null ? null : ToSummary(row);
    }

    /// <summary>Every community on the instance (the instance owner's list), by name.</summary>
    public async Task<IReadOnlyList<CommunitySummary>> ListAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<CommunityRow>(new CommandDefinition(
            "SELECT tenant_id, key, guild_id, state, name FROM support.vw_support_communities ORDER BY name, key",
            cancellationToken: cancellationToken));
        return rows.Select(ToSummary).ToArray();
    }

    /// <summary>The communities where this account has a role or server facts, by name.</summary>
    public async Task<IReadOnlyList<(CommunitySummary Community, string? Role)>> ListForAccountAsync(Guid accountId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<CommunityMemberRow>(new CommandDefinition(
            """
            SELECT c.tenant_id, c.key, c.guild_id, c.state, c.name, m.role
            FROM support.vw_support_communities c
            JOIN support.vw_support_community_members m ON m.tenant_id = c.tenant_id
            WHERE m.account_id = @accountId
            ORDER BY c.name, c.key
            """, new { accountId }, cancellationToken: cancellationToken));
        return rows.Select(r => (ToSummary(r), r.role)).ToArray();
    }

    public async Task<CommunityMember?> MemberAsync(Guid tenantId, Guid accountId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<MemberRow>(new CommandDefinition(
            $"SELECT {MemberColumns} FROM support.vw_support_community_members WHERE tenant_id = @tenantId AND account_id = @accountId",
            new { tenantId, accountId }, cancellationToken: cancellationToken));
        return row is null ? null : ToMember(row);
    }

    /// <summary>Everyone the community knows: a role given here, or what its bot saw of them in the server.</summary>
    public async Task<IReadOnlyList<CommunityMember>> MembersAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<MemberRow>(new CommandDefinition(
            $"SELECT {MemberColumns} FROM support.vw_support_community_members WHERE tenant_id = @tenantId ORDER BY display_name NULLS LAST, account_id",
            new { tenantId }, cancellationToken: cancellationToken));
        return rows.Select(ToMember).ToArray();
    }

    /// <summary>The people with a role in the community, owners first.</summary>
    public async Task<IReadOnlyList<CommunityMember>> RoleHoldersAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<MemberRow>(new CommandDefinition(
            $"""
            SELECT {MemberColumns} FROM support.vw_support_community_members
            WHERE tenant_id = @tenantId AND role IS NOT NULL
            ORDER BY role = 'owner' DESC, display_name NULLS LAST, account_id
            """, new { tenantId }, cancellationToken: cancellationToken));
        return rows.Select(ToMember).ToArray();
    }

    private const string MemberColumns = "account_id, display_name, role, discord_admin, discord_role_ids, facts_at";

    private static CommunitySummary ToSummary(CommunityRow row) =>
        new(row.tenant_id, row.key, unchecked((ulong)row.guild_id), row.name, row.state);

    private static CommunityMember ToMember(MemberRow row) => new(
        row.account_id, row.display_name, row.role, row.discord_admin,
        row.discord_role_ids?.Select(r => unchecked((ulong)r)).ToArray(), SupportDb.Utc(row.facts_at));

#pragma warning disable IDE1006 // snake_case mirrors the views' columns
    private class CommunityRow
    {
        public Guid tenant_id { get; init; }
        public string key { get; init; } = "";
        public long guild_id { get; init; }
        public string state { get; init; } = "";
        public string name { get; init; } = "";
    }

    private sealed class CommunityMemberRow : CommunityRow
    {
        public string? role { get; init; }
    }

    private sealed class MemberRow
    {
        public Guid account_id { get; init; }
        public string? display_name { get; init; }
        public string? role { get; init; }
        public bool? discord_admin { get; init; }
        public long[]? discord_role_ids { get; init; }
        public DateTime? facts_at { get; init; }
    }
#pragma warning restore IDE1006
}
