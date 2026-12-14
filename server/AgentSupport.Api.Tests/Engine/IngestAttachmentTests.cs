using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using AgentSupport.Client;
using AgentSupport.Client.Wire;
using AgentSupport.Core.Tests.Database;
using AgentSupport.Api.Tests.Support;
using Xunit;

namespace AgentSupport.Api.Tests;

/// <summary>
/// The migrator's <c>PUT ingest/attachments/{legacyAttachmentId}</c> over the bucket fake: a file
/// whose bytes hash as sent is stored once under its ticket's key and shows on its message after activation; a re-send
/// writes nothing, a lost object is stored again; a mismatch stops that file alone with nothing stored and no reference
/// switched; a file on an erased message is refused; bad headers are the caller's 400; only the migrator may send one.
/// Each test owns a fresh database: the service gate reaches the integrated tenant only, and ingest needs it provisioning.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class IngestAttachmentTests : IAsyncLifetime
{
    private const string Batches = "/api/internal/helpdesk/tenants/main/ingest/batches";
    private static readonly DateTimeOffset T0 = new(2026, 2, 3, 10, 0, 0, TimeSpan.Zero);

    private readonly SupportDatabaseFixture _database = new();

    public async ValueTask InitializeAsync() => await _database.InitializeAsync();

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    private static async Task<SupportApiFactory> ProvisioningApiAsync(SupportDatabaseFixture database)
    {
        var api = new SupportApiFactory(database);
        await api.ReadyAsync();
        return api;
    }

    private static HttpClient Migrator(SupportApiFactory api) => api.Service(SupportServiceCallers.Importer, SupportApiFactory.MigratorSecret);

    private static string AttachmentPath(long legacyAttachmentId) => $"/api/internal/helpdesk/tenants/main/ingest/attachments/{legacyAttachmentId}";

    private static string Sha256Of(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>One ticket with one message by <paramref name="authorSub"/>, sent as a batch.</summary>
    private static async Task<(long Ticket, long Message)> MigrateAsync(HttpClient migrator, string checkpoint, string authorSub,
        string content = "My receipt is attached.")
    {
        long ticket = SupportDatabaseFixture.Unique(), message = SupportDatabaseFixture.Unique();
        var batch = new IngestBatchRequest(checkpoint,
            Tickets: [new LegacyTicket(ticket, null, authorSub, null, "open", "normal", "Charged twice", "web", "web", false, T0, T0)],
            Messages: [new LegacyMessage(message, ticket, "requester", "public", false, false, content, "web", T0, authorSub)]);
        var response = await migrator.PostJsonAsync(Batches, batch);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (ticket, message);
    }

    private static Task<HttpResponseMessage> PutAsync(HttpClient client, long legacyAttachmentId, long messageLegacyId, byte[] bytes,
        string? sha = null, string fileName = "receipt.pdf", string? uploaderSub = null, bool withMessageId = true)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        content.Headers.Add(HttpSupportServiceClient.Sha256Header, sha ?? Sha256Of(bytes));
        content.Headers.Add(HttpSupportServiceClient.FileNameHeader, Uri.EscapeDataString(fileName));
        if (withMessageId) content.Headers.Add(HttpSupportServiceClient.LegacyMessageIdHeader, messageLegacyId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (uploaderSub is not null) content.Headers.Add(HttpSupportServiceClient.UploaderSubHeader, uploaderSub);
        return client.PutAsync(AttachmentPath(legacyAttachmentId), content);
    }

    private static string[] FinalKeys(SupportApiFactory api) => api.Bucket.Objects.Keys.Where(k => k.StartsWith("t/", StringComparison.Ordinal)).ToArray();

    [Fact]
    public async Task A_file_whose_bytes_hash_as_sent_is_stored_once_shows_on_its_message_and_a_resend_writes_nothing()
    {
        await using var api = await ProvisioningApiAsync(_database);
        using var migrator = Migrator(api);
        var sub = $"{SupportDatabaseFixture.Unique()}";
        var (ticket, message) = await MigrateAsync(migrator, "1", sub);
        var bytes = Encoding.UTF8.GetBytes("%PDF-1.4 the receipt");
        var attachment = SupportDatabaseFixture.Unique();

        var first = await PutAsync(migrator, attachment, message, bytes);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var stored = await first.JsonAsync();
        Assert.Equal(IngestAttachmentResponse.Created, stored.GetProperty("outcome").GetString());
        Assert.Equal(bytes.Length, stored.GetProperty("sizeBytes").GetInt64());
        var key = Assert.Single(FinalKeys(api));
        Assert.Equal(bytes, api.Bucket.Objects[key].Bytes);
        Assert.Equal(key, await _database.ScalarAsync<string>(
            "SELECT object_key FROM support.support_attachments WHERE id = @a", ("a", stored.GetProperty("attachmentId").GetGuid())));

        // Sent again: nothing written.
        var again = await PutAsync(migrator, attachment, message, bytes);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(IngestAttachmentResponse.Unchanged, (await again.JsonAsync()).GetProperty("outcome").GetString());
        Assert.Equal(new[] { key }, FinalKeys(api));

        // Its object lost (an ambiguous commit leaves this too): sent again, stored again under a fresh key, the reference
        // switched to it.
        api.Bucket.Objects.TryRemove(key, out _);
        var healed = await PutAsync(migrator, attachment, message, bytes);
        Assert.Equal(HttpStatusCode.OK, healed.StatusCode);
        Assert.Equal(IngestAttachmentResponse.Replaced, (await healed.JsonAsync()).GetProperty("outcome").GetString());
        var newKey = Assert.Single(FinalKeys(api));
        Assert.Equal(newKey, await _database.ScalarAsync<string>(
            "SELECT object_key FROM support.support_attachments WHERE id = @a", ("a", stored.GetProperty("attachmentId").GetGuid())));

        // After cutover the requester finds it on their old message.
        Assert.Equal(HttpStatusCode.OK, (await migrator.PostJsonAsync("/api/internal/helpdesk/tenants/main/activate", new { sourceStore = "support", finalDeltaChanges = 0 })).StatusCode);
        using var requester = api.As(sub);
        var page = await (await requester.GetAsync($"/api/helpdesk/tenants/main/me/tickets/{ticket}/messages")).JsonAsync();
        var file = Assert.Single(page.GetProperty("messages")[0].GetProperty("attachments").EnumerateArray());
        Assert.Equal("receipt.pdf", file.GetProperty("fileName").GetString());
    }

    [Fact]
    public async Task A_file_that_does_not_hash_as_sent_stops_alone_and_switches_nothing()
    {
        await using var api = await ProvisioningApiAsync(_database);
        using var migrator = Migrator(api);
        var (_, message) = await MigrateAsync(migrator, "1", $"{SupportDatabaseFixture.Unique()}");
        var good = Encoding.UTF8.GetBytes("the good file");
        var stored = SupportDatabaseFixture.Unique();
        var storedId = (await (await PutAsync(migrator, stored, message, good)).JsonAsync()).GetProperty("attachmentId").GetGuid();
        var storedKey = Assert.Single(FinalKeys(api));

        // A new file whose bytes don't match: refused, nothing stored.
        var mismatch = await PutAsync(migrator, SupportDatabaseFixture.Unique(), message, Encoding.UTF8.GetBytes("torn in transit"), sha: Sha256Of(good));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, mismatch.StatusCode);
        Assert.Equal(IngestRefusals.Sha256Mismatch, await mismatch.CodeAsync());
        // A re-send of the stored file whose bytes don't match: the stored reference and object stay as they were.
        var torn = await PutAsync(migrator, stored, message, Encoding.UTF8.GetBytes("torn"), sha: new string('0', 64));
        Assert.Equal(IngestRefusals.Sha256Mismatch, await torn.CodeAsync());
        Assert.Equal(new[] { storedKey }, FinalKeys(api));
        Assert.Equal(storedKey, await _database.ScalarAsync<string>("SELECT object_key FROM support.support_attachments WHERE id = @a", ("a", storedId)));
        Assert.Equal(1L, await _database.ScalarAsync<long>("SELECT count(*) FROM support.support_attachments"));

        // The next file goes through: the mismatch stopped only its own.
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(migrator, SupportDatabaseFixture.Unique(), message, Encoding.UTF8.GetBytes("next"))).StatusCode);
        Assert.Equal(2, FinalKeys(api).Length);
    }

    [Fact]
    public async Task A_file_on_an_erased_message_is_refused_bad_headers_are_400_and_only_the_migrator_may_send()
    {
        await using var api = await ProvisioningApiAsync(_database);
        using var migrator = Migrator(api);
        var bytes = Encoding.UTF8.GetBytes("a file");

        // The platform's deleted-account shape: the message arrives redacted, so its file isn't kept.
        var (_, erased) = await MigrateAsync(migrator, "1", LegacySubjects.DeletedAccount, LegacySubjects.RedactedContent);
        var onErased = await PutAsync(migrator, SupportDatabaseFixture.Unique(), erased, bytes);
        Assert.Equal(HttpStatusCode.Conflict, onErased.StatusCode);
        Assert.Equal(IngestRefusals.AttachmentErased, await onErased.CodeAsync());
        Assert.Empty(FinalKeys(api));

        var (_, message) = await MigrateAsync(migrator, "2", $"{SupportDatabaseFixture.Unique()}");
        var unknown = await PutAsync(migrator, SupportDatabaseFixture.Unique(), SupportDatabaseFixture.Unique(), bytes);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);
        Assert.Equal("legacy_message_unknown", await unknown.CodeAsync());

        foreach (var (name, send) in new (string, Func<Task<HttpResponseMessage>>)[]
                 {
                     ("a SHA-256 that isn't one", () => PutAsync(migrator, SupportDatabaseFixture.Unique(), message, bytes, sha: "abc")),
                     ("no message id", () => PutAsync(migrator, SupportDatabaseFixture.Unique(), message, bytes, withMessageId: false)),
                     ("a blank file name", () => PutAsync(migrator, SupportDatabaseFixture.Unique(), message, bytes, fileName: " ")),
                     ("an erased subject as uploader", () => PutAsync(migrator, SupportDatabaseFixture.Unique(), message, bytes, uploaderSub: "erased:x")),
                     ("a zero legacy id", () => PutAsync(migrator, 0, message, bytes)),
                 })
        {
            var response = await send();
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{name}: {response.StatusCode}");
            Assert.Equal("bad_request", await response.CodeAsync());
        }
        Assert.Empty(FinalKeys(api));

        foreach (var client in new[] { api.Service(SupportServiceCallers.Bot, SupportApiFactory.BotSecret), api.Service(SupportServiceCallers.Platform, SupportApiFactory.PlatformSecret) })
        {
            using (client)
            {
                var response = await PutAsync(client, SupportDatabaseFixture.Unique(), message, bytes);
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            }
        }

        // Ingest is over once the tenant is active.
        Assert.Equal(HttpStatusCode.OK, (await migrator.PostJsonAsync("/api/internal/helpdesk/tenants/main/activate", new { sourceStore = "support", finalDeltaChanges = 0 })).StatusCode);
        var late = await PutAsync(migrator, SupportDatabaseFixture.Unique(), message, bytes);
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        Assert.Equal("tenant_active", await late.CodeAsync());
        Assert.Empty(FinalKeys(api));
    }

    [Fact]
    public async Task A_file_an_ambiguous_commit_left_without_its_object_heals_as_replaced_on_retry()
    {
        await using var api = await ProvisioningApiAsync(_database);
        using var migrator = Migrator(api);
        var (_, message) = await MigrateAsync(migrator, "1", $"{SupportDatabaseFixture.Unique()}");
        var bytes = Encoding.UTF8.GetBytes("committed, but the answer was lost");
        var attachment = SupportDatabaseFixture.Unique();
        var id = (await (await PutAsync(migrator, attachment, message, bytes)).JsonAsync()).GetProperty("attachmentId").GetGuid();

        // What an ambiguous commit leaves: the row switched to the new key, the route's failure path deleted that object.
        api.Bucket.Objects.TryRemove(Assert.Single(FinalKeys(api)), out _);

        var retry = await PutAsync(migrator, attachment, message, bytes);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(IngestAttachmentResponse.Replaced, (await retry.JsonAsync()).GetProperty("outcome").GetString());
        var key = Assert.Single(FinalKeys(api));
        Assert.Equal(key, await _database.ScalarAsync<string>("SELECT object_key FROM support.support_attachments WHERE id = @a", ("a", id)));
        Assert.Equal(bytes, api.Bucket.Objects[key].Bytes);
    }

    [Fact]
    public async Task A_resend_of_a_stored_file_is_still_judged_and_its_uploader_must_be_the_author()
    {
        await using var api = await ProvisioningApiAsync(_database);
        using var migrator = Migrator(api);
        var sub = $"{SupportDatabaseFixture.Unique()}";
        var (ticket, message) = await MigrateAsync(migrator, "1", sub);
        var bytes = Encoding.UTF8.GetBytes("a stored file");
        var attachment = SupportDatabaseFixture.Unique();
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(migrator, attachment, message, bytes, uploaderSub: sub)).StatusCode);

        var other = await PutAsync(migrator, SupportDatabaseFixture.Unique(), message, bytes, uploaderSub: $"{SupportDatabaseFixture.Unique()}");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, other.StatusCode);
        Assert.Equal(IngestRefusals.UploaderMismatch, await other.CodeAsync());

        // The account is deleted in the platform (no hold): the delta redacts the message. The same bytes again write no object,
        // but the database still judges them: the file isn't kept on a redacted message.
        var delta = new IngestBatchRequest("2",
            Tickets: [new LegacyTicket(ticket, null, LegacySubjects.DeletedAccount, null, "open", "normal", "Charged twice", "web", "web", false, T0, T0)],
            Messages: [new LegacyMessage(message, ticket, "requester", "public", false, false, LegacySubjects.RedactedContent, "web", T0, LegacySubjects.DeletedAccount)]);
        Assert.Equal(HttpStatusCode.OK, (await migrator.PostJsonAsync(Batches, delta)).StatusCode);
        var judged = await PutAsync(migrator, attachment, message, bytes);
        Assert.Equal(HttpStatusCode.Conflict, judged.StatusCode);
        Assert.Equal(IngestRefusals.AttachmentErased, await judged.CodeAsync());
    }

    [Fact]
    public async Task A_delta_naming_a_file_the_source_deleted_removes_its_row_and_its_object()
    {
        await using var api = await ProvisioningApiAsync(_database);
        using var migrator = Migrator(api);
        var (_, message) = await MigrateAsync(migrator, "1", $"{SupportDatabaseFixture.Unique()}");
        var attachment = SupportDatabaseFixture.Unique();
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(migrator, attachment, message, Encoding.UTF8.GetBytes("to be removed"))).StatusCode);
        Assert.Single(FinalKeys(api));

        var response = await migrator.PostJsonAsync(Batches, new IngestBatchRequest("2", RemovedAttachments: [attachment]));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var answer = await response.JsonAsync();
        Assert.Equal(1, answer.GetProperty("changed").GetProperty(IngestKinds.Attachments).GetInt32());
        Assert.Equal(0, answer.GetProperty("skipped").GetProperty(IngestKinds.Attachments).GetInt32());
        Assert.Empty(FinalKeys(api));
        Assert.Equal(0L, await _database.ScalarAsync<long>("SELECT count(*) FROM support.support_attachments"));
    }
}
