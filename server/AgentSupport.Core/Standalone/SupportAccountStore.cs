using Dapper;
using AgentSupport.Core.Persistence;
using Npgsql;

namespace AgentSupport.Core.Standalone;

/// <summary>A provider login of an account (<c>support.vw_support_account_logins</c>).</summary>
public sealed record AccountLogin(string Provider, string ProviderAccountId, string? DisplayName, DateTimeOffset CreatedAt);

/// <summary>An account as the console shows it to its own person.</summary>
public sealed record AccountView(Guid AccountId, string? DisplayName, IReadOnlyList<AccountLogin> Logins);

/// <summary>A live session (<c>support.vw_support_sessions</c>).</summary>
public sealed record SessionRow(Guid AccountId, string Provider, string ProviderAccountId, DateTimeOffset ExpiresAt);

/// <summary>Who owns the instance (<c>support.vw_support_instance</c>).</summary>
public sealed record InstanceState(Guid? OwnerAccountId);

/// <summary>
/// Accounts, their provider logins, sessions and the instance's owner: the standalone sign-in's half in the schema
/// (<c>0003_standalone.sql</c>). Logins are matched by (provider, provider account id) only, never by an email.
/// </summary>
public sealed class SupportAccountStore(NpgsqlDataSource dataSource)
{
    /// <summary>The account a provider sign-in is, made on its first sign-in.</summary>
    public Task<Guid> SignInAsync(string provider, string providerAccountId, string? displayName, CancellationToken cancellationToken) =>
        SupportDb.CallAsync(async () =>
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            return await connection.QuerySingleAsync<Guid>(new CommandDefinition(
                "SELECT support.fn_support_sign_in(@provider, @id, @name)",
                new { provider, id = providerAccountId, name = displayName }, cancellationToken: cancellationToken));
        });

    /// <summary>The account a Discord member is, made when new (the bot meets members before they sign in).</summary>
    public Task<Guid> AccountForDiscordAsync(ulong discordUserId, string? displayName, CancellationToken cancellationToken) =>
        SupportDb.CallAsync(async () =>
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            return await connection.QuerySingleAsync<Guid>(new CommandDefinition(
                "SELECT support.fn_support_account_for_discord(@id, @name)",
                new { id = unchecked((long)discordUserId), name = displayName }, cancellationToken: cancellationToken));
        });

    /// <summary>
    /// Claims the instance with the setup token whose SHA-256 is <paramref name="tokenHash"/>: the sign-in's account
    /// becomes the owner. Refused (409 <c>setup_done</c>) when that token was already spent.
    /// </summary>
    public Task<Guid> CompleteSetupAsync(byte[] tokenHash, string provider, string providerAccountId, string? displayName,
        CancellationToken cancellationToken) =>
        SupportDb.CallAsync(async () =>
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            return await connection.QuerySingleAsync<Guid>(new CommandDefinition(
                "SELECT support.fn_support_complete_setup(@hash, @provider, @id, @name)",
                new { hash = tokenHash, provider, id = providerAccountId, name = displayName }, cancellationToken: cancellationToken));
        });

    /// <summary>Adds a login to a signed-in account. 409 <c>login_taken</c> when it is someone else's.</summary>
    public Task BindLoginAsync(Guid accountId, string provider, string providerAccountId, string? displayName, CancellationToken cancellationToken) =>
        SupportDb.CallAsync(async () =>
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT support.fn_support_bind_login(@account, @provider, @id, @name)",
                new { account = accountId, provider, id = providerAccountId, name = displayName }, cancellationToken: cancellationToken));
            return true;
        });

    public async Task<InstanceState> InstanceAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<InstanceRow>(new CommandDefinition(
            "SELECT owner_account_id FROM support.vw_support_instance", cancellationToken: cancellationToken));
        return new InstanceState(row?.owner_account_id);
    }

    /// <summary>Whether the setup token with this SHA-256 was ever spent: a spent token never claims the instance again.</summary>
    public async Task<bool> SetupSpentAsync(byte[] tokenHash, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM support.vw_support_setup_spent WHERE token_hash = @hash)",
            new { hash = tokenHash }, cancellationToken: cancellationToken));
    }

    public async Task<AccountView?> AccountAsync(Guid accountId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var account = await connection.QuerySingleOrDefaultAsync<AccountRow>(new CommandDefinition(
            "SELECT account_id, display_name FROM support.vw_support_accounts WHERE account_id = @accountId",
            new { accountId }, cancellationToken: cancellationToken));
        if (account is null) return null;
        var logins = await connection.QueryAsync<LoginRow>(new CommandDefinition(
            """
            SELECT provider, provider_account_id, display_name, created_at FROM support.vw_support_account_logins
            WHERE account_id = @accountId ORDER BY created_at
            """, new { accountId }, cancellationToken: cancellationToken));
        return new AccountView(account.account_id, account.display_name,
            logins.Select(l => new AccountLogin(l.provider, l.provider_account_id, l.display_name, SupportDb.Utc(l.created_at))).ToArray());
    }

    /// <summary>The account of a Discord login, or null when nobody has it.</summary>
    public async Task<Guid?> FindByLoginAsync(string provider, string providerAccountId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
            "SELECT account_id FROM support.vw_support_account_logins WHERE provider = @provider AND provider_account_id = @id",
            new { provider, id = providerAccountId }, cancellationToken: cancellationToken));
    }

    public async Task StartSessionAsync(byte[] idHash, Guid accountId, string provider, string providerAccountId, DateTimeOffset expiresAt,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT support.fn_support_start_session(@hash, @account, @provider, @id, @expires)",
            new { hash = idHash, account = accountId, provider, id = providerAccountId, expires = expiresAt.UtcDateTime },
            cancellationToken: cancellationToken));
    }

    /// <summary>The live session with this hash (not expired by the database's clock), or null.</summary>
    public async Task<SessionRow?> SessionAsync(byte[] idHash, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<SessionDbRow>(new CommandDefinition(
            """
            SELECT account_id, provider, provider_account_id, expires_at FROM support.vw_support_sessions
            WHERE id_hash = @hash AND expires_at > NOW()
            """, new { hash = idHash }, cancellationToken: cancellationToken));
        return row is null ? null : new SessionRow(row.account_id, row.provider, row.provider_account_id, SupportDb.Utc(row.expires_at));
    }

    public async Task RenewSessionAsync(byte[] idHash, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT support.fn_support_renew_session(@hash, @expires)",
            new { hash = idHash, expires = expiresAt.UtcDateTime }, cancellationToken: cancellationToken));
    }

    public async Task EndSessionAsync(byte[] idHash, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT support.fn_support_end_session(@hash)", new { hash = idHash }, cancellationToken: cancellationToken));
    }

    public async Task<int> EndAccountSessionsAsync(Guid accountId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await connection.QuerySingleAsync<int>(new CommandDefinition(
            "SELECT support.fn_support_end_account_sessions(@account)", new { account = accountId }, cancellationToken: cancellationToken));
    }

#pragma warning disable IDE1006 // snake_case mirrors the views' columns
    private sealed class InstanceRow
    {
        public Guid? owner_account_id { get; init; }
    }

    private sealed class AccountRow
    {
        public Guid account_id { get; init; }
        public string? display_name { get; init; }
    }

    private sealed class LoginRow
    {
        public string provider { get; init; } = "";
        public string provider_account_id { get; init; } = "";
        public string? display_name { get; init; }
        public DateTime created_at { get; init; }
    }

    private sealed class SessionDbRow
    {
        public Guid account_id { get; init; }
        public string provider { get; init; } = "";
        public string provider_account_id { get; init; } = "";
        public DateTime expires_at { get; init; }
    }
#pragma warning restore IDE1006
}
