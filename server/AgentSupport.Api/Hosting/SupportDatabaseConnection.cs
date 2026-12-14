using Microsoft.Extensions.Configuration;
using Npgsql;

namespace AgentSupport.Api.Hosting;

/// <summary>
/// The database, from <c>DATABASE_URL</c> (the URI form Railway and most hosts hand out). Its login migrates the schema at
/// boot (<see cref="OwnerConnectionString"/>); every serving session runs as <c>support_runtime</c>
/// (<c>-c role=support_runtime</c>), which may only call the schema's <c>fn_*</c> and read its <c>vw_*</c>, so the service
/// holds exactly the rights the schema grants it. The login must be able to take that role: a superuser (a stock Postgres,
/// Railway's) or a member of it. Lazy: the host boots and answers health without a database; a missing or malformed
/// configuration fails the request that needs it, and readiness.
/// </summary>
public sealed class SupportDatabaseConnection
{
    public const string UrlVariable = "DATABASE_URL";

    /// <summary>The role every serving session takes.</summary>
    public const string RuntimeRole = "support_runtime";

    /// <summary>The service's pool; the listener holds one more.</summary>
    public const int MaxPoolSize = 15;
    public const int AcquireTimeoutSeconds = 5;
    public const int IdleLifetimeSeconds = 60;
    public const string ApplicationName = "agent-support";

    /// <summary>The pool's connection string when no database is configured: a name that never resolves, never opened.</summary>
    public const string Unconfigured = "Host=database-not-configured.invalid;Timeout=1";

    private readonly Lazy<string> _owner;

    public SupportDatabaseConnection(IConfiguration configuration)
    {
        var url = configuration[UrlVariable];
        IsConfigured = !string.IsNullOrWhiteSpace(url);
        _owner = new Lazy<string>(() => FromUrl(url)
            ?? throw new InvalidOperationException($"{UrlVariable} is not set."));
    }

    /// <summary>Whether a database is configured (<c>DATABASE_URL</c> set).</summary>
    public bool IsConfigured { get; }

    /// <summary>The login itself: what the boot migration runs as.</summary>
    /// <exception cref="InvalidOperationException">The configuration is missing or malformed.</exception>
    public string OwnerConnectionString => _owner.Value;

    /// <summary>The login, every session as <see cref="RuntimeRole"/>.</summary>
    /// <exception cref="InvalidOperationException">The configuration is missing or malformed.</exception>
    public string ConnectionString => new NpgsqlConnectionStringBuilder(OwnerConnectionString) { Options = "-c role=" + RuntimeRole }.ConnectionString;

    /// <summary><see cref="ConnectionString"/> capped and named, for the API's pool.</summary>
    public string PooledConnectionString => new NpgsqlConnectionStringBuilder(ConnectionString)
    {
        MaxPoolSize = MaxPoolSize,
        MinPoolSize = 0,
        Timeout = AcquireTimeoutSeconds,
        ConnectionIdleLifetime = IdleLifetimeSeconds,
        ApplicationName = ApplicationName,
    }.ConnectionString;

    /// <summary><c>postgres://user:pass@host:port/db?sslmode=require</c> → an Npgsql connection string; null for null.</summary>
    /// <exception cref="InvalidOperationException">Not a postgres:// or postgresql:// URL.</exception>
    public static string? FromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("postgres" or "postgresql"))
            throw new InvalidOperationException($"{UrlVariable} must look like postgres://user:password@host:port/database.");
        var userInfo = uri.UserInfo.Split(':', 2);
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.IsDefaultPort || uri.Port <= 0 ? 5432 : uri.Port,
            Database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')),
            Username = Uri.UnescapeDataString(userInfo[0]),
            Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : null,
        };
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            if (kv[0].Equals("sslmode", StringComparison.OrdinalIgnoreCase) && kv.Length == 2
                && Enum.TryParse<SslMode>(Uri.UnescapeDataString(kv[1]).Replace("-", "", StringComparison.Ordinal), ignoreCase: true, out var mode))
                builder.SslMode = mode;
        }
        return builder.ConnectionString;
    }
}
