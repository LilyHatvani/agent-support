using System.Text.Json;
using AgentSupport.Core.Logging;
using AgentSupport.Client;
using AgentSupport.Client.Wire;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Tenants;
using AgentSupport.Api.Adapter;
using AgentSupport.Api.Hosting;
using AgentSupport.Api.Storage;
using Microsoft.Extensions.Hosting;
using ILogger = AgentSupport.Core.Logging.ILogger;
using ILoggerFactory = AgentSupport.Core.Logging.ILoggerFactory;

namespace AgentSupport.Api.Workers;

/// <summary>
/// The tenants this host's workers serve. The adapter's outbox serves the configured integrated tenant only; the upload
/// sweep and erasure serve it and every community tenant on the instance. A tenant that doesn't exist yet is skipped.
/// </summary>
public sealed class WorkerTenants(
    ISupportTenantStore tenants, AgentSupport.Api.Hosting.IntegratedTenantSettings integrated, AgentSupport.Core.Standalone.SupportCommunityStore communities)
{
    public IReadOnlyList<string> Keys { get; } = integrated.Key is { } key ? [key] : [];

    /// <summary>The integrated tenant, when configured and present (the adapter's outbox).</summary>
    public async Task<IReadOnlyList<SupportTenant>> ListAsync(CancellationToken cancellationToken)
    {
        var found = new List<SupportTenant>();
        foreach (var key in Keys)
        {
            if (await tenants.GetByKeyAsync(key, cancellationToken) is { Kind: SupportTenantKind.Integrated } tenant) found.Add(tenant);
        }
        return found;
    }

    /// <summary>The integrated tenant and every community tenant (the upload sweep and erasure).</summary>
    public async Task<IReadOnlyList<SupportTenant>> ListServedAsync(CancellationToken cancellationToken)
    {
        var found = (await ListAsync(cancellationToken)).ToList();
        foreach (var community in await communities.ListAsync(cancellationToken))
        {
            if (await tenants.GetByIdAsync(community.TenantId, cancellationToken) is { Kind: SupportTenantKind.Community } tenant) found.Add(tenant);
        }
        return found;
    }
}

/// <summary>A periodic worker: one pass every <see cref="Interval"/>, a failed pass logged and retried on the next.</summary>
public abstract class PeriodicWorker(SupportDatabaseConnection database, ILoggerFactory loggerFactory) : BackgroundService
{
    private readonly SemaphoreSlim _wake = new(0, 1);

    protected ILogger Logger { get; } = loggerFactory.Create("AgentSupport.Api.Workers");

    protected abstract TimeSpan Interval { get; }

    protected abstract string Name { get; }

    /// <summary>Runs the next pass now instead of at the next interval.</summary>
    public void Wake()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    /// <summary>One pass; public so a test runs exactly one.</summary>
    public abstract Task RunOnceAsync(CancellationToken cancellationToken);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!database.IsConfigured) return;
        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
                failures = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // A database or bucket blip is routine for a worker: Info until it repeats, then a Warning (it pages).
                failures++;
                Logger.Log(failures >= 5 ? LogLevel.Warning : LogLevel.Info, ex, $"{Name} pass failed ({failures} in a row).");
            }
            try
            {
                await _wake.WaitAsync(Interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}

/// <summary>
/// The platform side of the outbox (<c>support_deliveries</c>, owner <c>adapter</c>): user events, notifications and
/// the staff re-publish, posted to the adapter. A claim is a lease (60 s); an adapter refusal that will never
/// succeed fails the row, anything else returns it with a backoff (the schema's, up to the 10th attempt).
/// </summary>
public sealed class OutboxWorker(
    SupportDatabaseConnection database, WorkerTenants tenants, ISupportOutboxStore outbox, ITenantAdapter adapter, ILoggerFactory loggerFactory)
    : PeriodicWorker(database, loggerFactory)
{
    protected override TimeSpan Interval => TimeSpan.FromSeconds(5);
    protected override string Name => "Outbox fan-out";

    public override async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        foreach (var tenant in await tenants.ListAsync(cancellationToken))
        {
            // Rows a migration copied in are the old system's until cutover (the claim refuses while provisioning).
            if (tenant.State == SupportTenantState.Provisioning) continue;
            // The adapter unconfigured is the dark state, not a failure: the rows wait (none is spent on a retry).
            if (!adapter.IsConfigured) continue;
            var claimed = await outbox.ClaimAsync(tenant.Id, DeliveryOwnerKinds.Adapter, null, 25, 60, cancellationToken);
            foreach (var delivery in claimed)
            {
                try
                {
                    await DispatchAsync(delivery, cancellationToken);
                    await outbox.CompleteAsync(tenant.Id, delivery.DeliveryId, DeliveryOwnerKinds.Adapter, null, null, cancellationToken);
                }
                catch (TenantAdapterUnavailableException ex)
                {
                    await outbox.FailAsync(tenant.Id, delivery.DeliveryId, DeliveryOwnerKinds.Adapter, null, ex.Message, ex.Retryable, cancellationToken);
                }
                catch (JsonException ex)
                {
                    // A payload erasure redacted ({"redacted": true}) or one this build can't read: never sendable.
                    await outbox.FailAsync(tenant.Id, delivery.DeliveryId, DeliveryOwnerKinds.Adapter, null, $"payload: {ex.Message}", false, cancellationToken);
                }
            }
        }
    }

    private Task DispatchAsync(ClaimedSupportDelivery delivery, CancellationToken cancellationToken) => delivery.Kind switch
    {
        DeliveryKinds.UserEvent => adapter.UserEventAsync(Read<UserEventRequest>(delivery), cancellationToken),
        // The delivery id makes the notification once, however often the lease is re-taken ('s header).
        DeliveryKinds.Notification => adapter.NotificationAsync(Read<NotificationRequest>(delivery), delivery.DeliveryId.ToString("N"), cancellationToken),
        DeliveryKinds.StaffEvent => adapter.StaffEventAsync(Read<StaffEventRequest>(delivery), cancellationToken),
        _ => throw new JsonException($"An adapter delivery of kind {delivery.Kind}."),
    };

    private static T Read<T>(ClaimedSupportDelivery delivery) =>
        JsonSerializer.Deserialize<T>(delivery.PayloadJson, SupportJson.Options) ?? throw new JsonException("An empty payload.");
}

