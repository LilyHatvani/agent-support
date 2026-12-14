using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using AgentSupport.Client;
using AgentSupport.Client.Wire;
using AgentSupport.Core.Tests.Database;
using AgentSupport.Api.Storage;
using AgentSupport.Api.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentSupport.Api.Tests;

/// <summary>
/// <c>PUT ingest/attachments/{legacyAttachmentId}</c> under concurrency, made deterministic by a
/// bucket that runs a hook inside the route: a re-send whose shortcut races a removal is told to retry by the database and
/// stores the file in full under a fresh, verified key; and the one slot serialises two sends, the second waiting (never
/// refused) until the first has finished. Each test owns a fresh database: ingest needs the integrated tenant provisioning.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class IngestAttachmentRaceTests : IAsyncLifetime
{
    private const string Batches = "/api/internal/helpdesk/tenants/main/ingest/batches";
    private static readonly DateTimeOffset T0 = new(2026, 2, 3, 10, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly SupportDatabaseFixture _database = new();

    public async ValueTask InitializeAsync() => await _database.InitializeAsync();

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    /// <summary>The provisioning host, and a migrator client of a second one over the same database whose bucket is hooked.</summary>
    private static async Task<(SupportApiFactory Api, HookedObjectStore Bucket, HttpClient Migrator)> HostsAsync(SupportDatabaseFixture database)
    {
        var api = new SupportApiFactory(database);
        await api.ReadyAsync();
        var hooked = new HookedObjectStore(api.Bucket);
        var host = api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<ISupportObjectStore>(hooked)));
        var client = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add(SupportServiceCallers.CallerHeader, SupportServiceCallers.Importer);
        client.DefaultRequestHeaders.Add(SupportServiceCallers.SecretHeader, SupportApiFactory.MigratorSecret);
        return (api, hooked, client);
    }

    private static string Sha256Of(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static async Task<long> MigrateAsync(HttpClient migrator, string checkpoint)
    {
        var author = $"{SupportDatabaseFixture.Unique()}";
        long ticket = SupportDatabaseFixture.Unique(), message = SupportDatabaseFixture.Unique();
        var response = await migrator.PostJsonAsync(Batches, new IngestBatchRequest(checkpoint,
            Tickets: [new LegacyTicket(ticket, null, author, null, "open", "normal", "Charged twice", "web", "web", false, T0, T0)],
            Messages: [new LegacyMessage(message, ticket, "requester", "public", false, false, "My receipt is attached.", "web", T0, author)]));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return message;
    }

    private static Task<HttpResponseMessage> PutAsync(HttpClient client, long legacyAttachmentId, long messageLegacyId, byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        content.Headers.Add(HttpSupportServiceClient.Sha256Header, Sha256Of(bytes));
        content.Headers.Add(HttpSupportServiceClient.FileNameHeader, "receipt.pdf");
        content.Headers.Add(HttpSupportServiceClient.LegacyMessageIdHeader, messageLegacyId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return client.PutAsync($"/api/internal/helpdesk/tenants/main/ingest/attachments/{legacyAttachmentId}", content);
    }

    private static string[] FinalKeys(SupportApiFactory api) => api.Bucket.Objects.Keys.Where(k => k.StartsWith("t/", StringComparison.Ordinal)).ToArray();

    [Fact]
    public async Task A_resend_whose_shortcut_races_a_removal_is_stored_in_full_under_a_fresh_verified_key()
    {
        var (api, bucket, migrator) = await HostsAsync(_database);
        await using var apiLease = api;
        using var migratorLease = migrator;
        using var plain = api.Service(SupportServiceCallers.Importer, SupportApiFactory.MigratorSecret);
        var message = await MigrateAsync(migrator, "1");
        var bytes = Encoding.UTF8.GetBytes("%PDF-1.4 the receipt");
        var attachment = SupportDatabaseFixture.Unique();
        var first = await PutAsync(migrator, attachment, message, bytes);
        Assert.Equal(IngestAttachmentResponse.Created, (await first.JsonAsync()).GetProperty("outcome").GetString());
        var firstKey = Assert.Single(FinalKeys(api));

        // The re-send's shortcut found the stored object; before it records the reuse, a delta removes the file (its row and
        // map row go, its object is deleted).
        bucket.AfterOpen = async key =>
        {
            if (key != firstKey) return;
            bucket.AfterOpen = null;
            var removed = await plain.PostJsonAsync(Batches, new IngestBatchRequest("2", RemovedAttachments: [attachment]));
            Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
        };
        var resent = await PutAsync(migrator, attachment, message, bytes);

        // The database refused the stale reuse (nothing written under the removed key); the route stored the bytes in full.
        Assert.Equal(HttpStatusCode.OK, resent.StatusCode);
        var answer = await resent.JsonAsync();
        Assert.Equal(IngestAttachmentResponse.Created, answer.GetProperty("outcome").GetString());
        Assert.Null(bucket.AfterOpen);
        var freshKey = Assert.Single(FinalKeys(api));
        Assert.NotEqual(firstKey, freshKey);
        Assert.Equal(bytes, api.Bucket.Objects[freshKey].Bytes);
        Assert.Contains(freshKey, bucket.Digested);
        var row = await _database.ScalarAsync<string>(
            "SELECT object_key || '|' || sha256 FROM support.support_attachments WHERE id = @a", ("a", answer.GetProperty("attachmentId").GetGuid()));
        Assert.Equal($"{freshKey}|{Sha256Of(bytes)}", row);
        Assert.Equal(1L, await _database.ScalarAsync<long>("SELECT count(*) FROM support.support_attachments"));
        Assert.Equal(0L, await _database.ScalarAsync<long>("SELECT count(*) FROM support.support_attachments WHERE object_key = @k", ("k", firstKey)));
    }

    [Fact]
    public async Task A_second_send_waits_for_the_first_to_finish_and_is_not_refused()
    {
        var (api, bucket, migrator) = await HostsAsync(_database);
        await using var apiLease = api;
        using var migratorLease = migrator;
        var message = await MigrateAsync(migrator, "1");

        // The first send's store blocks in the bucket until released. When the second reaches the bucket, the first must
        // have recorded its file already (its whole store done, so its slot released).
        var firstInBucket = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long? recordedWhenSecondStarted = null;
        var puts = 0;
        bucket.BeforePut = async key =>
        {
            if (Interlocked.Increment(ref puts) == 1)
            {
                firstInBucket.SetResult();
                await releaseFirst.Task;
                return;
            }
            recordedWhenSecondStarted = await _database.ScalarAsync<long>("SELECT count(*) FROM support.support_attachments");
        };

        var first = PutAsync(migrator, SupportDatabaseFixture.Unique(), message, Encoding.UTF8.GetBytes("first file"));
        await firstInBucket.Task.WaitAsync(Patience);
        var second = PutAsync(migrator, SupportDatabaseFixture.Unique(), message, Encoding.UTF8.GetBytes("second file"));

        // Held behind the first: it neither answers nor reaches the bucket.
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        Assert.False(second.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref puts));

        releaseFirst.SetResult();
        Assert.Equal(HttpStatusCode.OK, (await first.WaitAsync(Patience)).StatusCode);
        var secondAnswer = await second.WaitAsync(Patience);
        Assert.Equal(HttpStatusCode.OK, secondAnswer.StatusCode);
        Assert.Equal(IngestAttachmentResponse.Created, (await secondAnswer.JsonAsync()).GetProperty("outcome").GetString());
        Assert.Equal(2, Volatile.Read(ref puts));
        Assert.Equal(1L, recordedWhenSecondStarted);
        Assert.Equal(2, FinalKeys(api).Length);
    }

    /// <summary>The in-memory bucket with hooks the route runs into: after an open, before a put; and the keys read back.</summary>
    private sealed class HookedObjectStore(InMemoryObjectStore inner) : ISupportObjectStore
    {
        public Func<string, Task>? AfterOpen { get; set; }

        public Func<string, Task>? BeforePut { get; set; }

        public ConcurrentQueue<string> Digested { get; } = new();

        public bool IsConfigured => inner.IsConfigured;

        public PostPolicy CreatePostPolicy(string key, string contentType, long maxBytes, TimeSpan ttl) => inner.CreatePostPolicy(key, contentType, maxBytes, ttl);

        public Task<(string Url, DateTimeOffset ExpiresAt)> PresignDownloadAsync(string key, string fileName, string contentType, TimeSpan ttl) =>
            inner.PresignDownloadAsync(key, fileName, contentType, ttl);

        public Task<bool> CopyAsync(string sourceKey, string destinationKey, CancellationToken cancellationToken) =>
            inner.CopyAsync(sourceKey, destinationKey, cancellationToken);

        public Task<ObjectDigest?> DigestAsync(string key, CancellationToken cancellationToken)
        {
            Digested.Enqueue(key);
            return inner.DigestAsync(key, cancellationToken);
        }

        public async Task PutAsync(string key, Stream content, string contentType, CancellationToken cancellationToken)
        {
            if (BeforePut is { } hook) await hook(key);
            await inner.PutAsync(key, content, contentType, cancellationToken);
        }

        public async Task<ObjectRead?> OpenAsync(string key, CancellationToken cancellationToken)
        {
            var read = await inner.OpenAsync(key, cancellationToken);
            if (AfterOpen is { } hook) await hook(key);
            return read;
        }

        public Task DeleteAsync(string key, CancellationToken cancellationToken) => inner.DeleteAsync(key, cancellationToken);

        public Task<IReadOnlyList<StoredObject>> ListOlderThanAsync(string prefix, DateTimeOffset olderThan, int limit, CancellationToken cancellationToken) =>
            inner.ListOlderThanAsync(prefix, olderThan, limit, cancellationToken);
    }
}
