using Npgsql;

namespace AgentSupport.Api.Tests.Support;

/// <summary>A connection string as the <c>DATABASE_URL</c> the service reads.</summary>
internal static class DatabaseUrl
{
    public static string For(string connectionString)
    {
        var b = new NpgsqlConnectionStringBuilder(connectionString);
        var password = b.Password ?? Environment.GetEnvironmentVariable("PGPASSWORD");
        var user = Uri.EscapeDataString(b.Username ?? "postgres") + (password is null ? "" : ":" + Uri.EscapeDataString(password));
        return $"postgres://{user}@{b.Host}:{b.Port}/{Uri.EscapeDataString(b.Database ?? "postgres")}";
    }
}