/// <summary>
/// The upload staging sweep: expired unconsumed records go with their objects; any staging or intermediate object
/// older than 25 h goes whatever the database says; a sealed object no row names after 24 h goes (the orphan rule).
/// </summary>
public sealed class StagingSweepWorker(
    SupportDatabaseConnection database, WorkerTenants tenants, ISupportUploadStore uploads, ISupportObjectStore objects, AttachmentPipeline pipeline,
    TimeProvider clock, ILoggerFactory loggerFactory)
    : PeriodicWorker(database, loggerFactory)
{
    public static readonly TimeSpan StagingLife = TimeSpan.FromHours(25);
    public static readonly TimeSpan OrphanLife = TimeSpan.FromHours(24);
    private const int PassLimit = 1000;

    protected override TimeSpan Interval => TimeSpan.FromMinutes(30);
    protected override string Name => "Upload staging sweep";

    public override async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        if (!objects.IsConfigured) return;
        var now = clock.GetUtcNow();
        var known = await tenants.ListServedAsync(cancellationToken);
        foreach (var tenant in known)
            await pipeline.DeleteQuietlyAsync(await uploads.SweepExpiredAsync(tenant.Id, 500, cancellationToken));

        foreach (var prefix in new[] { AttachmentPipeline.StagingPrefix, AttachmentPipeline.IntermediatePrefix })
            await pipeline.DeleteQuietlyAsync((await objects.ListOlderThanAsync(prefix, now - StagingLife, PassLimit, cancellationToken)).Select(o => o.Key));

        var sealedObjects = await objects.ListOlderThanAsync(AttachmentPipeline.FinalPrefix, now - OrphanLife, PassLimit, cancellationToken);
        foreach (var group in sealedObjects.GroupBy(o => AttachmentPipeline.TenantOfKey(o.Key)))
        {
            // A key of no tenant this host serves is left alone: not ours to judge.
            if (group.Key is not { } tenantId || known.All(t => t.Id != tenantId)) continue;
            var keys = group.Select(o => o.Key).ToArray();
            var referenced = await uploads.ReferencedObjectKeysAsync(tenantId, keys, cancellationToken);
            var orphans = keys.Where(k => !referenced.Contains(k)).ToArray();
            if (orphans.Length > 0)
            {
                Logger.Log(LogLevel.Info, $"Deleting {orphans.Length} sealed support object(s) no row names.");
                await pipeline.DeleteQuietlyAsync(orphans);
            }
        }
    }
}

/// <summary>
/// Erasure jobs and legal-hold expiry: a new job's database part runs at once; an object target is deleted and
/// recorded, a failed delete retried with a backoff (the job stays <c>pending</c>, never "erased" before it is);
/// a job held by a legal hold re-runs once a hold it lists has lapsed (the daily hold check, gap 5), which then
/// erases the formerly held tickets too.
/// </summary>
public sealed class ErasureWorker(
    SupportDatabaseConnection database, WorkerTenants tenants, ISupportJobStore jobs, ISupportObjectStore objects, TimeProvider clock,
    ILoggerFactory loggerFactory)
    : PeriodicWorker(database, loggerFactory)
{
    protected override TimeSpan Interval => TimeSpan.FromSeconds(30);
    protected override string Name => "Erasure";

    public override async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        foreach (var tenant in await tenants.ListServedAsync(cancellationToken))
        {
            foreach (var job in await jobs.ListPendingAsync(tenant.Id, 50, cancellationToken))
            {
                var rowsDone = job.Targets.Any(t => t.Kind == "rows" && t.State == "done");
                var holdLapsed = job.Targets.Any(t => t.Kind == "held" && t.HoldUntil is { } until && until <= now);
                var objectsOwed = job.Targets.Where(t => t.Kind == "object" && t.State == "pending" && t.Key is not null).ToArray();
                var backoff = TimeSpan.FromMinutes(Math.Min(Math.Pow(2, objectsOwed.Select(t => t.Attempts).DefaultIfEmpty(0).Max()), 360));
                var retryDue = objectsOwed.Length > 0 && (objectsOwed.All(t => t.Attempts == 0) || now - job.UpdatedAt >= backoff);
                if (rowsDone && !holdLapsed && !retryDue) continue;

                var keys = objectsOwed.Select(t => t.Key!).ToList();
                if (!rowsDone || holdLapsed)
                {
                    var run = await jobs.RunErasureAsync(tenant.Id, job.JobId, cancellationToken);
                    keys = run.PendingObjectKeys.ToList();
                }
                if (!objects.IsConfigured) continue;
                foreach (var key in keys)
                {
                    try
                    {
                        await objects.DeleteAsync(key, cancellationToken);
                        await jobs.CompleteObjectTargetAsync(tenant.Id, job.JobId, key, true, null, cancellationToken);
                    }
                    catch (SupportStorageException ex)
                    {
                        await jobs.CompleteObjectTargetAsync(tenant.Id, job.JobId, key, false, ex.Message, cancellationToken);
                    }
                }
            }
        }
    }
}
