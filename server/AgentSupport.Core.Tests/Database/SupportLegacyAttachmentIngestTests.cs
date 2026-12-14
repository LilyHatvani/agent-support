using System.Text.Json;
using AgentSupport.Client;
using AgentSupport.Client.Wire;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Projection;
using Xunit;

namespace AgentSupport.Core.Tests.Database;

/// <summary>
/// The migrator's legacy files against a real PostgreSQL, through the stores the service calls (SupportUploadStore
/// .LegacyAttachmentTargetAsync / .IngestLegacyAttachmentAsync over fn_support_ingest_attachment; 
///): a file is recorded once under its legacy id on its migrated message, a re-send replaces
/// it and hands back the old object, a file never moves to another message, and erasure wins: no file on a redacted
/// message or ticket, none for a person erased or with an erasure pending unless a legal hold keeps it.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class SupportLegacyAttachmentIngestTests(SupportDatabaseFixture db) : IClassFixture<SupportDatabaseFixture>
{
    private static readonly DateTimeOffset T0 = new(2026, 4, 1, 9, 0, 0, TimeSpan.Zero);

    private SupportUploadStore Uploads => new(db.Runtime);

    private SupportTransportStore Transport => new(db.Runtime);

    private Task IngestAsync(Guid tenant, long checkpoint, IngestBatchRequest batch) =>
        Transport.IngestBatchAsync(
            tenant, checkpoint, JsonSerializer.Serialize(batch with { Deliveries = null }, SupportJson.Options), [],
            source => Audience.RelayPayload(source.Ticket, source.Message, source.Attachments, source.Names) is { } relay
                ? JsonSerializer.Serialize(relay)
                : null);

    private static string Sha(char c) => new(c, 64);

    private static string Key(Guid tenant, Guid ticket) => $"t/{tenant:D}/k/{ticket:D}/{Guid.NewGuid():N}";

    private static LegacyTicket Ticket(long legacyId, string requesterSub, DateTimeOffset? holdUntil = null) =>
        new(legacyId, null, requesterSub, null, "open", "normal", "My invoice", "web", "web", false, T0, T0,
            LegalHoldUntil: holdUntil, LegalHoldReason: holdUntil is null ? null : "Statutory retention (billing)");

    private static LegacyMessage Message(long legacyId, long ticket, string authorSub, string content = "Here it is.") =>
        new(legacyId, ticket, "requester", "public", false, false, content, "web", T0, authorSub);

    /// <summary>A provisioning tenant with one ticket and one message by <paramref name="authorSub"/>.</summary>
    private async Task<(Guid Tenant, string Issuer, long Ticket, long Message)> ArrangeAsync(
        string? authorSub = null, DateTimeOffset? holdUntil = null, string content = "Here it is.")
    {
        var (tenant, _, issuer) = await db.NewTenantAsync(state: "provisioning");
        long ticket = SupportDatabaseFixture.Unique(), message = SupportDatabaseFixture.Unique();
        var sub = authorSub ?? $"{SupportDatabaseFixture.Unique()}";
        await IngestAsync(tenant, 1, new IngestBatchRequest("1",
            Tickets: [Ticket(ticket, sub, holdUntil)], Messages: [Message(message, ticket, sub, content)]));
        return (tenant, issuer, ticket, message);
    }

    private async Task<LegacyAttachmentRecorded> RecordAsync(Guid tenant, long attachment, long message, string sha, string? uploaderSub = null)
    {
        var target = await Uploads.LegacyAttachmentTargetAsync(tenant, message, attachment);
        Assert.NotNull(target);
        return await Uploads.IngestLegacyAttachmentAsync(tenant,
            new LegacyAttachmentWrite(attachment, message, uploaderSub, Key(tenant, target.TicketId), "invoice.pdf", "application/pdf", 2048, sha));
    }

    [Fact]
    public async Task A_verified_file_is_recorded_once_on_its_message_and_a_resend_replaces_it()
    {
        var sub = $"{SupportDatabaseFixture.Unique()}";
        var (tenant, issuer, _, message) = await ArrangeAsync(sub);
        var attachment = SupportDatabaseFixture.Unique();

        var target = await Uploads.LegacyAttachmentTargetAsync(tenant, message, attachment);
        Assert.Null(target!.AttachmentId);
        var first = await RecordAsync(tenant, attachment, message, Sha('a'));

        Assert.True(first.Created);
        Assert.Null(first.ReplacedObjectKey);
        var row = await db.ScalarAsync<string>(
            "SELECT a.source || '|' || a.sha256 || '|' || a.size_bytes || '|' || (a.uploader_identity_id = i.id)::text FROM support.support_attachments a " +
            "JOIN support.support_identities i ON i.issuer = @iss AND i.subject = @s WHERE a.id = @a",
            ("iss", issuer), ("s", sub), ("a", first.AttachmentId));
        Assert.Equal($"legacy|{Sha('a')}|2048|true", row);
        Assert.Equal(1L, (await Transport.LegacyCheckpointAsync(tenant)).Counts["attachment"]);

        // The store now names it, on the same message.
        var known = await Uploads.LegacyAttachmentTargetAsync(tenant, message, attachment);
        Assert.Equal(first.AttachmentId, known!.AttachmentId);
        Assert.Equal(known.MessageId, known.AttachmentMessageId);
        Assert.Equal(Sha('a'), known.Sha256);
        var firstKey = known.ObjectKey;

        // Sent again (its object was lost, or the platform's bytes changed): the same row, the new object, the old key handed back.
        var again = await RecordAsync(tenant, attachment, message, Sha('b'));
        Assert.False(again.Created);
        Assert.Equal(first.AttachmentId, again.AttachmentId);
        Assert.Equal(firstKey, again.ReplacedObjectKey);
        Assert.Equal(Sha('b'), await db.ScalarAsync<string>("SELECT sha256 FROM support.support_attachments WHERE id = @a", ("a", first.AttachmentId)));
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM support.support_attachments WHERE tenant_id = @t", ("t", tenant)));
    }

    [Fact]
    public async Task A_file_on_a_message_no_batch_sent_or_moved_to_another_message_is_refused()
    {
        var (tenant, _, ticket, message) = await ArrangeAsync();
        Assert.Null(await Uploads.LegacyAttachmentTargetAsync(tenant, SupportDatabaseFixture.Unique(), SupportDatabaseFixture.Unique()));

        var unknown = await Assert.ThrowsAsync<SupportRefusalException>(() => Uploads.IngestLegacyAttachmentAsync(tenant,
            new LegacyAttachmentWrite(SupportDatabaseFixture.Unique(), SupportDatabaseFixture.Unique(), null,
                $"t/{tenant:D}/k/{Guid.NewGuid():D}/{Guid.NewGuid():N}", "x.pdf", "application/pdf", 10, Sha('a'))));
        Assert.Equal(422, unknown.Status);
        Assert.Equal("legacy_message_unknown", unknown.DatabaseCode);

        var attachment = SupportDatabaseFixture.Unique();
        await RecordAsync(tenant, attachment, message, Sha('a'));
        var other = SupportDatabaseFixture.Unique();
        await IngestAsync(tenant, 2, new IngestBatchRequest("2", Messages: [Message(other, ticket, $"{SupportDatabaseFixture.Unique()}") with { CreatedAt = T0.AddHours(1) }]));
        var moved = await Assert.ThrowsAsync<SupportRefusalException>(() => RecordAsync(tenant, attachment, other, Sha('a')));
        Assert.Equal(409, moved.Status);
        Assert.Equal("legacy_attachment_immutable", moved.DatabaseCode);
    }

    [Fact]
    public async Task No_file_goes_on_a_redacted_message_or_for_a_person_whose_erasure_is_pending_unless_a_hold_keeps_it()
    {
        // The platform's deleted-account shape: user 0, the placeholder text, no hold. The message arrives redacted.
        var (redactedTenant, _, _, redacted) = await ArrangeAsync(LegacySubjects.DeletedAccount, content: LegacySubjects.RedactedContent);
        var onRedacted = await Assert.ThrowsAsync<SupportRefusalException>(() => RecordAsync(redactedTenant, SupportDatabaseFixture.Unique(), redacted, Sha('a')));
        Assert.Equal(409, onRedacted.Status);
        Assert.Equal(IngestRefusals.AttachmentErased, onRedacted.DatabaseCode);

        // The author's erasure is requested (pending) and nothing holds the ticket: the file would only be deleted again.
        var sub = $"{SupportDatabaseFixture.Unique()}";
        var (pendingTenant, _, _, pending) = await ArrangeAsync(sub);
        await db.RuntimeRowAsync("SELECT * FROM support.fn_support_request_erasure(@t, @s, 'platform')", ("t", pendingTenant), ("s", sub));
        var whilePending = await Assert.ThrowsAsync<SupportRefusalException>(() => RecordAsync(pendingTenant, SupportDatabaseFixture.Unique(), pending, Sha('a')));
        Assert.Equal(IngestRefusals.AttachmentErased, whilePending.DatabaseCode);

        // The same under a live legal hold: the hold keeps the person's files, so the file is recorded.
        var heldSub = $"{SupportDatabaseFixture.Unique()}";
        var (heldTenant, _, _, held) = await ArrangeAsync(heldSub, holdUntil: new DateTimeOffset(DateTime.UtcNow.Year + 3, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await db.RuntimeRowAsync("SELECT * FROM support.fn_support_request_erasure(@t, @s, 'platform')", ("t", heldTenant), ("s", heldSub));
        Assert.True((await RecordAsync(heldTenant, SupportDatabaseFixture.Unique(), held, Sha('a'))).Created);

    }

    [Fact]
    public async Task A_files_uploader_is_its_messages_author_and_no_one_else()
    {
        var (tenant, issuer, _, message) = await ArrangeAsync();
        var author = await db.ScalarAsync<Guid?>("SELECT author_identity_id FROM support.support_messages WHERE id = (SELECT support_id FROM support.support_legacy_map WHERE tenant_id = @t AND legacy_kind = 'message' AND legacy_id = @m)",
            ("t", tenant), ("m", message));

        // Someone else, someone Support has never seen, and the deleted account while the author is alive: all refused.
        var stranger = $"{SupportDatabaseFixture.Unique()}";
        foreach (var named in new[] { stranger, LegacySubjects.DeletedAccount })
        {
            var mismatch = await Assert.ThrowsAsync<SupportRefusalException>(() =>
                RecordAsync(tenant, SupportDatabaseFixture.Unique(), message, Sha('a'), uploaderSub: named));
            Assert.Equal(422, mismatch.Status);
            Assert.Equal(IngestRefusals.UploaderMismatch, mismatch.DatabaseCode);
        }
        // No identity is ever made from the header.
        Assert.Null(await db.ScalarAsync<Guid?>("SELECT id FROM support.support_identities WHERE issuer = @i AND subject = @s", ("i", issuer), ("s", stranger)));

        // Left out, or naming the author: the author.
        var file = await RecordAsync(tenant, SupportDatabaseFixture.Unique(), message, Sha('a'));
        Assert.Equal(author, await db.ScalarAsync<Guid?>("SELECT uploader_identity_id FROM support.support_attachments WHERE id = @a", ("a", file.AttachmentId)));

        // Under a hold, with the author's erasure pending, the platform files the author's uploads under user 0: that still names the
        // author Support keeps on the message, and the file stays theirs (their erasure deletes it when the hold ends).
        var heldSub = $"{SupportDatabaseFixture.Unique()}";
        var (heldTenant, _, _, held) = await ArrangeAsync(heldSub, holdUntil: new DateTimeOffset(DateTime.UtcNow.Year + 3, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await db.RuntimeRowAsync("SELECT * FROM support.fn_support_request_erasure(@t, @s, 'platform')", ("t", heldTenant), ("s", heldSub));
        var heldFile = await RecordAsync(heldTenant, SupportDatabaseFixture.Unique(), held, Sha('c'), uploaderSub: LegacySubjects.DeletedAccount);
        Assert.Equal(heldSub, await db.ScalarAsync<string>(
            "SELECT i.subject FROM support.support_attachments a JOIN support.support_identities i ON i.id = a.uploader_identity_id WHERE a.id = @a",
            ("a", heldFile.AttachmentId)));
    }

    [Fact]
    public async Task A_file_follows_its_message_to_the_deleted_account_and_goes_with_its_erasure_when_the_hold_ends()
    {
        var sub = $"{SupportDatabaseFixture.Unique()}";
        var until = new DateTimeOffset(DateTime.UtcNow.Year + 3, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var (tenant, _, ticket, message) = await ArrangeAsync(sub, holdUntil: until);
        var file = await RecordAsync(tenant, SupportDatabaseFixture.Unique(), message, Sha('a'));

        // The account is deleted in the platform while the ticket is held: the delta hands the ticket and the message to user 0.
        await IngestAsync(tenant, 2, new IngestBatchRequest("2",
            Tickets: [Ticket(ticket, LegacySubjects.DeletedAccount, until)],
            Messages: [Message(message, ticket, LegacySubjects.DeletedAccount)]));
        var sentinel = await db.ScalarAsync<Guid?>("SELECT requester_identity_id FROM support.support_tickets WHERE tenant_id = @t AND number = @n", ("t", tenant), ("n", ticket));
        Assert.Equal(sentinel, await db.ScalarAsync<Guid?>("SELECT uploader_identity_id FROM support.support_attachments WHERE id = @a", ("a", file.AttachmentId)));

        // Another of their files, sent after the delta and filed (as the platform does) under user 0: the sentinel's too.
        var again = await RecordAsync(tenant, SupportDatabaseFixture.Unique(), message, Sha('b'), uploaderSub: LegacySubjects.DeletedAccount);
        Assert.Equal(sentinel, await db.ScalarAsync<Guid?>("SELECT uploader_identity_id FROM support.support_attachments WHERE id = @a", ("a", again.AttachmentId)));

        // The hold ends; the sentinel's erasure job (the batch opened it for the held ticket) deletes both files.
        var job = (await db.ScalarAsync<Guid?>(
            "SELECT id FROM support.support_jobs WHERE tenant_id = @t AND subject_identity_id = @s AND state = 'pending'", ("t", tenant), ("s", sentinel)))!.Value;
        await db.ExecuteAsync("UPDATE support.support_tickets SET legal_hold_until = NOW() - INTERVAL '1 day' WHERE tenant_id = @t AND number = @n",
            ("t", tenant), ("n", ticket));
        var run = await db.RuntimeRowAsync("SELECT * FROM support.fn_support_run_erasure(@t, @j)", ("t", tenant), ("j", job));
        Assert.Equal(2, ((string[])run!["pending_object_keys"]!).Length);
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM support.support_attachments WHERE tenant_id = @t", ("t", tenant)));
    }

    [Fact]
    public async Task A_replaced_file_keeps_an_uploader_whose_erasure_is_pending()
    {
        var sub = $"{SupportDatabaseFixture.Unique()}";
        var (tenant, issuer, _, message) = await ArrangeAsync(sub, holdUntil: new DateTimeOffset(DateTime.UtcNow.Year + 3, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var attachment = SupportDatabaseFixture.Unique();
        await RecordAsync(tenant, attachment, message, Sha('a'));
        await db.RuntimeRowAsync("SELECT * FROM support.fn_support_request_erasure(@t, @s, 'platform')", ("t", tenant), ("s", sub));

        var replaced = await RecordAsync(tenant, attachment, message, Sha('b'), uploaderSub: LegacySubjects.DeletedAccount);

        Assert.NotNull(replaced.ReplacedObjectKey);
        Assert.Equal(await db.ScalarAsync<Guid?>("SELECT id FROM support.support_identities WHERE issuer = @i AND subject = @s", ("i", issuer), ("s", sub)),
            await db.ScalarAsync<Guid?>("SELECT uploader_identity_id FROM support.support_attachments WHERE id = @a", ("a", replaced.AttachmentId)));
    }

    [Fact]
    public async Task A_delta_removes_the_files_the_source_no_longer_has_but_not_a_held_one()
    {
        var (tenant, _, _, message) = await ArrangeAsync();
        var gone = SupportDatabaseFixture.Unique();
        var goneFile = await RecordAsync(tenant, gone, message, Sha('a'));
        var goneKey = await db.ScalarAsync<string>("SELECT object_key FROM support.support_attachments WHERE id = @a", ("a", goneFile.AttachmentId));
        Assert.NotNull(goneKey);
        var heldSub = $"{SupportDatabaseFixture.Unique()}";
        var (heldTenant, _, _, heldMessage) = await ArrangeAsync(heldSub, holdUntil: new DateTimeOffset(DateTime.UtcNow.Year + 3, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var kept = SupportDatabaseFixture.Unique();
        await RecordAsync(heldTenant, kept, heldMessage, Sha('a'));

        var removed = await Transport.IngestBatchAsync(tenant, 2,
            JsonSerializer.Serialize(new IngestBatchRequest("2", RemovedAttachments: [gone, SupportDatabaseFixture.Unique()]), SupportJson.Options), [], _ => null);

        Assert.Equal(1, removed.Changed[IngestKinds.Attachments]);
        Assert.Equal(new[] { goneKey }, removed.RemovedObjectKeys);
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM support.support_attachments WHERE tenant_id = @t", ("t", tenant)));
        Assert.Equal(0L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_legacy_map WHERE tenant_id = @t AND legacy_kind = 'attachment'", ("t", tenant)));
        // Again: nothing left to remove.
        var again = await Transport.IngestBatchAsync(tenant, 2,
            JsonSerializer.Serialize(new IngestBatchRequest("2", RemovedAttachments: [gone]), SupportJson.Options), [], _ => null);
        Assert.Equal(0, again.Changed[IngestKinds.Attachments]);
        Assert.Empty(again.RemovedObjectKeys);

        // Under a live hold the file stays, counted as skipped.
        var held = await Transport.IngestBatchAsync(heldTenant, 2,
            JsonSerializer.Serialize(new IngestBatchRequest("2", RemovedAttachments: [kept]), SupportJson.Options), [], _ => null);
        Assert.Equal(1, held.Skipped[IngestKinds.Attachments]);
        Assert.Empty(held.RemovedObjectKeys);
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM support.support_attachments WHERE tenant_id = @t", ("t", heldTenant)));
    }

    [Fact]
    public async Task A_reuse_of_a_stored_key_writes_nothing_once_a_removal_or_a_replace_has_moved_on()
    {
        var (tenant, _, _, message) = await ArrangeAsync();
        var attachment = SupportDatabaseFixture.Unique();
        await RecordAsync(tenant, attachment, message, Sha('a'));
        // What the route read before its shortcut.
        var read = (await Uploads.LegacyAttachmentTargetAsync(tenant, message, attachment))!;
        LegacyAttachmentWrite Reuse(string key) =>
            new(attachment, message, null, key, "invoice.pdf", "application/pdf", 2048, Sha('a'), Reuse: true);

        // A replace committed since: the row names another key now.
        var replaced = await RecordAsync(tenant, attachment, message, Sha('a'));
        var stale = await Assert.ThrowsAsync<SupportRefusalException>(() => Uploads.IngestLegacyAttachmentAsync(tenant, Reuse(read.ObjectKey!)));
        Assert.Equal(409, stale.Status);
        Assert.Equal("legacy_attachment_retry", stale.DatabaseCode);
        Assert.NotEqual(read.ObjectKey, await db.ScalarAsync<string>("SELECT object_key FROM support.support_attachments WHERE id = @a", ("a", replaced.AttachmentId)));

        // A removal committed since: the row and its map row are gone; the reuse inserts nothing naming the key.
        var current = (await Uploads.LegacyAttachmentTargetAsync(tenant, message, attachment))!.ObjectKey!;
        await Transport.IngestBatchAsync(tenant, 2,
            JsonSerializer.Serialize(new IngestBatchRequest("2", RemovedAttachments: [attachment]), SupportJson.Options), [], _ => null);
        var removed = await Assert.ThrowsAsync<SupportRefusalException>(() => Uploads.IngestLegacyAttachmentAsync(tenant, Reuse(current)));
        Assert.Equal("legacy_attachment_retry", removed.DatabaseCode);
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM support.support_attachments WHERE tenant_id = @t", ("t", tenant)));
    }

    [Fact]
    public async Task A_merged_author_is_the_uploader_whichever_of_their_subjects_is_sent()
    {
        var sub = $"{SupportDatabaseFixture.Unique()}";
        var (tenant, issuer, _, message) = await ArrangeAsync(sub);
        // The author's account was merged into another one (fn_support_merge_identities' shape, arranged directly: a
        // provisioning tenant takes no merge).
        var target = $"{SupportDatabaseFixture.Unique()}";
        var into = await db.ScalarAsync<Guid>("INSERT INTO support.support_identities (issuer, subject) VALUES (@i, @s) RETURNING id", ("i", issuer), ("s", target));
        await db.ExecuteAsync("UPDATE support.support_identities SET merged_into = @into, merged_at = NOW() WHERE issuer = @i AND subject = @s",
            ("into", into), ("i", issuer), ("s", sub));

        foreach (var named in new[] { sub, target })
            Assert.True((await RecordAsync(tenant, SupportDatabaseFixture.Unique(), message, Sha('a'), uploaderSub: named)).Created);
    }

    [Fact]
    public async Task An_erased_persons_file_is_refused_as_erased_whatever_uploader_it_names()
    {
        var sub = $"{SupportDatabaseFixture.Unique()}";
        var (tenant, _, _, message) = await ArrangeAsync(sub);
        await db.RuntimeRowAsync("SELECT * FROM support.fn_support_request_erasure(@t, @s, 'platform')", ("t", tenant), ("s", sub));

        var refused = await Assert.ThrowsAsync<SupportRefusalException>(() =>
            RecordAsync(tenant, SupportDatabaseFixture.Unique(), message, Sha('a'), uploaderSub: $"{SupportDatabaseFixture.Unique()}"));
        Assert.Equal(409, refused.Status);
        Assert.Equal(IngestRefusals.AttachmentErased, refused.DatabaseCode);
    }

    [Fact]
    public async Task A_legacy_file_may_exceed_the_live_ceiling_up_to_the_legacy_one()
    {
        var (tenant, _, _, message) = await ArrangeAsync();
        var target = await Uploads.LegacyAttachmentTargetAsync(tenant, message, SupportDatabaseFixture.Unique());

        var large = await Uploads.IngestLegacyAttachmentAsync(tenant, new LegacyAttachmentWrite(SupportDatabaseFixture.Unique(), message, null,
            Key(tenant, target!.TicketId), "capture.mp4", "video/mp4", 400L * 1024 * 1024, Sha('a')));
        Assert.True(large.Created);

        var tooLarge = await Assert.ThrowsAsync<SupportRefusalException>(() => Uploads.IngestLegacyAttachmentAsync(tenant,
            new LegacyAttachmentWrite(SupportDatabaseFixture.Unique(), message, null, Key(tenant, target.TicketId), "big.mp4", "video/mp4",
                LegacyAttachmentUpload.MaxBytes + 1, Sha('a'))));
        Assert.Equal(413, tooLarge.Status);
    }

    [Fact]
    public async Task A_file_an_erasure_deleted_is_not_brought_back()
    {
        var sub = $"{SupportDatabaseFixture.Unique()}";
        var (tenant, _, _, message) = await ArrangeAsync(sub);
        var attachment = SupportDatabaseFixture.Unique();
        await RecordAsync(tenant, attachment, message, Sha('a'));

        var job = (Guid)(await db.RuntimeRowAsync(
            "SELECT * FROM support.fn_support_request_erasure(@t, @s, 'platform')", ("t", tenant), ("s", sub)))!["job_id"]!;
        await db.RuntimeRowAsync("SELECT * FROM support.fn_support_run_erasure(@t, @j)", ("t", tenant), ("j", job));
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM support.support_attachments WHERE tenant_id = @t", ("t", tenant)));

        var resend = await Assert.ThrowsAsync<SupportRefusalException>(() => RecordAsync(tenant, attachment, message, Sha('a')));
        Assert.Equal(409, resend.Status);
        Assert.Equal(IngestRefusals.AttachmentErased, resend.DatabaseCode);
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM support.support_attachments WHERE tenant_id = @t", ("t", tenant)));
    }

    [Fact]
    public async Task An_active_tenant_takes_no_file()
    {
        var (tenant, _, _, message) = await ArrangeAsync();
        var attachment = SupportDatabaseFixture.Unique();
        var target = await Uploads.LegacyAttachmentTargetAsync(tenant, message, attachment);
        await db.RuntimeRowAsync("SELECT * FROM support.fn_support_activate_tenant(@t, 'support', 0)", ("t", tenant));

        var refused = await Assert.ThrowsAsync<SupportRefusalException>(() => Uploads.IngestLegacyAttachmentAsync(tenant,
            new LegacyAttachmentWrite(attachment, message, null, Key(tenant, target!.TicketId), "x.pdf", "application/pdf", 10, Sha('a'))));
        Assert.Equal(409, refused.Status);
        Assert.Equal("tenant_active", refused.DatabaseCode);
    }
}
