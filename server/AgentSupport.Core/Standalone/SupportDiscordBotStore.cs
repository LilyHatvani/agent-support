using System.Text.Json;
using Dapper;
using AgentSupport.Core.Persistence;
using Npgsql;

namespace AgentSupport.Core.Standalone;

/// <summary>A problem the bot reported for one server and can't fix itself (a lost permission, a deleted log channel).</summary>
public sealed record DiscordProblem(string Code, string? Detail);

/// <summary>What the bot last said about one server (<c>support.vw_support_discord_status</c>).</summary>
public sealed record DiscordBotStatus(DateTimeOffset SeenAt, IReadOnlyList<DiscordProblem> Problems);

/// <summary>A live channel binding and the newest Discord message captured from it (<c>support.vw_support_discord_catchup</c>).</summary>
public sealed record DiscordCatchupBinding(long Number, ulong GuildId, ulong ChannelId, string Status, ulong? LastDiscordMessageId, ulong? RequesterDiscordUserId = null);

/// <summary>
/// The standalone Ticket Bot's half in the schema (<c>0004_ticket_bot.sql</c>): a server's ticket mode, the bot's status
/// report, the catch-up read, the tenant's Discord delivery owner, and who the bot has told the engine about.
/// </summary>
public sealed class SupportDiscordBotStore(NpgsqlDataSource dataSource)
{
    public const int MaxProblems = 20;

    public Task SetTicketModeAsync(Guid tenantId, ulong applicationId, ulong guildId, string mode, CancellationToken cancellationToken) =>
        SupportDb.WriteAsync(dataSource, tenantId, (connection, transaction) =>
            connection.ExecuteAsync(new CommandDefinition(
                "SELECT support.fn_support_set_discord_ticket_mode(@tenant, @app, @guild, @mode)",
                new { tenant = tenantId, app = unchecked((long)applicationId), guild = unchecked((long)guildId), mode },
                transaction, cancellationToken: cancellationToken)), cancellationToken);

    /// <summary>Replaces the server's problem list (empty clears it) and stamps it seen.</summary>
    public Task ReportStatusAsync(Guid tenantId, ulong applicationId, ulong guildId, IReadOnlyList<DiscordProblem> problems, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(problems);
        var json = JsonSerializer.Serialize(problems.Select(p => new Dictionary<string, string?> { ["code"] = p.Code, ["detail"] = p.Detail }));
        return SupportDb.WriteAsync(dataSource, tenantId, (connection, transaction) =>
            connection.ExecuteAsync(new CommandDefinition(
                "SELECT support.fn_support_report_discord_status(@tenant, @app, @guild, @problems::jsonb)",
                new { tenant = tenantId, app = unchecked((long)applicationId), guild = unchecked((long)guildId), problems = json },
                transaction, cancellationToken: cancellationToken)), cancellationToken);
    }

