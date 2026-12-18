using System.Collections.Concurrent;
using System.Security.Cryptography;
using AgentSupport.Core.Logging;
using AgentSupport.Client.Wire;
using AgentSupport.Core.Authorization;
using AgentSupport.Api.Adapter;
using AgentSupport.Api.Storage;
using ILogger = AgentSupport.Core.Logging.ILogger;
using ILoggerFactory = AgentSupport.Core.Logging.ILoggerFactory;

namespace AgentSupport.Api.Tests.Support;

/// <summary>
/// The platform's adapter, stubbed at the HTTP boundary's interface: each subject's live answer, what refs an actor
/// may see, and every event / notification posted. <see cref="Down"/> makes every call unavailable.
/// </summary>
public sealed class FakeAdapter : ITenantAdapter, ICapabilitySource
{
    public ConcurrentDictionary<string, CapabilitiesResponse> Answers { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, string> Names { get; } = new(StringComparer.Ordinal);
    public HashSet<string> VisibleRefs { get; } = new(StringComparer.Ordinal);
    public ConcurrentQueue<object> Posted { get; } = new();
    public volatile bool Down;

    /// <summary>Subjects whose capability question alone is unavailable (the adapter answers the rest).</summary>
    public ConcurrentDictionary<string, bool> DownFor { get; } = new(StringComparer.Ordinal);
    private int _capabilityCalls;

    public int CapabilityCalls => Volatile.Read(ref _capabilityCalls);

    public bool IsConfigured => true;

    public void Staff(string sub, string name, params string[] capabilities) =>
        Answers[sub] = new CapabilitiesResponse("ok", capabilities, name);

    public void Revoke(string sub) => Answers[sub] = new CapabilitiesResponse("ok", [], Names.GetValueOrDefault(sub));

    /// <summary>Runs while a subject's capabilities are being asked, before the answer: what happens meanwhile elsewhere.</summary>
    public Func<string, Task>? OnAsk { get; set; }

    public async Task<CapabilitiesResponse> CapabilitiesAsync(string sub, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _capabilityCalls);
        if (OnAsk is { } meanwhile) await meanwhile(sub);
        if (Down || DownFor.ContainsKey(sub)) throw new TenantAdapterUnavailableException("down");
        return Answers.TryGetValue(sub, out var answer) ? answer : new CapabilitiesResponse("ok", [], null);
    }

    async Task<CapabilitySnapshot> ICapabilitySource.GetAsync(string subject, CancellationToken cancellationToken)
    {
        try
        {
            var a = await CapabilitiesAsync(subject, cancellationToken);
            return new CapabilitySnapshot(a.Standing == "ok" ? AccountStanding.Ok : AccountStanding.Banned, a.Capabilities.ToHashSet(), a.DisplayName);
        }
        catch (TenantAdapterUnavailableException ex)
        {
            throw new CapabilitySourceUnavailableException(ex.Message, ex);
        }
    }

    public Task<EntityRefsResolveResponse> ResolveRefsAsync(string actorSub, IReadOnlyList<string> refs, CancellationToken cancellationToken)
    {
        if (Down) throw new TenantAdapterUnavailableException("down");
        return Task.FromResult(new EntityRefsResolveResponse(refs.Select(r => new EntityRefResolution(r, VisibleRefs.Contains(r))).ToArray()));
    }

    public Task<IdentitiesProfileResponse> ProfilesAsync(IReadOnlyList<string> subs, CancellationToken cancellationToken)
    {
        if (Down) throw new TenantAdapterUnavailableException("down");
        return Task.FromResult(new IdentitiesProfileResponse(subs.Select(s => new IdentityProfile(s, Names.GetValueOrDefault(s), false)).ToArray()));
    }

