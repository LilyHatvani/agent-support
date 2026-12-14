using System.Text.Json;
using Dapper;
using Npgsql;

namespace AgentSupport.Core.Persistence;

/// <summary>One target of an erasure job (<c>support_jobs.targets</c>): the row work, one object, a held ticket.</summary>
public sealed record SupportJobTarget(
    string Kind,
    string State,
    string? Key = null,
    long? TicketNumber = null,
    DateTimeOffset? HoldUntil = null,
    string? Reason = null,
    string? Error = null,
    int Attempts = 0);

/// <summary>One <c>support.vw_support_jobs</c> row.</summary>
public sealed record SupportJobRecord
{
    public required Guid JobId { get; init; }
    public required string Kind { get; init; }
    public required Guid SubjectIdentityId { get; init; }
    public required string State { get; init; }
    public required IReadOnlyList<SupportJobTarget> Targets { get; init; }
    public required int Attempts { get; init; }
    public string? LastError { get; init; }
    public string? RequestedByCaller { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
}

/// <summary>What one run of an erasure job's database part left owed: objects to delete, tickets still held.</summary>
public sealed record ErasureRun(string State, IReadOnlyList<string> PendingObjectKeys, IReadOnlyList<long> HeldTicketNumbers);

/// <summary>Erasure jobs and the orphan-account merge: the account lifecycle the platform drives by subject.</summary>
public interface ISupportJobStore
{
    /// <summary>Opens (or returns the open) erasure job for <paramref name="subject"/> under the tenant's issuer.</summary>
    Task<(Guid JobId, bool Created)> RequestErasureAsync(Guid tenantId, string subject, string? requestedByCaller, CancellationToken cancellationToken = default);

    /// <summary>
    /// Merges <paramref name="fromSubject"/> into <paramref name="toSubject"/> under <paramref name="issuer"/> (the
    /// tenant's): the tenant's tickets change requester, the from identity is marked merged and resolves to the target
    /// from then on; messages and events are never rewritten. Returns the moved ticket count (0 for a subject never seen,
    /// or a merge already done).
    /// </summary>
    Task<int> MergeIdentitiesAsync(Guid tenantId, string issuer, string fromSubject, string toSubject, CancellationToken cancellationToken = default);

    /// <summary>Runs the job's database part (re-runnable: a lapsed legal hold is picked up by the next run).</summary>
    Task<ErasureRun> RunErasureAsync(Guid tenantId, Guid jobId, CancellationToken cancellationToken = default);

    /// <summary>Records one object target done or failed; returns the job's state.</summary>
    Task<string> CompleteObjectTargetAsync(Guid tenantId, Guid jobId, string objectKey, bool succeeded, string? error, CancellationToken cancellationToken = default);

    Task<SupportJobRecord?> GetAsync(Guid tenantId, Guid jobId, CancellationToken cancellationToken = default);

    /// <summary>The tenant's pending erasure jobs, oldest change first.</summary>
    Task<IReadOnlyList<SupportJobRecord>> ListPendingAsync(Guid tenantId, int limit, CancellationToken cancellationToken = default);
}

public sealed class SupportJobStore(NpgsqlDataSource dataSource) : ISupportJobStore
{
    private const string Columns =
        "job_id, kind, subject_identity_id, state, targets::text AS targets, attempts, last_error, requested_by_caller, created_at, updated_at, completed_at";

