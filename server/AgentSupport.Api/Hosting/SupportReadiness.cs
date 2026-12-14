using AgentSupport.Core.Logging;
using AgentSupport.Client;
using AgentSupport.Core.Persistence;
using AgentSupport.Api.Auth;
using AgentSupport.Core.Tenants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Npgsql;
using ILogger = AgentSupport.Core.Logging.ILogger;
using ILoggerFactory = AgentSupport.Core.Logging.ILoggerFactory;

namespace AgentSupport.Api.Hosting;

/// <summary>Whether the integrated tenant answers with the issuer this host validates against. False or throwing: not ready.</summary>
public interface ISupportReadinessProbe
{
    Task<bool> ProbeAsync(CancellationToken cancellationToken);
}

/// <summary>The integrated tenant this instance serves, from <see cref="SupportIdentity.TenantKeyVariable"/>; null: none.</summary>
public sealed record IntegratedTenantSettings(string? Key)
{
    public static IntegratedTenantSettings From(IConfiguration configuration) =>
        new(SupportIdentity.ResolveTenantKey(name => configuration[name]));
}

/// <summary>
/// The probe: the database answers, schema included. With an integrated tenant configured, also: that tenant exists; its
/// <c>identity_issuer</c> is set (written here, through <c>support.fn_set_tenant_issuer</c>, when still NULL: it sets a NULL
/// value once and refuses to change a set one) and equals the trusted issuer. A mismatch is never ready: it would
/// silently orphan every ticket from its requester, so the deploy fails instead.
/// </summary>
/// <remarks>Its own one-connection data source: readiness is unauthenticated.</remarks>
public sealed class SupportReadinessProbe(
    SupportDatabaseConnection database, SupportTokenSettings token, IntegratedTenantSettings integrated, ILoggerFactory loggerFactory)
    : ISupportReadinessProbe, IAsyncDisposable
{
    private readonly ILogger _logger = loggerFactory.Create<SupportReadinessProbe>();
    private readonly Lock _create = new();
    private NpgsqlDataSource? _dataSource;
    private SupportTenantStore? _tenants;
    private SetIssuerResult? _reported;

    public async Task<bool> ProbeAsync(CancellationToken cancellationToken)
    {
        var tenants = Tenants();
        if (integrated.Key is not { } key)
        {
            // No integrated tenant: ready when the database answers a read of the schema.
            _ = await tenants.GetByKeyAsync("-", cancellationToken);
            return true;
        }

        var tenant = await tenants.GetByKeyAsync(key, cancellationToken);
        if (tenant is null)
        {
            // Configuration names it, so it is made here: provisioning, as the import's seed was, for an importer to fill
            // before it activates. A community under the key, or another integrated tenant, refuses and stays not ready.
            try
            {
                if (await tenants.EnsureIntegratedAsync(key, cancellationToken))
                    _logger.Log(LogLevel.Info, $"The integrated tenant '{key}' was created (provisioning).");
            }
            catch (SupportRefusalException refused)
            {
                return Report(SetIssuerResult.Conflict, $"the integrated tenant '{key}' can't be created ({refused.DatabaseCode})");
            }
            tenant = await tenants.GetByKeyAsync(key, cancellationToken);
            if (tenant is null) return Report(SetIssuerResult.NotFound, $"the integrated tenant '{key}' doesn't exist");
        }
        // Only an integrated tenant takes its issuer from here: a community tenant under that key is never stamped.
        if (tenant.Kind != SupportTenantKind.Integrated)
            return Report(SetIssuerResult.Conflict, $"the tenant '{key}' isn't the integrated tenant");
        if (token.Issuer is not { } trusted)
            return Report(SetIssuerResult.Conflict, $"the integrated tenant '{key}' is configured but no trusted issuer is");

        if (tenant.IdentityIssuer is null)
        {
            var set = await tenants.SetIssuerAsync(tenant.Key, trusted, cancellationToken);
            if (set is SetIssuerResult.Set) _logger.Log(LogLevel.Info, $"The integrated tenant's identity issuer is now {trusted}.");
            tenant = await tenants.GetByKeyAsync(key, cancellationToken);
        }

        if (tenant?.IdentityIssuer is not { } issuer || !string.Equals(issuer, trusted, StringComparison.Ordinal))
            return Report(SetIssuerResult.Conflict,
                $"the integrated tenant's identity issuer ({tenant?.IdentityIssuer ?? "unset"}) isn't the one this host validates ({trusted}); a change is a reviewed migration");
        return true;
    }

    private bool Report(SetIssuerResult result, string why)
    {
        if (_reported != result)
        {
            _reported = result;
            _logger.Log(LogLevel.Warning, $"Not ready: {why}.");
        }
        return false;
    }

    private SupportTenantStore Tenants()
    {
        lock (_create)
        {
            if (_tenants is not null) return _tenants;
            _dataSource = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(database.ConnectionString)
            {
                MaxPoolSize = 1,
                MinPoolSize = 0,
                Timeout = 2,
                CommandTimeout = 2,
                ConnectionIdleLifetime = SupportDatabaseConnection.IdleLifetimeSeconds,
                ApplicationName = SupportDatabaseConnection.ApplicationName + "-readiness",
            }.ConnectionString);
            return _tenants = new SupportTenantStore(_dataSource);
        }
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlDataSource? dataSource;
        lock (_create) dataSource = _dataSource;
        if (dataSource is not null) await dataSource.DisposeAsync();
    }
}

/// <summary>
/// Readiness, which Railway's deployment gate reads and anyone can call: one check at a time shared by every caller,
/// its answer reused for 2 s, never outliving its 3 s deadline (the CommunityReadiness shape). A host with no database
/// configured (a test host) is ready.
/// </summary>
public sealed class SupportReadiness(SupportDatabaseConnection database, ISupportReadinessProbe probe, TimeProvider clock, ILoggerFactory loggerFactory)
{
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan ReuseFor = TimeSpan.FromSeconds(2);

    private readonly ILogger _logger = loggerFactory.Create<SupportReadiness>();
    private readonly Lock _gate = new();
    private Task<bool>? _inFlight;
    private (bool Ready, long CheckedAt)? _last;

    public Task<bool> IsReadyAsync()
    {
        if (!database.IsConfigured) return Task.FromResult(true);
        lock (_gate)
        {
            if (_last is { } last && clock.GetElapsedTime(last.CheckedAt) < ReuseFor) return Task.FromResult(last.Ready);
            return _inFlight ??= Task.Run(CheckAsync);
        }
    }

    private async Task<bool> CheckAsync()
    {
        bool ready;
        using var deadline = new CancellationTokenSource(Deadline, clock);
        try
        {
            ready = await probe.ProbeAsync(deadline.Token).WaitAsync(deadline.Token);
        }
        catch (Exception ex)
        {
            ready = false;
            _logger.Log(LogLevel.Debug, $"Readiness check failed: {ex.GetType().Name}.");
        }
        lock (_gate)
        {
            _last = (ready, clock.GetTimestamp());
            _inFlight = null;
        }
        return ready;
    }
}

/// <summary>Writes the tenant's issuer at startup by running readiness once, so it is set before the first probe.</summary>
public sealed class IssuerBootstrap(SupportReadiness readiness) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = readiness.IsReadyAsync();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