    public Task<StaffMembersResponse> StaffMembersAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new StaffMembersResponse(Answers.Where(a => a.Value.Capabilities.Contains("ticket.act"))
            .Select(a => new StaffMember(a.Key, a.Value.DisplayName)).ToArray()));

    public Task StaffEventAsync(StaffEventRequest request, CancellationToken cancellationToken) => Post(request);
    public Task UserEventAsync(UserEventRequest request, CancellationToken cancellationToken) => Post(request);
    public Task NotificationAsync(NotificationRequest request, string? idempotencyKey, CancellationToken cancellationToken) => Post(request);

    private Task Post(object request)
    {
        if (Down) throw new TenantAdapterUnavailableException("down");
        Posted.Enqueue(request);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Support's bucket, in memory: what a browser POSTs through a policy is <see cref="BrowserPost"/> (the policy's exact key,
/// its type, its size range enforced as the bucket would); copies, reads, deletes and listings behave as S3's do.
/// </summary>
public sealed class InMemoryObjectStore : ISupportObjectStore
{
    public sealed record Stored(byte[] Bytes, string ContentType, DateTimeOffset LastModified);

    public ConcurrentDictionary<string, Stored> Objects { get; } = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string ContentType, long Max)> _policies = new(StringComparer.Ordinal);

    public bool IsConfigured => true;

    public PostPolicy CreatePostPolicy(string key, string contentType, long maxBytes, TimeSpan ttl)
    {
        _policies[key] = (contentType, maxBytes);
        return new PostPolicy("https://bucket.test/support-attachments",
            new Dictionary<string, string> { ["key"] = key, ["Content-Type"] = contentType, ["policy"] = "p" }, DateTimeOffset.UtcNow.Add(ttl));
    }

    /// <summary>The browser's multipart POST through a policy: false when the bucket would refuse it (403).</summary>
    public bool BrowserPost(string key, byte[] bytes, string contentType)
    {
        if (!_policies.TryGetValue(key, out var policy) || policy.ContentType != contentType || bytes.Length < 1 || bytes.Length > policy.Max)
            return false;
        Objects[key] = new Stored(bytes, contentType, DateTimeOffset.UtcNow);
        return true;
    }

    public Task<(string Url, DateTimeOffset ExpiresAt)> PresignDownloadAsync(string key, string fileName, string contentType, TimeSpan ttl) =>
        Task.FromResult(($"https://bucket.test/support-attachments/{key}?signed", DateTimeOffset.UtcNow.Add(ttl)));

    public Task<bool> CopyAsync(string sourceKey, string destinationKey, CancellationToken cancellationToken)
    {
        if (!Objects.TryGetValue(sourceKey, out var source)) return Task.FromResult(false);
        Objects[destinationKey] = source with { LastModified = DateTimeOffset.UtcNow };
        return Task.FromResult(true);
    }

    public Task<ObjectDigest?> DigestAsync(string key, CancellationToken cancellationToken) =>
        Task.FromResult(Objects.TryGetValue(key, out var o)
            ? new ObjectDigest(o.Bytes.Length, Convert.ToHexString(SHA256.HashData(o.Bytes)).ToLowerInvariant(), o.ContentType)
            : null);

    public async Task PutAsync(string key, Stream content, string contentType, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, cancellationToken);
        Objects[key] = new Stored(buffer.ToArray(), contentType, DateTimeOffset.UtcNow);
    }

    public Task<ObjectRead?> OpenAsync(string key, CancellationToken cancellationToken) =>
        Task.FromResult(Objects.TryGetValue(key, out var o) ? new ObjectRead(new MemoryStream(o.Bytes), o.ContentType, o.Bytes.Length) : null);

    public Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        Objects.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<StoredObject>> ListOlderThanAsync(string prefix, DateTimeOffset olderThan, int limit, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<StoredObject>>(Objects
            .Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal) && o.Value.LastModified < olderThan)
            .Take(limit).Select(o => new StoredObject(o.Key, o.Value.LastModified)).ToArray());

    /// <summary>Makes every object look <paramref name="age"/> old (the sweep's clock is the bucket's LastModified).</summary>
    public void Age(TimeSpan age)
    {
        foreach (var (key, value) in Objects) Objects[key] = value with { LastModified = value.LastModified - age };
    }
}

/// <summary>Every line the host logs, kept for assertions.</summary>
public sealed class CapturingLoggerFactory : ILoggerFactory
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public ILogger Create(string source) => new Capturing(source, Lines);
    public ILogger Create<T>() => Create(typeof(T).Name);
    public ILogger Create(Type type) => Create(type.Name);

    private sealed class Capturing(string source, ConcurrentQueue<string> lines) : ILogger
    {
        public string Source => source;
        public void Log(LogLevel level, string message) => lines.Enqueue($"{level} {source}: {message}");
        public void Log(LogLevel level, Exception exception) => lines.Enqueue($"{level} {source}: {exception}");
        public void Log(LogLevel level, Exception exception, string message) => lines.Enqueue($"{level} {source}: {message} {exception}");
    }
}