    public Task<DiscordBotStatus?> StatusAsync(Guid tenantId, ulong applicationId, ulong guildId, CancellationToken cancellationToken) =>
        SupportDb.ReadAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            var row = await connection.QueryFirstOrDefaultAsync<StatusRow>(new CommandDefinition(
                "SELECT problems::text AS problems, seen_at FROM support.vw_support_discord_status " +
                "WHERE tenant_id = @tenant AND application_id = @app AND guild_id = @guild",
                new { tenant = tenantId, app = unchecked((long)applicationId), guild = unchecked((long)guildId) },
                transaction, cancellationToken: cancellationToken));
            if (row is null) return null;
            var problems = JsonSerializer.Deserialize<List<ProblemRow>>(row.problems) ?? [];
            return new DiscordBotStatus(SupportDb.Utc(row.seen_at), problems.Select(p => new DiscordProblem(p.code, p.detail)).ToArray());
        }, cancellationToken);

    /// <summary>Every live binding of <paramref name="applicationId"/> in the tenant, with its newest captured Discord message.</summary>
    public Task<IReadOnlyList<DiscordCatchupBinding>> CatchupAsync(Guid tenantId, ulong applicationId, CancellationToken cancellationToken) =>
        SupportDb.ReadAsync<IReadOnlyList<DiscordCatchupBinding>>(dataSource, tenantId, async (connection, transaction) =>
        {
            var rows = await connection.QueryAsync<CatchupRow>(new CommandDefinition(
                "SELECT number, guild_id, channel_id, status, last_discord_message_id, requester_discord_user_id FROM support.vw_support_discord_catchup " +
                "WHERE tenant_id = @tenant AND application_id = @app ORDER BY number",
                new { tenant = tenantId, app = unchecked((long)applicationId) }, transaction, cancellationToken: cancellationToken));
            return rows.Select(r => new DiscordCatchupBinding(r.number, unchecked((ulong)r.guild_id), unchecked((ulong)r.channel_id), r.status,
                r.last_discord_message_id is { } m ? unchecked((ulong)m) : null,
                ulong.TryParse(r.requester_discord_user_id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var u) ? u : null)).ToArray();
        }, cancellationToken);

    /// <summary>The application the tenant's Discord deliveries belong to, or null when none is set.</summary>
    public Task<ulong?> DeliveryOwnerAsync(Guid tenantId, CancellationToken cancellationToken) =>
        SupportDb.ReadAsync(dataSource, tenantId, async (connection, transaction) =>
            SupportDb.FromDb(await connection.QueryFirstOrDefaultAsync<long?>(new CommandDefinition(
                "SELECT application_id FROM support.vw_support_delivery_owners WHERE tenant_id = @tenant AND transport = 'discord'",
                new { tenant = tenantId }, transaction, cancellationToken: cancellationToken))), cancellationToken);

    /// <summary>
    /// Makes <paramref name="applicationId"/> the tenant's Discord delivery owner when it has none. True when it is (now or
    /// already) that application; false when another application owns them (set once, never moved).
    /// </summary>
    public async Task<bool> EnsureDeliveryOwnerAsync(Guid tenantId, ulong applicationId, CancellationToken cancellationToken)
    {
        try
        {
            await SupportDb.WriteAsync(dataSource, tenantId, (connection, transaction) =>
                connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                    "SELECT support.fn_support_set_delivery_owner(@tenant, 'discord', @app)",
                    new { tenant = tenantId, app = unchecked((long)applicationId) }, transaction, cancellationToken: cancellationToken)), cancellationToken);
            return true;
        }
        catch (SupportRefusalException refused) when (refused.DatabaseCode == "delivery_owner_fixed")
        {
            return false;
        }
    }

    /// <summary>A staff-role change made from Discord, in the admin log as the console's is.</summary>
    public Task LogStaffRolesAsync(Guid tenantId, Guid actorAccountId, ulong? supportRoleId, ulong? adminRoleId, CancellationToken cancellationToken) =>
        SupportDb.WriteAsync(dataSource, tenantId, (connection, transaction) =>
            connection.ExecuteAsync(new CommandDefinition(
                "SELECT support.fn_support_log_discord_staff_roles(@tenant, @actor, @support, @admin)",
                new { tenant = tenantId, actor = actorAccountId, support = SupportDb.ToDb(supportRoleId), admin = SupportDb.ToDb(adminRoleId) },
                transaction, cancellationToken: cancellationToken)), cancellationToken);

    /// <summary>The account a Discord user signed in or was met as, or null: a lookup that never makes one.</summary>
    public async Task<Guid?> DiscordAccountAsync(ulong discordUserId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await connection.QueryFirstOrDefaultAsync<Guid?>(new CommandDefinition(
            "SELECT account_id FROM support.vw_support_account_logins WHERE provider = 'discord' AND provider_account_id = @id",
            new { id = discordUserId.ToString(System.Globalization.CultureInfo.InvariantCulture) }, cancellationToken: cancellationToken));
    }

    /// <summary>
    /// The Discord users the community holds server facts for that make someone staff-like (Administrator, or any role):
    /// the bot re-checks these when it reconnects, so a demoted or departed member doesn't keep the console's staff side.
    /// </summary>
    public async Task<IReadOnlyList<ulong>> FactHoldersAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<string>(new CommandDefinition(
            """
            SELECT l.provider_account_id
            FROM support.vw_support_community_members m
            JOIN support.vw_support_account_logins l ON l.account_id = m.account_id AND l.provider = 'discord'
            WHERE m.tenant_id = @tenant AND m.facts_at IS NOT NULL
              AND (m.discord_admin OR cardinality(m.discord_role_ids) > 0)
            ORDER BY l.provider_account_id
            """, new { tenant = tenantId }, cancellationToken: cancellationToken));
        return rows.Select(r => ulong.Parse(r, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
    }

#pragma warning disable IDE1006 // snake_case mirrors the views' columns
    private sealed class StatusRow
    {
        public string problems { get; init; } = "[]";
        public DateTime seen_at { get; init; }
    }

    private sealed class ProblemRow
    {
        public string code { get; init; } = "";
        public string? detail { get; init; }
    }

    private sealed class CatchupRow
    {
        public long number { get; init; }
        public long guild_id { get; init; }
        public long channel_id { get; init; }
        public string status { get; init; } = "";
        public long? last_discord_message_id { get; init; }
        public string? requester_discord_user_id { get; init; }
    }
#pragma warning restore IDE1006
}