    public Task<(Guid JobId, bool Created)> RequestErasureAsync(Guid tenantId, string subject, string? requestedByCaller, CancellationToken cancellationToken = default) =>
        SupportDb.WriteAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            var row = await connection.QuerySingleAsync<RequestRow>(new CommandDefinition(
                "SELECT job_id, created FROM support.fn_support_request_erasure(@tenant_id, @subject, @caller)",
                new { tenant_id = tenantId, subject, caller = requestedByCaller }, transaction, cancellationToken: cancellationToken));
            return (row.job_id, row.created);
        }, cancellationToken);

    public Task<int> MergeIdentitiesAsync(Guid tenantId, string issuer, string fromSubject, string toSubject, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(issuer);
        ArgumentException.ThrowIfNullOrEmpty(fromSubject);
        ArgumentException.ThrowIfNullOrEmpty(toSubject);
        return SupportDb.WriteAsync(dataSource, tenantId, (connection, transaction) =>
            connection.QuerySingleAsync<int>(new CommandDefinition(
                "SELECT support.fn_support_merge_identities(@tenant_id, @issuer, @from_subject, @to_subject)",
                new { tenant_id = tenantId, issuer, from_subject = fromSubject, to_subject = toSubject }, transaction,
                cancellationToken: cancellationToken)),
            cancellationToken);
    }

    public Task<ErasureRun> RunErasureAsync(Guid tenantId, Guid jobId, CancellationToken cancellationToken = default) =>
        SupportDb.WriteAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            // The request half first, in the same transaction (0005_requests.sql): the person's filings lose their words and
            // their files become the job's object targets, which fn_support_run_erasure keeps and returns with its own.
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT support.fn_support_erase_requests(@tenant_id, @job_id)",
                new { tenant_id = tenantId, job_id = jobId }, transaction, cancellationToken: cancellationToken));
            var row = await connection.QuerySingleAsync<RunRow>(new CommandDefinition(
                "SELECT job_state, pending_object_keys, held_ticket_numbers FROM support.fn_support_run_erasure(@tenant_id, @job_id)",
                new { tenant_id = tenantId, job_id = jobId }, transaction, cancellationToken: cancellationToken));
            return new ErasureRun(row.job_state, row.pending_object_keys ?? [], row.held_ticket_numbers ?? []);
        }, cancellationToken);

    public Task<string> CompleteObjectTargetAsync(Guid tenantId, Guid jobId, string objectKey, bool succeeded, string? error, CancellationToken cancellationToken = default) =>
        SupportDb.WriteAsync(dataSource, tenantId, (connection, transaction) =>
            connection.QuerySingleAsync<string>(new CommandDefinition(
                "SELECT support.fn_support_complete_erasure_target(@tenant_id, @job_id, @key, @succeeded, @error)",
                new { tenant_id = tenantId, job_id = jobId, key = objectKey, succeeded, error }, transaction, cancellationToken: cancellationToken)),
            cancellationToken);

    public Task<SupportJobRecord?> GetAsync(Guid tenantId, Guid jobId, CancellationToken cancellationToken = default) =>
        SupportDb.ReadAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            var row = await connection.QueryFirstOrDefaultAsync<JobRow>(new CommandDefinition(
                $"SELECT {Columns} FROM support.vw_support_jobs WHERE tenant_id = @tenant_id AND job_id = @job_id",
                new { tenant_id = tenantId, job_id = jobId }, transaction, cancellationToken: cancellationToken));
            return row is null ? null : ToJob(row);
        }, cancellationToken);

    public Task<IReadOnlyList<SupportJobRecord>> ListPendingAsync(Guid tenantId, int limit, CancellationToken cancellationToken = default) =>
        SupportDb.ReadAsync<IReadOnlyList<SupportJobRecord>>(dataSource, tenantId, async (connection, transaction) =>
            (await connection.QueryAsync<JobRow>(new CommandDefinition(
                $"SELECT {Columns} FROM support.vw_support_jobs WHERE tenant_id = @tenant_id AND state = 'pending' " +
                "AND kind = 'identity_erasure' ORDER BY updated_at LIMIT @limit",
                new { tenant_id = tenantId, limit = Math.Clamp(limit, 1, 500) }, transaction, cancellationToken: cancellationToken)))
            .Select(ToJob).ToArray(), cancellationToken);

    /// <summary>The targets column, read field by field (a target the schema adds later is kept, its unknown fields ignored).</summary>
    public static IReadOnlyList<SupportJobTarget> ParseTargets(string json)
    {
        using var document = JsonDocument.Parse(string.IsNullOrEmpty(json) ? "[]" : json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return [];
        var targets = new List<SupportJobTarget>();
        foreach (var e in document.RootElement.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            targets.Add(new SupportJobTarget(
                Kind: Text(e, "kind") ?? "unknown",
                State: Text(e, "state") ?? "pending",
                Key: Text(e, "key"),
                TicketNumber: e.TryGetProperty("number", out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt64(out var number) ? number : null,
                HoldUntil: e.TryGetProperty("until", out var u) && u.ValueKind == JsonValueKind.String && u.TryGetDateTimeOffset(out var until) ? until.ToUniversalTime() : null,
                Reason: Text(e, "reason"),
                Error: Text(e, "error"),
                Attempts: e.TryGetProperty("attempts", out var a) && a.ValueKind == JsonValueKind.Number && a.TryGetInt32(out var attempts) ? attempts : 0));
        }
        return targets;

        static string? Text(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    private static SupportJobRecord ToJob(JobRow r) => new()
    {
        JobId = r.job_id,
        Kind = r.kind,
        SubjectIdentityId = r.subject_identity_id,
        State = r.state,
        Targets = ParseTargets(r.targets),
        Attempts = r.attempts,
        LastError = r.last_error,
        RequestedByCaller = r.requested_by_caller,
        CreatedAt = SupportDb.Utc(r.created_at),
        UpdatedAt = SupportDb.Utc(r.updated_at),
        CompletedAt = SupportDb.Utc(r.completed_at),
    };

#pragma warning disable IDE1006 // snake_case mirrors the functions' and views' columns
    private sealed class RequestRow
    {
        public Guid job_id { get; init; }
        public bool created { get; init; }
    }

    private sealed class RunRow
    {
        public string job_state { get; init; } = "";
        public string[]? pending_object_keys { get; init; }
        public long[]? held_ticket_numbers { get; init; }
    }

    private sealed class JobRow
    {
        public Guid job_id { get; init; }
        public string kind { get; init; } = "";
        public Guid subject_identity_id { get; init; }
        public string state { get; init; } = "";
        public string targets { get; init; } = "[]";
        public int attempts { get; init; }
        public string? last_error { get; init; }
        public string? requested_by_caller { get; init; }
        public DateTime created_at { get; init; }
        public DateTime updated_at { get; init; }
        public DateTime? completed_at { get; init; }
    }
#pragma warning restore IDE1006
}
