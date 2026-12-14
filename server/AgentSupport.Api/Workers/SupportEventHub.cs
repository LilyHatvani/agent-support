using System.Collections.Concurrent;
using System.Text.Json;
using AgentSupport.Core.Logging;
using AgentSupport.Api.Hosting;
using Microsoft.Extensions.Hosting;
using Npgsql;
using ILogger = AgentSupport.Core.Logging.ILogger;
using ILoggerFactory = AgentSupport.Core.Logging.ILoggerFactory;

namespace AgentSupport.Api.Workers;

/// <summary>One <c>support_events</c> notification: ids only (<c>support.support_notify</c>).</summary>
public sealed record SupportEventSignal(Guid TenantId, long Number, string Kind, string Audience, string? Status);

/// <summary>
/// <c>LISTEN support_events</c> on one connection of its own, fanned out to the open staff streams of each tenant. The
/// signal carries ids and a status, never text; a stream re-reads through the staff routes. The connection is reopened
/// with a backoff when it drops; while it is down, streams stay open and quiet (the console's next read catches up).
/// </summary>
public sealed class SupportEventHub(SupportDatabaseConnection database, ILoggerFactory loggerFactory) : BackgroundService
{
    public const string Channel = "support_events";

    private readonly ILogger _logger = loggerFactory.Create<SupportEventHub>();
    private readonly ConcurrentDictionary<Guid, Action<SupportEventSignal>> _subscribers = new();
    private readonly ConcurrentDictionary<Guid, Guid> _tenantOf = new();

    /// <summary>Receives the tenant's signals until disposed.</summary>
    public IDisposable Subscribe(Guid tenantId, Action<SupportEventSignal> onSignal)
    {
        var id = Guid.NewGuid();
        _tenantOf[id] = tenantId;
        _subscribers[id] = onSignal;
        return new Unsubscribe(this, id);
    }

    /// <summary>Delivers a signal to its tenant's subscribers (the listener's path, and a test's).</summary>
    public void Publish(SupportEventSignal signal)
    {
        foreach (var (id, handler) in _subscribers)
        {
            if (_tenantOf.TryGetValue(id, out var tenant) && tenant == signal.TenantId) handler(signal);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!database.IsConfigured) return;
        var backoff = TimeSpan.FromSeconds(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var builder = new NpgsqlConnectionStringBuilder(database.ConnectionString)
                {
                    ApplicationName = SupportDatabaseConnection.ApplicationName + "-listen",
                    Pooling = false,
                    KeepAlive = 30,
                };
                await using var connection = new NpgsqlConnection(builder.ConnectionString);
                await connection.OpenAsync(stoppingToken);
                connection.Notification += (_, e) =>
                {
                    if (Parse(e.Payload) is { } signal) Publish(signal);
                };
                await using (var listen = new NpgsqlCommand($"LISTEN {Channel}", connection))
                    await listen.ExecuteNonQueryAsync(stoppingToken);
                backoff = TimeSpan.FromSeconds(1);
                while (!stoppingToken.IsCancellationRequested)
                    await connection.WaitAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or System.Net.Sockets.SocketException)
            {
                _logger.Log(LogLevel.Info, $"The staff stream's listener dropped ({ex.GetType().Name}); reconnecting in {backoff.TotalSeconds:0}s.");
                try
                {
                    await Task.Delay(backoff, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 60));
            }
        }
    }

    internal static SupportEventSignal? Parse(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.TryGetProperty("tenantId", out var t) && t.TryGetGuid(out var tenant)
                && root.TryGetProperty("number", out var n) && n.TryGetInt64(out var number)
                && root.TryGetProperty("kind", out var k) && k.GetString() is { } kind)
                return new SupportEventSignal(tenant, number, kind,
                    root.TryGetProperty("audience", out var a) ? a.GetString() ?? "staff" : "staff",
                    root.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null);
        }
        catch (JsonException)
        {
            // Not ours.
        }
        return null;
    }

    private sealed class Unsubscribe(SupportEventHub hub, Guid id) : IDisposable
    {
        public void Dispose()
        {
            hub._subscribers.TryRemove(id, out _);
            hub._tenantOf.TryRemove(id, out _);
        }
    }
}
