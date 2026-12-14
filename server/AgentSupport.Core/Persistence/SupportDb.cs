using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;

namespace AgentSupport.Core.Persistence;

/// <summary>
/// A refusal the support schema raised: SQLSTATE <c>SU</c> + the HTTP status, its message the code token
/// (03_support_functions.sql). Every 404 is the one <c>not_found</c> to the outside ("wrong tenant", "no
/// such identity" and "no such ticket" read alike); <see cref="DatabaseCode"/> keeps the schema's own token for logs.
/// </summary>
public sealed class SupportRefusalException(int status, string code, string databaseCode, string? detail, Exception inner)
    : Exception($"Support refused ({status.ToString(CultureInfo.InvariantCulture)} {databaseCode}).", inner)
{
    /// <summary>The uniform not-found code.</summary>
    public const string NotFoundCode = "not_found";

    public int Status { get; } = status;

    /// <summary>The code the API answers.</summary>
    public string Code { get; } = code;

    /// <summary>The schema's own token (e.g. <c>tenant_mismatch</c>), for logs only.</summary>
    public string DatabaseCode { get; } = databaseCode;

    public string? Detail { get; } = detail;
}

/// <summary>Connections, the tenant-scoped read transaction, and the refusal mapping, shared by every support store.</summary>
public static partial class SupportDb
{
    /// <summary>The transaction-local setting every tenant-scoped <c>support.vw_*</c> filters on (no setting, no rows).</summary>
    public const string TenantSetting = "support.tenant_id";

    /// <summary>
    /// Runs <paramref name="read"/> in a transaction whose <see cref="TenantSetting"/> is <paramref name="tenantId"/>
    /// (transaction-local: it ends with the transaction, so a pooled connection never carries it to the next caller).
    /// </summary>
    public static async Task<T> ReadAsync<T>(
        NpgsqlDataSource dataSource, Guid tenantId, Func<NpgsqlConnection, IDbTransaction, Task<T>> read, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(read);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await ScopeAsync(connection, transaction, tenantId, cancellationToken);
        var result = await read(connection, transaction);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    /// <summary>Runs <paramref name="write"/> in one transaction (scoped to the tenant too, for any view it reads), mapping refusals.</summary>
    public static async Task<T> WriteAsync<T>(
        NpgsqlDataSource dataSource, Guid tenantId, Func<NpgsqlConnection, IDbTransaction, Task<T>> write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(write);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        try
        {
            await ScopeAsync(connection, transaction, tenantId, cancellationToken);
            var result = await write(connection, transaction);
            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        catch (PostgresException ex) when (Refusal(ex) is { } refusal)
        {
            throw refusal;
        }
    }

    /// <summary>A refusal from a call that needs no transaction of its own (tenant lookups, the issuer write).</summary>
    public static async Task<T> CallAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (PostgresException ex) when (Refusal(ex) is { } refusal)
        {
            throw refusal;
        }
    }

    /// <summary>
    /// The support refusal a <see cref="PostgresException"/> carries, or null for anything else (a crash, a guard
    /// breach <c>SU500</c>, a driver error): those propagate as the 500 they are.
    /// </summary>
    public static SupportRefusalException? Refusal(PostgresException ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        var match = RefusalState().Match(ex.SqlState);
        if (!match.Success) return null;
        var status = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var databaseCode = ex.MessageText;
        var code = status == 404 ? SupportRefusalException.NotFoundCode : databaseCode;
        return new SupportRefusalException(status, code, databaseCode, string.IsNullOrEmpty(ex.Detail) ? null : ex.Detail, ex);
    }

    private static Task ScopeAsync(NpgsqlConnection connection, IDbTransaction transaction, Guid tenantId, CancellationToken cancellationToken) =>
        connection.ExecuteAsync(new CommandDefinition(
            "SELECT set_config('support.tenant_id', @tenant_id::text, true)",
            new { tenant_id = tenantId }, transaction, cancellationToken: cancellationToken));

    internal static long? ToDb(ulong? snowflake) => snowflake is { } value ? unchecked((long)value) : null;

    internal static ulong? FromDb(long? value) => value is { } v ? unchecked((ulong)v) : null;

    internal static DateTimeOffset Utc(DateTime value) =>
        new(value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime());

    internal static DateTimeOffset? Utc(DateTime? value) => value is { } v ? Utc(v) : null;

    // SU4xx only: SU500 is the schema's integrity guard, which no API path should reach, so it stays a 500.
    [GeneratedRegex(@"^SU(4\d\d)\z", RegexOptions.CultureInvariant)]
    private static partial Regex RefusalState();
}
