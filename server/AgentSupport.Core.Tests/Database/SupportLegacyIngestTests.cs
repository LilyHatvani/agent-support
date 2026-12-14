using System.Text.Json;
using AgentSupport.Client;
using AgentSupport.Client.Wire;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Projection;
using Npgsql;
using Xunit;

namespace AgentSupport.Core.Tests.Database;

/// <summary>
/// The migrator's legacy ingest against a real PostgreSQL, through the store the service calls (SupportTransportStore
/// .IngestBatchAsync over fn_support_ingest_batch + fn_support_ingest_deliveries): every kind
/// lands under its legacy number, a re-run answers zeros and writes nothing, a change counts once, a batch is all or
/// nothing, the checkpoint never goes back, an active tenant takes none, a pending legacy reply is enqueued once and only
/// the bound bot claims it after activation, numbering continues after the highest legacy number, a legal hold keeps
/// its ticket out of an erasure, and the platform's deleted-account sentinel is one erased identity.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class SupportLegacyIngestTests(SupportDatabaseFixture db) : IClassFixture<SupportDatabaseFixture>
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 1, 9, 0, 0, TimeSpan.Zero);

    private SupportTransportStore Store => new(db.Runtime);

    /// <summary>The route's call, with the relay projection the route passes (Audience.RelayPayload, as SupportFanOut).</summary>
    private Task<SupportIngestResult> IngestAsync(Guid tenant, long checkpoint, IngestBatchRequest batch) =>
        Store.IngestBatchAsync(
            tenant, checkpoint, JsonSerializer.Serialize(batch with { Deliveries = null }, SupportJson.Options),
            (batch.Deliveries ?? []).Select(d => new SupportLegacyDelivery(d.MessageLegacyId, d.Attempts)).ToArray(),
            source => Audience.RelayPayload(source.Ticket, source.Message, source.Attachments, source.Names) is { } relay
                ? JsonSerializer.Serialize(relay)
                : null);

    private static void AssertChanged(SupportIngestResult result,
        int categories = 0, int tickets = 0, int messages = 0, int bindings = 0, int settings = 0, int deliveries = 0, int skipped = 0)
    {
        var changed = result.Changed;
        Assert.Equal(skipped, result.Skipped.GetValueOrDefault(IngestKinds.Deliveries));
        Assert.Equal(categories, changed.GetValueOrDefault(IngestKinds.Categories));
        Assert.Equal(tickets, changed.GetValueOrDefault(IngestKinds.Tickets));
        Assert.Equal(messages, changed.GetValueOrDefault(IngestKinds.Messages));
        Assert.Equal(bindings, changed.GetValueOrDefault(IngestKinds.Bindings));
        Assert.Equal(settings, changed.GetValueOrDefault(IngestKinds.Settings));
        Assert.Equal(deliveries, changed.GetValueOrDefault(IngestKinds.Deliveries));
    }

    private Task<Guid?> SupportIdOf(Guid tenant, string kind, long legacyId) =>
        db.ScalarAsync<Guid?>(
            "SELECT support_id FROM support.support_legacy_map WHERE tenant_id = @t AND source = 'import' AND legacy_kind = @k AND legacy_id = @l",
            ("t", tenant), ("k", kind), ("l", legacyId));

    private Task<Guid?> IdentityOf(string issuer, string subject) =>
        db.ScalarAsync<Guid?>("SELECT id FROM support.support_identities WHERE issuer = @i AND subject = @s", ("i", issuer), ("s", subject));

    /// <summary>Every row the ingest writes for the tenant, as text (updated_at and every other column included).</summary>
    private Task<string?> RowsAsync(Guid tenant, bool withMap = true) =>
        db.ScalarAsync<string>(
            """
            SELECT concat_ws(' # ',
                (SELECT string_agg(x::text, ' | ' ORDER BY x.id) FROM support.support_categories x WHERE x.tenant_id = @t),
                (SELECT string_agg(x::text, ' | ' ORDER BY x.id) FROM support.support_tickets x WHERE x.tenant_id = @t),
                (SELECT string_agg(x::text, ' | ' ORDER BY x.id) FROM support.support_ticket_refs x WHERE x.tenant_id = @t),
                (SELECT string_agg(x::text, ' | ' ORDER BY x.id) FROM support.support_ticket_events x WHERE x.tenant_id = @t),
                (SELECT string_agg(x::text, ' | ' ORDER BY x.id) FROM support.support_messages x WHERE x.tenant_id = @t),
                (SELECT string_agg(x::text, ' | ' ORDER BY x.id) FROM support.support_transport_bindings x WHERE x.tenant_id = @t),
                (SELECT string_agg(x::text, ' | ' ORDER BY x.application_id, x.guild_id) FROM support.support_discord_settings x WHERE x.tenant_id = @t),
                (SELECT string_agg(x::text, ' | ' ORDER BY x.id) FROM support.support_deliveries x WHERE x.tenant_id = @t),
                (SELECT string_agg(x::text, ' | ' ORDER BY x.id) FROM support.support_identities x
                 WHERE x.issuer = (SELECT identity_issuer FROM support.support_tenants WHERE id = @t)),
                (SELECT string_agg(x::text, ' | ' ORDER BY x.id) FROM support.support_jobs x WHERE x.tenant_id = @t),
                CASE WHEN @with_map THEN (SELECT string_agg(x::text, ' | ' ORDER BY x.id) FROM support.support_legacy_map x WHERE x.tenant_id = @t) END)
            """,
            ("t", tenant), ("with_map", withMap));

    [Fact]
    public async Task A_batch_writes_every_kind_under_its_legacy_ids()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync(state: "provisioning");
        var s = new Sample();

        var changed = await IngestAsync(tenant, 1, s.Batch());

        AssertChanged(changed, categories: 1, tickets: 2, messages: 6, bindings: 1, settings: 1, deliveries: 1);

        // Numbers preserved, migrated, created_via and origin as the migrator derived them, the category mapped.
        var category = await SupportIdOf(tenant, "category", s.Category);
        Assert.Equal("Billing", await db.ScalarAsync<string>("SELECT name FROM support.support_categories WHERE id = @c", ("c", category)));
        var tickets = await db.RuntimeRowsAsync(
            "SELECT number, migrated, status, priority, created_via, origin, discord_tainted, category_id, requester_identity_id, " +
            "assignee_identity_id, created_at FROM support.vw_support_tickets WHERE tenant_id = @t ORDER BY number", ("t", tenant));
        Assert.Equal(new[] { s.WebTicket, s.DiscordTicket }.Order(), tickets.Select(r => (long)r["number"]!));
        var requester = await IdentityOf(issuer, s.RequesterSub);
        var web = tickets.Single(r => (long)r["number"]! == s.WebTicket);
        Assert.Equal(true, web["migrated"]);
        Assert.Equal("waiting", web["status"]);
        Assert.Equal("high", web["priority"]);
        Assert.Equal("intake", web["created_via"]);
        Assert.Equal(category, web["category_id"]);
        Assert.Equal(requester, web["requester_identity_id"]);
        Assert.Equal(await IdentityOf(issuer, s.StaffSub), web["assignee_identity_id"]);
        Assert.Equal(T0.UtcDateTime, ((DateTime)web["created_at"]!).ToUniversalTime());
        var discord = tickets.Single(r => (long)r["number"]! == s.DiscordTicket);
        Assert.Equal("discord", discord["origin"]);
        Assert.Equal(true, discord["discord_tainted"]);
        Assert.Equal(requester, discord["requester_identity_id"]);
        Assert.Equal("filed_report:77", await db.ScalarAsync<string>(
            "SELECT r.ref_kind || ':' || r.ref_id FROM support.support_ticket_refs r JOIN support.support_tickets k ON k.id = r.ticket_id " +
            "WHERE k.tenant_id = @t AND k.number = @n", ("t", tenant), ("n", s.WebTicket)));

        // History: one 'migrated' event per ticket, by the migrator, for staff; nothing invented beside it.
        var events = await db.RuntimeRowsAsync(
            "SELECT k.number, e.kind, e.via_caller, e.audience, e.to_value FROM support.vw_support_ticket_events e " +
            "JOIN support.vw_support_tickets k ON k.ticket_id = e.ticket_id WHERE e.tenant_id = @t ORDER BY k.number", ("t", tenant));
        Assert.Equal(2, events.Count);
        Assert.All(events, e =>
        {
            Assert.Equal("migrated", e["kind"]);
            Assert.Equal("importer", e["via_caller"]);
            Assert.Equal("staff", e["audience"]);
            Assert.Equal(((long)e["number"]!).ToString(System.Globalization.CultureInfo.InvariantCulture), e["to_value"]);
        });

        // Messages: in time order whatever order the batch sent them in (seq is the cursor); system and assistant
        // internal notes kept as system, the masked reply masked.
        var messages = await db.ScalarAsync<string>(
            """
            SELECT string_agg(m.content || '/' || m.author_role || '/' || m.visibility || '/' || m.is_assistant::text || '/'
                              || m.staff_masked::text || '/' || (m.author_identity_id IS NULL)::text, ' | ' ORDER BY m.seq)
            FROM support.support_messages m JOIN support.support_tickets k ON k.id = m.ticket_id
            WHERE k.tenant_id = @t AND k.number = @n
            """, ("t", tenant), ("n", s.WebTicket));
        Assert.Equal(
            "My card was charged twice./requester/public/false/false/false | " +
            "Dossier: two charges on 1 March./system/internal/false/false/true | " +
            "Assistant summary: duplicate charge./system/internal/true/false/true | " +
            "We are on it./staff/public/false/true/false",
            messages);

        // The binding, the server's settings, and the one pending relay of the undelivered web reply, owned by the
        // binding's application and projected as a live reply would be.
        Assert.Equal(1L, await db.RuntimeScalarAsync<long>(
            "SELECT count(*) FROM support.vw_support_transport_bindings WHERE tenant_id = @t AND number = @n AND is_live " +
            "AND application_id = @a AND guild_id = @g AND channel_id = @c",
            ("t", tenant), ("n", s.DiscordTicket), ("a", (long)s.App), ("g", (long)s.Guild), ("c", (long)s.Channel)));
        var settings = await db.RuntimeRowAsync(
            "SELECT log_channel_id, max_open_per_requester, welcome_message FROM support.vw_support_discord_settings WHERE tenant_id = @t",
            ("t", tenant));
        Assert.Equal((long)s.LogChannel, settings!["log_channel_id"]);
        Assert.Equal(5, settings["max_open_per_requester"]);
        Assert.Equal("Welcome!", settings["welcome_message"]);
        var delivery = Assert.Single(await db.RuntimeRowsAsync(
            "SELECT message_id, kind, owner_kind, owner_application_id, state, attempts, payload::text AS payload " +
            "FROM support.vw_support_deliveries WHERE tenant_id = @t", ("t", tenant)));
        Assert.Equal(await SupportIdOf(tenant, "message", s.PendingReply), delivery["message_id"]);
        Assert.Equal("channel_message", delivery["kind"]);
        Assert.Equal((long)s.App, delivery["owner_application_id"]);
        Assert.Equal("pending", delivery["state"]);
        Assert.Equal(2, delivery["attempts"]);
        var payload = JsonSerializer.Deserialize<RelayChannelMessage>((string)delivery["payload"]!, SupportJson.Options)!;
        Assert.Equal(s.DiscordTicket, payload.TicketNumber);
        Assert.Equal("Following up from the web.", payload.Content);
        Assert.Equal("staff", payload.AuthorRole);
        Assert.Empty(payload.AttachmentIds);

        var (checkpoint, counts) = await Store.LegacyCheckpointAsync(tenant);
        Assert.Equal(1L, checkpoint);
        Assert.Equal(2L, counts["ticket"]);
        Assert.Equal(6L, counts["message"]);
        Assert.Equal(1L, counts["category"]);
    }

    [Fact]
    public async Task A_rerun_answers_zeros_and_writes_nothing()
    {
        var (tenant, _, _) = await db.NewTenantAsync(state: "provisioning");
        var s = new Sample();
        await IngestAsync(tenant, 1, s.Batch());
        var before = await RowsAsync(tenant);
        var beforeData = await RowsAsync(tenant, withMap: false);

        AssertChanged(await IngestAsync(tenant, 1, s.Batch()));
        Assert.Equal(before, await RowsAsync(tenant));

        // The same rows under a later checkpoint (a delta that finds nothing new): still zeros, nothing but the stamp moves.
        AssertChanged(await IngestAsync(tenant, 2, s.Batch()));
        Assert.Equal(beforeData, await RowsAsync(tenant, withMap: false));
        Assert.Equal(2L, (await Store.LegacyCheckpointAsync(tenant)).Checkpoint);
    }

    [Fact]
    public async Task A_changed_row_counts_once_and_is_written()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync(state: "provisioning");
        var s = new Sample();
        await IngestAsync(tenant, 1, s.Batch());

        // After the full run: staff closed the web ticket, and the requester deleted their account (the platform's step 4b redacts
        // their message in place and hands it to the sentinel user 0).
        var closedAt = T0.AddDays(1);
        var changed = await IngestAsync(tenant, 2, new IngestBatchRequest(
            "2",
            Tickets: [s.WebTicketRow() with { Status = "closed", ClosedAt = closedAt, ClosedBySub = s.StaffSub, UpdatedAt = closedAt }, s.DiscordTicketRow()],
            Messages: [s.FirstMessage() with { Content = "[message deleted - account removed]", AuthorSub = LegacySubjects.DeletedAccount, RedactedAt = closedAt }]));

        AssertChanged(changed, tickets: 1, messages: 1);
        var web = await db.RuntimeRowAsync(
            "SELECT status, closed_at, closed_by_identity_id, updated_at FROM support.vw_support_tickets WHERE tenant_id = @t AND number = @n",
            ("t", tenant), ("n", s.WebTicket));
        Assert.Equal("closed", web!["status"]);
        Assert.Equal(closedAt.UtcDateTime, ((DateTime)web["closed_at"]!).ToUniversalTime());
        Assert.Equal(await IdentityOf(issuer, s.StaffSub), web["closed_by_identity_id"]);
        Assert.Equal(closedAt.UtcDateTime, ((DateTime)web["updated_at"]!).ToUniversalTime());
        var first = await db.RuntimeRowAsync(
            "SELECT content, author_erased, redacted_at FROM support.vw_support_ticket_messages WHERE tenant_id = @t AND message_id = @m",
            ("t", tenant), ("m", await SupportIdOf(tenant, "message", s.Message1)));
        Assert.Equal("[message deleted - account removed]", first!["content"]);
        Assert.Equal(true, first["author_erased"]);
        Assert.NotNull(first["redacted_at"]);
        // A migrated change is data, not a transition: no status event beside the 'migrated' one.
        Assert.Equal(0L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_ticket_events WHERE tenant_id = @t AND kind <> 'migrated'", ("t", tenant)));

        // A redaction is never undone: a later batch carrying the old words, the old author and no redaction (an older
        // snapshot) changes nothing.
        AssertChanged(await IngestAsync(tenant, 3, new IngestBatchRequest("3", Messages: [s.FirstMessage()])));
        var kept = await db.RuntimeRowAsync(
            "SELECT content, author_erased, redacted_at FROM support.vw_support_ticket_messages WHERE tenant_id = @t AND message_id = @m",
            ("t", tenant), ("m", await SupportIdOf(tenant, "message", s.Message1)));
        Assert.Equal("[message deleted - account removed]", kept!["content"]);
        Assert.Equal(true, kept["author_erased"]);
        Assert.NotNull(kept["redacted_at"]);
    }

    [Fact]
    public async Task The_deleted_account_sentinel_is_the_tenants_one_erased_identity()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync(state: "provisioning");
        long first = SupportDatabaseFixture.Unique(), second = SupportDatabaseFixture.Unique(), message = SupportDatabaseFixture.Unique();
        var batch = new IngestBatchRequest(
            "1",
            Tickets:
            [
                Ticket(first, LegacySubjects.DeletedAccount),
                Ticket(second, LegacySubjects.DeletedAccount) with { Subject = "[Redacted Ticket #2]", Origin = "discord", CreatedVia = "discord", DiscordTainted = true },
            ],
            Messages: [new LegacyMessage(message, first, "requester", "public", false, false, "[message deleted - account removed]", "web", T0, LegacySubjects.DeletedAccount)]);

        AssertChanged(await IngestAsync(tenant, 1, batch), tickets: 2, messages: 1);

        var requesters = await db.ScalarAsync<Guid[]>(
            "SELECT array_agg(DISTINCT requester_identity_id) FROM support.support_tickets WHERE tenant_id = @t", ("t", tenant));
        var erased = Assert.Single(requesters!);
        var identity = await db.RuntimeRowAsync(
            "SELECT subject, display_name, is_erased, issuer FROM support.vw_support_identities WHERE identity_id = @i", ("i", erased));
        Assert.Equal(true, identity!["is_erased"]);
        Assert.Equal($"erased:{erased}", identity["subject"]);
        Assert.Null(identity["display_name"]);
        Assert.Equal(erased, await db.ScalarAsync<Guid?>(
            "SELECT author_identity_id FROM support.support_messages WHERE id = @m", ("m", await SupportIdOf(tenant, "message", message))));
        // No person called "0" was made.
        Assert.Null(await IdentityOf(issuer, LegacySubjects.DeletedAccount));
        Assert.True(await db.RuntimeScalarAsync<bool>(
            "SELECT bool_and(requester_erased) FROM support.vw_support_tickets WHERE tenant_id = @t", ("t", tenant)));
        // With no hold, a deleted requester's ticket arrives redacted.
        Assert.Equal(0L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_tickets WHERE tenant_id = @t AND redacted_at IS NULL", ("t", tenant)));

        // Every later batch finds the same identity.
        AssertChanged(await IngestAsync(tenant, 2, batch));
    }

    [Fact]
    public async Task A_row_naming_a_legacy_parent_no_batch_sent_refuses_the_whole_batch()
    {
        var (tenant, _, _) = await db.NewTenantAsync(state: "provisioning");
        var s = new Sample();
        var orphanTicket = SupportDatabaseFixture.Unique();

        var message = await Assert.ThrowsAsync<SupportRefusalException>(() => IngestAsync(tenant, 1, new IngestBatchRequest(
            "1",
            Categories: [s.CategoryRow()],
            Messages: [s.FirstMessage() with { TicketLegacyId = orphanTicket }])));
        Assert.Equal(422, message.Status);
        Assert.Equal("legacy_ticket_unknown", message.DatabaseCode);
        // All or nothing: the category the same batch carried isn't there, and no checkpoint was stamped.
        Assert.Null(await SupportIdOf(tenant, "category", s.Category));
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM support.support_categories WHERE tenant_id = @t", ("t", tenant)));
        Assert.Null((await Store.LegacyCheckpointAsync(tenant)).Checkpoint);

        var binding = await Assert.ThrowsAsync<SupportRefusalException>(() => IngestAsync(tenant, 1, new IngestBatchRequest(
            "1", Bindings: [new LegacyBinding(orphanTicket, s.App, s.Guild, s.Channel, T0)])));
        Assert.Equal("legacy_ticket_unknown", binding.DatabaseCode);

        var category = await Assert.ThrowsAsync<SupportRefusalException>(() => IngestAsync(tenant, 1, new IngestBatchRequest(
            "1", Tickets: [s.WebTicketRow()])));
        Assert.Equal("legacy_category_unknown", category.DatabaseCode);

        var delivery = await Assert.ThrowsAsync<SupportRefusalException>(() => IngestAsync(tenant, 1, new IngestBatchRequest(
            "1", Deliveries: [new LegacyPendingDelivery(SupportDatabaseFixture.Unique(), 0)])));
        Assert.Equal(422, delivery.Status);
        Assert.Equal("legacy_message_unknown", delivery.DatabaseCode);

        // An internal note is never relayed, whatever the migrator asks.
        await IngestAsync(tenant, 1, s.Batch() with { Deliveries = null });
        var note = await Assert.ThrowsAsync<SupportRefusalException>(() => IngestAsync(tenant, 1, new IngestBatchRequest(
            "1", Deliveries: [new LegacyPendingDelivery(s.Dossier, 0)])));
        Assert.Equal("message_internal", note.DatabaseCode);
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM support.support_deliveries WHERE tenant_id = @t", ("t", tenant)));
    }

    [Fact]
    public async Task What_a_ticket_or_message_is_never_changes()
    {
        var (tenant, _, _) = await db.NewTenantAsync(state: "provisioning");
        var s = new Sample();
        await IngestAsync(tenant, 1, s.Batch());
        var before = await RowsAsync(tenant);

        var ticket = await Assert.ThrowsAsync<SupportRefusalException>(() => IngestAsync(tenant, 2, new IngestBatchRequest(
            "2", Tickets: [s.WebTicketRow() with { CreatedVia = "web" }])));
        Assert.Equal(409, ticket.Status);
        Assert.Equal("legacy_ticket_immutable", ticket.DatabaseCode);
        var origin = await Assert.ThrowsAsync<SupportRefusalException>(() => IngestAsync(tenant, 2, new IngestBatchRequest(
            "2", Tickets: [s.WebTicketRow() with { Origin = "discord", DiscordTainted = true }])));
        Assert.Equal(409, origin.Status);
        Assert.Equal("legacy_ticket_immutable", origin.DatabaseCode);

        // Making a staff note public would publish it.
        var message = await Assert.ThrowsAsync<SupportRefusalException>(() => IngestAsync(tenant, 2, new IngestBatchRequest(
            "2", Messages: [s.DossierMessage() with { Visibility = "public" }])));
        Assert.Equal(409, message.Status);
        Assert.Equal("legacy_message_immutable", message.DatabaseCode);
        // Its time is its place in the conversation.
        var moved = await Assert.ThrowsAsync<SupportRefusalException>(() => IngestAsync(tenant, 2, new IngestBatchRequest(
            "2", Messages: [s.DossierMessage() with { CreatedAt = T0.AddMinutes(30) }])));
        Assert.Equal(409, moved.Status);
        Assert.Equal("legacy_message_immutable", moved.DatabaseCode);

        Assert.Equal(before, await RowsAsync(tenant));
    }

    [Fact]
    public async Task The_checkpoint_never_goes_back_and_a_retry_of_the_last_is_accepted()
    {
        var (tenant, _, _) = await db.NewTenantAsync(state: "provisioning");
        long a = SupportDatabaseFixture.Unique(), b = SupportDatabaseFixture.Unique(), c = SupportDatabaseFixture.Unique();

        AssertChanged(await IngestAsync(tenant, 5, new IngestBatchRequest("5", Categories: [Category(a, "First")])), categories: 1);

        var behind = await Assert.ThrowsAsync<SupportRefusalException>(() =>
            IngestAsync(tenant, 4, new IngestBatchRequest("4", Categories: [Category(b, "Second")])));
        Assert.Equal(409, behind.Status);
        Assert.Equal("checkpoint_behind", behind.DatabaseCode);
        Assert.Null(await SupportIdOf(tenant, "category", b));

        // The last batch again (a retry after a lost answer): accepted, nothing new.
        AssertChanged(await IngestAsync(tenant, 5, new IngestBatchRequest("5", Categories: [Category(a, "First")])));
        Assert.Equal(5L, (await Store.LegacyCheckpointAsync(tenant)).Checkpoint);

        AssertChanged(await IngestAsync(tenant, 9, new IngestBatchRequest("9", Categories: [Category(c, "Third")])), categories: 1);
        Assert.Equal(9L, (await Store.LegacyCheckpointAsync(tenant)).Checkpoint);
    }

    [Fact]
    public async Task An_active_tenant_takes_no_ingest()
    {
        var (active, _, _) = await db.NewTenantAsync();
        var refused = await Assert.ThrowsAsync<SupportRefusalException>(() =>
            IngestAsync(active, 1, new IngestBatchRequest("1", Categories: [Category(SupportDatabaseFixture.Unique(), "Late")])));
        Assert.Equal(409, refused.Status);
        Assert.Equal("tenant_active", refused.DatabaseCode);

        // Nor one that was provisioning and has been activated since.
        var (tenant, _, _) = await db.NewTenantAsync(state: "provisioning");
        await IngestAsync(tenant, 1, new IngestBatchRequest("1", Categories: [Category(SupportDatabaseFixture.Unique(), "Early")]));
        await db.RuntimeRowAsync("SELECT * FROM support.fn_support_activate_tenant(@t, 'support', 0)", ("t", tenant));
        var after = await Assert.ThrowsAsync<SupportRefusalException>(() =>
            IngestAsync(tenant, 2, new IngestBatchRequest("2", Categories: [Category(SupportDatabaseFixture.Unique(), "Late")])));
        Assert.Equal("tenant_active", after.DatabaseCode);
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM support.support_categories WHERE tenant_id = @t", ("t", tenant)));
    }

    [Fact]
    public async Task A_pending_legacy_reply_is_enqueued_once_and_claimed_once_by_the_bound_bot_after_activation()
    {
        var (tenant, _, _) = await db.NewTenantAsync(state: "provisioning");
        var s = new Sample();
        AssertChanged(await IngestAsync(tenant, 1, s.Batch()), categories: 1, tickets: 2, messages: 6, bindings: 1, settings: 1, deliveries: 1);
        AssertChanged(await IngestAsync(tenant, 2, s.Batch()));
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM support.support_deliveries WHERE tenant_id = @t", ("t", tenant)));

        // Nothing drains a provisioning tenant: the copied rows wait for cutover.
        var early = await SupportDatabaseFixture.RefusedAsync(() =>
            db.RuntimeRowsAsync("SELECT * FROM support.fn_support_claim_deliveries(@t, 'discord_app', @a, 10, 60)", ("t", tenant), ("a", (long)s.App)));
        Assert.Equal("tenant_not_active", early.MessageText);

        // Cutover (step 5): active, the bot made the delivery owner. Its claim finds the one legacy reply.
        await db.RuntimeRowAsync("SELECT * FROM support.fn_support_activate_tenant(@t, 'support', 0)", ("t", tenant));
        await db.RuntimeExecuteAsync("SELECT support.fn_support_set_delivery_owner(@t, 'discord', @a)", ("t", tenant), ("a", (long)s.App));
        var claimed = Assert.Single(await db.RuntimeRowsAsync(
            "SELECT * FROM support.fn_support_claim_deliveries(@t, 'discord_app', @a, 10, 60)", ("t", tenant), ("a", (long)s.App)));
        Assert.Equal(await SupportIdOf(tenant, "message", s.PendingReply), claimed["message_id"]);
        Assert.Equal(s.DiscordTicket, claimed["number"]);
        Assert.Empty(await db.RuntimeRowsAsync(
            "SELECT * FROM support.fn_support_claim_deliveries(@t, 'discord_app', @a, 10, 60)", ("t", tenant), ("a", (long)s.App)));
    }

    [Fact]
    public async Task A_reply_the_old_bot_delivered_after_the_full_run_is_never_sent_again()
    {
        var (tenant, _, _) = await db.NewTenantAsync(state: "provisioning");
        var s = new Sample();
        await IngestAsync(tenant, 1, s.Batch());

        // Between the full run and the freeze the old bot posted it: the delta carries its Discord id and no delivery.
        var posted = 960_000_000_000_000_000 + SupportDatabaseFixture.Unique();
        AssertChanged(await IngestAsync(tenant, 2, new IngestBatchRequest("2", Messages: [s.PendingReplyMessage() with { DiscordMessageId = (ulong)posted }])),
            messages: 1, deliveries: 1);
        var delivery = await db.RuntimeRowAsync(
            "SELECT state, delivered_ref FROM support.vw_support_deliveries WHERE tenant_id = @t", ("t", tenant));
        Assert.Equal("delivered", delivery!["state"]);
        Assert.Equal(posted.ToString(System.Globalization.CultureInfo.InvariantCulture), delivery["delivered_ref"]);

        await db.RuntimeRowAsync("SELECT * FROM support.fn_support_activate_tenant(@t, 'support', 0)", ("t", tenant));
        await db.RuntimeExecuteAsync("SELECT support.fn_support_set_delivery_owner(@t, 'discord', @a)", ("t", tenant), ("a", (long)s.App));
        Assert.Empty(await db.RuntimeRowsAsync(
            "SELECT * FROM support.fn_support_claim_deliveries(@t, 'discord_app', @a, 10, 60)", ("t", tenant), ("a", (long)s.App)));
    }

    [Fact]
    public async Task Activation_numbers_new_tickets_after_the_highest_legacy_number()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync(state: "provisioning");
        await IngestAsync(tenant, 1, new IngestBatchRequest("1", Tickets: [Ticket(41, "4101"), Ticket(7000, "4102")]));

        var activated = await db.RuntimeRowAsync("SELECT * FROM support.fn_support_activate_tenant(@t, 'support', 0)", ("t", tenant));
        Assert.Equal(7001L, activated!["next_number"]);
        var (_, number) = await db.TicketAsync(tenant, await db.IdentityAsync(tenant, issuer));
        Assert.Equal(7001L, number);
    }

    [Fact]
    public async Task A_legal_hold_is_carried_and_keeps_its_ticket_out_of_an_erasure()
    {
        var (tenant, _, _) = await db.NewTenantAsync(state: "provisioning");
        var held = SupportDatabaseFixture.Unique();
        var sub = $"{SupportDatabaseFixture.Unique()}";
        var until = new DateTimeOffset(DateTime.UtcNow.Year + 3, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await IngestAsync(tenant, 1, new IngestBatchRequest("1",
            Tickets: [Ticket(held, sub) with { LegalHoldUntil = until, LegalHoldReason = "Statutory retention (billing)" }]));

        var row = await db.RuntimeRowAsync(
            "SELECT legal_hold_until, legal_hold_reason, subject FROM support.vw_support_tickets WHERE tenant_id = @t AND number = @n",
            ("t", tenant), ("n", held));
        Assert.Equal(until.UtcDateTime, ((DateTime)row!["legal_hold_until"]!).ToUniversalTime());
        Assert.Equal("Statutory retention (billing)", row["legal_hold_reason"]);

        // The person deletes their account: the erasure skips the held ticket whole and reports it.
        var job = (Guid)(await db.RuntimeRowAsync(
            "SELECT * FROM support.fn_support_request_erasure(@t, @s, 'platform')", ("t", tenant), ("s", sub)))!["job_id"]!;
        var run = await db.RuntimeRowAsync("SELECT * FROM support.fn_support_run_erasure(@t, @j)", ("t", tenant), ("j", job));
        Assert.Equal(new[] { held }, (long[])run!["held_ticket_numbers"]!);
        Assert.Equal("Can't sign in", await db.ScalarAsync<string>(
            "SELECT subject FROM support.support_tickets WHERE tenant_id = @t AND number = @n", ("t", tenant), ("n", held)));
    }

    // ---- erasure always wins ----

    private async Task<Guid> RequestErasureAsync(Guid tenant, string sub) =>
        (Guid)(await db.RuntimeRowAsync(
            "SELECT * FROM support.fn_support_request_erasure(@t, @s, 'platform')", ("t", tenant), ("s", sub)))!["job_id"]!;

    private Task<IReadOnlyDictionary<string, object?>?> RunErasureAsync(Guid tenant, Guid job) =>
        db.RuntimeRowAsync("SELECT * FROM support.fn_support_run_erasure(@t, @j)", ("t", tenant), ("j", job));

    private Task<IReadOnlyDictionary<string, object?>?> TicketAsync(Guid tenant, long number) =>
        db.RuntimeRowAsync(
            "SELECT subject, requester_identity_id, redacted_at FROM support.vw_support_tickets WHERE tenant_id = @t AND number = @n",
            ("t", tenant), ("n", number));

    private Task<IReadOnlyDictionary<string, object?>?> MessageAsync(Guid tenant, long legacyId) =>
        db.RuntimeRowAsync(
            "SELECT m.content, m.author_identity_id, m.discord_message_id, m.redacted_at FROM support.vw_support_ticket_messages m " +
            "JOIN support.vw_support_legacy_map l ON l.support_id = m.message_id AND l.legacy_kind = 'message' " +
            "WHERE m.tenant_id = @t AND l.legacy_id = @l",
            ("t", tenant), ("l", legacyId));

    private Task<IReadOnlyDictionary<string, object?>?> LegacyRelayAsync(Guid tenant, long messageLegacyId) =>
        db.RuntimeRowAsync(
            "SELECT state, last_error, payload::text AS payload FROM support.vw_support_deliveries WHERE tenant_id = @t AND idempotency_key = @k",
            ("t", tenant), ("k", $"legacy:dc:{messageLegacyId}"));

    private async Task ActivateWithOwnerAsync(Guid tenant, ulong app)
    {
        await db.RuntimeRowAsync("SELECT * FROM support.fn_support_activate_tenant(@t, 'support', 0)", ("t", tenant));
        await db.RuntimeExecuteAsync("SELECT support.fn_support_set_delivery_owner(@t, 'discord', @a)", ("t", tenant), ("a", (long)app));
    }

    private Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ClaimAsync(Guid tenant, ulong app) =>
        db.RuntimeRowsAsync("SELECT * FROM support.fn_support_claim_deliveries(@t, 'discord_app', @a, 10, 60)", ("t", tenant), ("a", (long)app));

    [Fact]
    public async Task An_erasure_during_provisioning_is_never_undone_by_a_later_batch()
    {
        var (tenant, _, _) = await db.NewTenantAsync(state: "provisioning");
        var s = new Sample();
        await IngestAsync(tenant, 1, s.Batch());
        var requester = (Guid)(await TicketAsync(tenant, s.WebTicket))!["requester_identity_id"]!;

        // The requester deletes their account before the freeze: Support's erasure runs on the migrated copy.
        Assert.Equal("completed", (await RunErasureAsync(tenant, await RequestErasureAsync(tenant, s.RequesterSub)))!["job_state"]);

        // The delta was read before the platform's deletion reached its rows: it still carries their words and their subject.
        var delta = await IngestAsync(tenant, 2, s.Batch());

        var web = await TicketAsync(tenant, s.WebTicket);
        Assert.Equal($"[Deleted User Ticket #{s.WebTicket}]", web!["subject"]);
        Assert.Equal(requester, web["requester_identity_id"]);
        Assert.NotNull(web["redacted_at"]);
        Assert.Equal($"[Redacted Ticket #{s.DiscordTicket}]", (await TicketAsync(tenant, s.DiscordTicket))!["subject"]);
        foreach (var legacy in new[] { s.Message1, s.DiscordMessage })
        {
            var message = await MessageAsync(tenant, legacy);
            Assert.Equal("[message deleted - account removed]", message!["content"]);
            Assert.Equal(requester, message["author_identity_id"]);
            Assert.Null(message["discord_message_id"]);
        }
        Assert.True(await db.ScalarAsync<bool>(
            "SELECT erased_at IS NOT NULL FROM support.support_identities WHERE id = @i", ("i", requester)));
        // The staff reply waiting on the redacted ticket is not queued again: skipped, and said so.
        Assert.Equal(1, delta.Skipped[IngestKinds.Deliveries]);
        // The redacted Discord ticket is not bound again.
        Assert.Equal(0L, await db.RuntimeScalarAsync<long>(
            "SELECT count(*) FROM support.vw_support_transport_bindings WHERE tenant_id = @t AND number = @n AND (is_live OR channel_id IS NOT NULL)",
            ("t", tenant), ("n", s.DiscordTicket)));
    }

    [Fact]
    public async Task A_held_ticket_whose_requester_has_an_erasure_pending_keeps_them_through_a_sentinel_delta()
    {
        var (tenant, _, _) = await db.NewTenantAsync(state: "provisioning");
        long held = SupportDatabaseFixture.Unique(), note = SupportDatabaseFixture.Unique();
        var sub = $"{SupportDatabaseFixture.Unique()}";
        var until = new DateTimeOffset(DateTime.UtcNow.Year + 3, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var ticket = Ticket(held, sub) with { LegalHoldUntil = until, LegalHoldReason = "Statutory retention (billing)" };
        var message = new LegacyMessage(note, held, "requester", "public", false, false, "Here is my invoice.", "web", T0, sub);
        await IngestAsync(tenant, 1, new IngestBatchRequest("1", Tickets: [ticket], Messages: [message]));
        var person = (Guid)(await TicketAsync(tenant, held))!["requester_identity_id"]!;

        // They delete their account: the erasure holds the ticket (pending, held target).
        var job = await RequestErasureAsync(tenant, sub);
        Assert.Equal(new[] { held }, (long[])(await RunErasureAsync(tenant, job))!["held_ticket_numbers"]!);

        // The platform's delta: a held ticket keeps its subject and words, but the platform hands it to user 0.
        await IngestAsync(tenant, 2, new IngestBatchRequest("2",
            Tickets: [ticket with { RequesterSub = LegacySubjects.DeletedAccount }],
            Messages: [message with { AuthorSub = LegacySubjects.DeletedAccount }]));

        // The person stays on the rows: the pending erasure still owns them.
        Assert.Equal(person, (await TicketAsync(tenant, held))!["requester_identity_id"]);
        Assert.Equal(person, (await MessageAsync(tenant, note))!["author_identity_id"]);
        Assert.Null((await TicketAsync(tenant, held))!["redacted_at"]);

        // The hold ends; the erasure's next run redacts the ticket and their words.
        await db.ExecuteAsync("UPDATE support.support_tickets SET legal_hold_until = NOW() - INTERVAL '1 day' WHERE tenant_id = @t AND number = @n",
            ("t", tenant), ("n", held));
        Assert.Equal("completed", (await RunErasureAsync(tenant, job))!["job_state"]);
        var after = await TicketAsync(tenant, held);
        Assert.Equal($"[Deleted User Ticket #{held}]", after!["subject"]);
        Assert.NotNull(after["redacted_at"]);
        Assert.Equal("[message deleted - account removed]", (await MessageAsync(tenant, note))!["content"]);
    }

    [Fact]
    public async Task A_pending_relay_of_a_redacted_message_or_ticket_is_skipped_and_counted()
    {
        // The reply redacted before its delivery is sent in.
        var (tenant, _, _) = await db.NewTenantAsync(state: "provisioning");
        var s = new Sample();
        await IngestAsync(tenant, 1, s.Batch() with { Deliveries = null });
        var redacted = await IngestAsync(tenant, 2, new IngestBatchRequest("2",
            Messages: [s.PendingReplyMessage() with { Content = "[message deleted - account removed]", AuthorSub = LegacySubjects.DeletedAccount, RedactedAt = T0.AddDays(1) }],
            Deliveries: [new LegacyPendingDelivery(s.PendingReply, 1)]));
        AssertChanged(redacted, messages: 1, skipped: 1);
        Assert.Null(await LegacyRelayAsync(tenant, s.PendingReply));

        // The reply on a ticket redacted before its delivery is sent in.
        var (other, _, _) = await db.NewTenantAsync(state: "provisioning");
        var t = new Sample();
        await IngestAsync(other, 1, t.Batch() with { Deliveries = null });
        var onRedacted = await IngestAsync(other, 2, new IngestBatchRequest("2",
            Tickets: [t.DiscordTicketRow() with { RedactedAt = T0.AddDays(1), Subject = $"[Redacted Ticket #{t.DiscordTicket}]" }],
            Deliveries: [new LegacyPendingDelivery(t.PendingReply, 1)]));
        Assert.Equal(1, onRedacted.Changed[IngestKinds.Tickets]);
        Assert.Equal(1, onRedacted.Skipped[IngestKinds.Deliveries]);
        Assert.Equal(0, onRedacted.Changed[IngestKinds.Deliveries]);
        Assert.Null(await LegacyRelayAsync(other, t.PendingReply));
    }

    [Fact]
    public async Task A_queued_reply_whose_words_go_or_change_is_never_sent_stale()
    {
        var (tenant, _, _) = await db.NewTenantAsync(state: "provisioning");
        var s = new Sample();
        await IngestAsync(tenant, 1, s.Batch());
        Assert.Equal("pending", (await LegacyRelayAsync(tenant, s.PendingReply))!["state"]);

        var changed = await IngestAsync(tenant, 2, new IngestBatchRequest("2",
            Messages: [s.PendingReplyMessage() with { Content = "[message deleted - account removed]", AuthorSub = LegacySubjects.DeletedAccount, RedactedAt = T0.AddDays(1) }]));

        AssertChanged(changed, messages: 1, deliveries: 1);
        var relay = await LegacyRelayAsync(tenant, s.PendingReply);
        Assert.Equal("failed", relay!["state"]);
        Assert.Equal("legacy_redacted", relay["last_error"]);
        Assert.Equal("""{"redacted": true}""", relay["payload"]);
        await ActivateWithOwnerAsync(tenant, s.App);
        Assert.Empty(await ClaimAsync(tenant, s.App));
    }

    [Fact]
    public async Task A_reply_the_source_gave_up_on_is_never_sent()
    {
        // Queued in the full run, given up on by the old relay before the freeze.
        var (tenant, _, _) = await db.NewTenantAsync(state: "provisioning");
        var s = new Sample();
        await IngestAsync(tenant, 1, s.Batch());
        var gaveUp = await IngestAsync(tenant, 2, new IngestBatchRequest("2",
            Messages: [s.PendingReplyMessage() with { SyncFailedAt = T0.AddHours(5) }]));
        AssertChanged(gaveUp, deliveries: 1);
        var relay = await LegacyRelayAsync(tenant, s.PendingReply);
        Assert.Equal("failed", relay!["state"]);
        Assert.Equal("legacy_sync_failed", relay["last_error"]);

        // Given up on before any batch queued it: recorded failed, and a delivery the migrator sends later is skipped.
        var (other, _, _) = await db.NewTenantAsync(state: "provisioning");
        var t = new Sample();
        var batch = t.Batch() with { Deliveries = null };
        await IngestAsync(other, 1, batch with
        {
            Messages = batch.Messages!.Select(m => m.LegacyId == t.PendingReply ? m with { SyncFailedAt = T0.AddHours(5) } : m).ToArray(),
        });
        Assert.Equal("legacy_sync_failed", (await LegacyRelayAsync(other, t.PendingReply))!["last_error"]);
        var late = await IngestAsync(other, 2, new IngestBatchRequest("2", Deliveries: [new LegacyPendingDelivery(t.PendingReply, 0)]));
        AssertChanged(late, skipped: 1);
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM support.support_deliveries WHERE tenant_id = @t", ("t", other)));

        foreach (var (id, app) in new[] { (tenant, s.App), (other, t.App) })
        {
            await ActivateWithOwnerAsync(id, app);
            Assert.Empty(await ClaimAsync(id, app));
        }
    }

    [Fact]
    public async Task A_channel_the_source_let_go_of_is_unbound_and_a_redacted_tickets_loses_its_ids()
    {
        var (tenant, _, _) = await db.NewTenantAsync(state: "provisioning");
        var s = new Sample();
        await IngestAsync(tenant, 1, s.Batch() with { Deliveries = null });
        var deletedAt = T0.AddDays(2);

        // The channel was deleted in Discord after the ticket closed (the platform's discord_channel_deleted_at).
        var deleted = s.DiscordTicketRow() with { ChannelState = LegacyTicket.ChannelDeleted, ChannelDeletedAt = deletedAt };
        AssertChanged(await IngestAsync(tenant, 2, new IngestBatchRequest("2", Tickets: [deleted])), bindings: 1);
        var binding = await db.RuntimeRowAsync(
            "SELECT is_live, unbound_at, unbound_reason, channel_id FROM support.vw_support_transport_bindings WHERE tenant_id = @t AND number = @n",
            ("t", tenant), ("n", s.DiscordTicket));
        Assert.Equal(false, binding!["is_live"]);
        Assert.Equal(deletedAt.UtcDateTime, ((DateTime)binding["unbound_at"]!).ToUniversalTime());
        Assert.Equal("legacy_unbound", binding["unbound_reason"]);
        Assert.Equal((long)s.Channel, binding["channel_id"]);

        // The same state with the old binding again binds nothing: the channel is gone.
        AssertChanged(await IngestAsync(tenant, 3, new IngestBatchRequest("3", Tickets: [deleted],
            Bindings: [new LegacyBinding(s.DiscordTicket, s.App, s.Guild, s.Channel, T0.AddMinutes(5))])));

        // Redacted: its bindings lose their Discord ids, as an erasure clears them.
        AssertChanged(await IngestAsync(tenant, 4, new IngestBatchRequest("4",
            Tickets: [deleted with { RedactedAt = T0.AddDays(3), Subject = $"[Redacted Ticket #{s.DiscordTicket}]" }])), tickets: 1, bindings: 1);
        Assert.Equal(0L, await db.RuntimeScalarAsync<long>(
            "SELECT count(*) FROM support.vw_support_transport_bindings WHERE tenant_id = @t AND number = @n AND (guild_id IS NOT NULL OR channel_id IS NOT NULL)",
            ("t", tenant), ("n", s.DiscordTicket)));
    }

    [Fact]
    public async Task A_held_ticket_of_a_deleted_account_gets_the_sentinels_erasure_job()
    {
        var (tenant, _, _) = await db.NewTenantAsync(state: "provisioning");
        long held = SupportDatabaseFixture.Unique(), note = SupportDatabaseFixture.Unique();
        var until = new DateTimeOffset(DateTime.UtcNow.Year + 3, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var batch = new IngestBatchRequest("1",
            Tickets: [Ticket(held, LegacySubjects.DeletedAccount) with { LegalHoldUntil = until, LegalHoldReason = "Chargeback dispute" }],
            Messages: [new LegacyMessage(note, held, "requester", "public", false, false, "Receipt attached.", "web", T0, LegacySubjects.DeletedAccount)]);
        await IngestAsync(tenant, 1, batch);

        // Held: not redacted now, and the sentinel's erasure job names the hold.
        Assert.Null((await TicketAsync(tenant, held))!["redacted_at"]);
        var sentinel = (Guid)(await TicketAsync(tenant, held))!["requester_identity_id"]!;
        var job = await db.RuntimeRowAsync(
            "SELECT job_id, state, targets::text AS targets FROM support.vw_support_jobs WHERE tenant_id = @t AND kind = 'identity_erasure' AND subject_identity_id = @s",
            ("t", tenant), ("s", sentinel));
        Assert.Equal("pending", job!["state"]);
        var targets = JsonDocument.Parse((string)job["targets"]!).RootElement.EnumerateArray().ToArray();
        var target = Assert.Single(targets, t => t.GetProperty("kind").GetString() == "held");
        Assert.Equal(held, target.GetProperty("number").GetInt64());
        var rows = Assert.Single(targets, t => t.GetProperty("kind").GetString() == "rows");
        Assert.Equal("pending", rows.GetProperty("state").GetString());

        // A re-run adds no second job and no second target.
        await IngestAsync(tenant, 2, batch);
        Assert.Equal(1L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_jobs WHERE tenant_id = @t AND subject_identity_id = @s", ("t", tenant), ("s", sentinel)));
        Assert.Equal(2, await db.ScalarAsync<int>(
            "SELECT jsonb_array_length(targets) FROM support.support_jobs WHERE tenant_id = @t AND subject_identity_id = @s", ("t", tenant), ("s", sentinel)));

        // The erasure worker's run keeps the ticket while held; once the hold ends it redacts it, and re-erasing the
        // erased identity changes nothing about it.
        var jobId = (Guid)job["job_id"]!;
        Assert.Equal(new[] { held }, (long[])(await RunErasureAsync(tenant, jobId))!["held_ticket_numbers"]!);
        var identityBefore = await db.ScalarAsync<string>("SELECT x::text FROM support.support_identities x WHERE id = @i", ("i", sentinel));
        await db.ExecuteAsync("UPDATE support.support_tickets SET legal_hold_until = NOW() - INTERVAL '1 day' WHERE tenant_id = @t AND number = @n",
            ("t", tenant), ("n", held));
        Assert.Equal("completed", (await RunErasureAsync(tenant, jobId))!["job_state"]);
        Assert.NotNull((await TicketAsync(tenant, held))!["redacted_at"]);
        Assert.Equal("[message deleted - account removed]", (await MessageAsync(tenant, note))!["content"]);
        Assert.Equal(identityBefore, await db.ScalarAsync<string>("SELECT x::text FROM support.support_identities x WHERE id = @i", ("i", sentinel)));
    }

    [Fact]
    public async Task A_ticket_of_a_deleted_account_with_no_hold_arrives_redacted_and_cannot_be_reopened()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync(state: "provisioning");
        var number = SupportDatabaseFixture.Unique();
        var closedAt = T0.AddHours(1);
        await IngestAsync(tenant, 1, new IngestBatchRequest("1",
            Tickets: [Ticket(number, LegacySubjects.DeletedAccount) with { Status = "closed", ClosedAt = closedAt, UpdatedAt = closedAt }]));

        var arrived = await TicketAsync(tenant, number);
        Assert.Equal(closedAt.UtcDateTime, ((DateTime)arrived!["redacted_at"]!).ToUniversalTime());
        Assert.Equal($"[Deleted User Ticket #{number}]", arrived["subject"]);

        await db.RuntimeRowAsync("SELECT * FROM support.fn_support_activate_tenant(@t, 'support', 0)", ("t", tenant));
        var staff = await db.IdentityAsync(tenant, issuer);
        var reopen = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeRowAsync(
            "SELECT * FROM support.fn_support_reopen(@t, @n, @a, 'They wrote back.')", ("t", tenant), ("n", number), ("a", staff)));
        Assert.Equal("SU409", reopen.SqlState);
        Assert.Equal("ticket_redacted", reopen.MessageText);
    }

    [Fact]
    public async Task A_batch_waits_on_the_person_an_erasure_holds_mid_run_and_never_deadlocks()
    {
        var (tenant, _, _) = await db.NewTenantAsync(state: "provisioning");
        var s = new Sample();
        await IngestAsync(tenant, 1, s.Batch());
        var job = await RequestErasureAsync(tenant, s.RequesterSub);

        // Something else holds the web ticket, so the erasure stops mid-run: it holds the person and waits on the ticket.
        await using var blocker = await db.Admin.OpenConnectionAsync();
        await using var hold = await blocker.BeginTransactionAsync();
        await using (var lockTicket = new NpgsqlCommand("SELECT 1 FROM support.support_tickets WHERE id = @k FOR UPDATE", blocker, hold))
        {
            lockTicket.Parameters.AddWithValue("k", (await SupportIdOf(tenant, "ticket", s.WebTicket))!.Value);
            await lockTicket.ExecuteScalarAsync();
        }
        var run = RunErasureAsync(tenant, job);
        await WaitForLockWaitAsync("fn_support_run_erasure");

        // The delta starts while the erasure holds the person: it waits on them before taking any ticket.
        var delta = IngestAsync(tenant, 2, s.Batch());
        await WaitForLockWaitAsync("fn_support_ingest_batch");
        await hold.CommitAsync();

        Assert.Equal("completed", (await run)!["job_state"]);
        // No deadlock (40P01): the batch finds the person erased under its lock and asks to be sent again.
        var retry = await Assert.ThrowsAsync<SupportRefusalException>(() => delta);
        Assert.Equal(409, retry.Status);
        Assert.Equal(IngestRefusals.IdentityErasedRetry, retry.DatabaseCode);

        await IngestAsync(tenant, 2, s.Batch());
        Assert.Equal($"[Deleted User Ticket #{s.WebTicket}]", (await TicketAsync(tenant, s.WebTicket))!["subject"]);
        Assert.Equal("[message deleted - account removed]", (await MessageAsync(tenant, s.Message1))!["content"]);
    }

    [Fact]
    public async Task A_person_erased_between_the_resolve_and_the_lock_is_a_retryable_409()
    {
        var (tenant, _, _) = await db.NewTenantAsync(state: "provisioning");
        var s = new Sample();
        await IngestAsync(tenant, 1, s.Batch());
        var job = await RequestErasureAsync(tenant, s.RequesterSub);

        // The erasure has run but not committed: the batch resolves the person by their subject, then waits for them.
        await using var erasure = await db.Runtime.OpenConnectionAsync();
        await using var transaction = await erasure.BeginTransactionAsync();
        await using (var run = new NpgsqlCommand("SELECT job_state FROM support.fn_support_run_erasure(@t, @j)", erasure, transaction))
        {
            run.Parameters.AddWithValue("t", tenant);
            run.Parameters.AddWithValue("j", job);
            Assert.Equal("completed", await run.ExecuteScalarAsync());
        }
        var delta = IngestAsync(tenant, 2, s.Batch());
        await WaitForLockWaitAsync("fn_support_ingest_batch");
        await transaction.CommitAsync();

        var retry = await Assert.ThrowsAsync<SupportRefusalException>(() => delta);
        Assert.Equal(409, retry.Status);
        Assert.Equal(IngestRefusals.IdentityErasedRetry, retry.DatabaseCode);

        // The same batch again, at the same checkpoint: accepted, and the erasure stands.
        await IngestAsync(tenant, 2, s.Batch());
        Assert.Equal($"[Deleted User Ticket #{s.WebTicket}]", (await TicketAsync(tenant, s.WebTicket))!["subject"]);
        Assert.Equal("[message deleted - account removed]", (await MessageAsync(tenant, s.Message1))!["content"]);
        Assert.Equal(2L, (await Store.LegacyCheckpointAsync(tenant)).Checkpoint);
    }

    [Fact]
    public async Task A_batch_and_the_sentinels_erasure_run_take_the_job_first_and_never_deadlock()
    {
        var (tenant, _, _) = await db.NewTenantAsync(state: "provisioning");
        long held = SupportDatabaseFixture.Unique(), open = SupportDatabaseFixture.Unique(), note = SupportDatabaseFixture.Unique();
        var until = new DateTimeOffset(DateTime.UtcNow.Year + 3, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var heldTicket = Ticket(held, LegacySubjects.DeletedAccount) with { LegalHoldUntil = until, LegalHoldReason = "Chargeback dispute" };
        var heldNote = new LegacyMessage(note, held, "requester", "public", false, false, "Receipt attached.", "web", T0, LegacySubjects.DeletedAccount);
        await IngestAsync(tenant, 1, new IngestBatchRequest("1", Tickets: [heldTicket, Ticket(open, LegacySubjects.DeletedAccount)], Messages: [heldNote]));
        var sentinel = (Guid)(await TicketAsync(tenant, held))!["requester_identity_id"]!;
        var job = (await db.ScalarAsync<Guid?>(
            "SELECT id FROM support.support_jobs WHERE tenant_id = @t AND subject_identity_id = @s AND state = 'pending'",
            ("t", tenant), ("s", sentinel)))!.Value;

        // A sentinel ticket the erasure still has to redact, held by someone else: the erasure run (the worker's 30 s
        // sweep) stops after taking its job and the sentinel identity.
        await db.ExecuteAsync("UPDATE support.support_tickets SET redacted_at = NULL WHERE tenant_id = @t AND number = @n", ("t", tenant), ("n", open));
        await using var blocker = await db.Admin.OpenConnectionAsync();
        await using var hold = await blocker.BeginTransactionAsync();
        await using (var lockTicket = new NpgsqlCommand("SELECT 1 FROM support.support_tickets WHERE tenant_id = @t AND number = @n FOR UPDATE", blocker, hold))
        {
            lockTicket.Parameters.AddWithValue("t", tenant);
            lockTicket.Parameters.AddWithValue("n", open);
            await lockTicket.ExecuteScalarAsync();
        }
        var run = RunErasureAsync(tenant, job);
        await WaitForLockWaitAsync("fn_support_run_erasure");

        // A delta naming the held ticket again: it takes the sentinel's job before the sentinel, so it waits on the job.
        var delta = IngestAsync(tenant, 2, new IngestBatchRequest("2", Tickets: [heldTicket], Messages: [heldNote]));
        await WaitForLockWaitAsync("fn_support_ingest_batch");
        await hold.CommitAsync();

        Assert.Equal("pending", (await run)!["job_state"]);
        await delta;
        var targets = JsonDocument.Parse((await db.ScalarAsync<string>(
            "SELECT targets::text FROM support.support_jobs WHERE id = @j", ("j", job)))!).RootElement.EnumerateArray().ToArray();
        Assert.Equal("pending", Assert.Single(targets, t => t.GetProperty("kind").GetString() == "rows").GetProperty("state").GetString());
        Assert.Equal(held, Assert.Single(targets, t => t.GetProperty("kind").GetString() == "held").GetProperty("number").GetInt64());
        Assert.Equal(1L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_jobs WHERE tenant_id = @t AND subject_identity_id = @s", ("t", tenant), ("s", sentinel)));
    }

    [Fact]
    public async Task A_deleted_persons_reply_in_the_sources_own_shape_is_redacted_and_never_relayed()
    {
        var (tenant, _, _) = await db.NewTenantAsync(state: "provisioning");
        var s = new Sample();
        await IngestAsync(tenant, 1, s.Batch() with { Deliveries = null });

        // The platform's step 4b: user 0, the placeholder text, and no redaction stamp (the platform has none on a message).
        var shape = await IngestAsync(tenant, 2, new IngestBatchRequest("2",
            Messages: [s.PendingReplyMessage() with { AuthorSub = LegacySubjects.DeletedAccount, Content = LegacySubjects.RedactedContent }],
            Deliveries: [new LegacyPendingDelivery(s.PendingReply, 1)]));

        AssertChanged(shape, messages: 1, skipped: 1);
        Assert.Null(await LegacyRelayAsync(tenant, s.PendingReply));
        var message = await MessageAsync(tenant, s.PendingReply);
        Assert.NotNull(message!["redacted_at"]);
        Assert.Equal(LegacySubjects.RedactedContent, message["content"]);
    }

    [Fact]
    public async Task A_deleted_accounts_ticket_whose_hold_has_lapsed_arrives_redacted_with_its_words()
    {
        var (tenant, _, _) = await db.NewTenantAsync(state: "provisioning");
        long number = SupportDatabaseFixture.Unique(), note = SupportDatabaseFixture.Unique();
        // Held when the account was deleted (the platform kept its subject and words), the hold since lapsed.
        await IngestAsync(tenant, 1, new IngestBatchRequest("1",
            Tickets: [Ticket(number, LegacySubjects.DeletedAccount) with
                { Subject = "Card charged twice", LegalHoldUntil = T0.AddDays(30), LegalHoldReason = "Chargeback dispute" }],
            Messages: [new LegacyMessage(note, number, "requester", "public", false, false, "Receipt attached.", "web", T0, LegacySubjects.DeletedAccount)]));

        var ticket = await TicketAsync(tenant, number);
        Assert.Equal($"[Deleted User Ticket #{number}]", ticket!["subject"]);
        Assert.NotNull(ticket["redacted_at"]);
        var message = await MessageAsync(tenant, note);
        Assert.Equal(LegacySubjects.RedactedContent, message!["content"]);
        Assert.NotNull(message["redacted_at"]);
        // Nothing left for an erasure job to do.
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM support.support_jobs WHERE tenant_id = @t", ("t", tenant)));
    }

    [Fact]
    public async Task A_reassignment_lands_although_the_old_assignees_erasure_is_pending()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync(state: "provisioning");
        var s = new Sample();
        await IngestAsync(tenant, 1, s.Batch());
        await RequestErasureAsync(tenant, s.StaffSub);

        var newStaff = $"{SupportDatabaseFixture.Unique()}";
        AssertChanged(await IngestAsync(tenant, 2, new IngestBatchRequest("2", Tickets: [s.WebTicketRow() with { AssigneeSub = newStaff }])), tickets: 1);

        Assert.Equal(await IdentityOf(issuer, newStaff), await db.ScalarAsync<Guid?>(
            "SELECT assignee_identity_id FROM support.support_tickets WHERE tenant_id = @t AND number = @n", ("t", tenant), ("n", s.WebTicket)));
    }

    /// <summary>Waits until a session of this database running <paramref name="function"/> is blocked on a lock.</summary>
    private async Task WaitForLockWaitAsync(string function)
    {
        for (var i = 0; i < 200; i++)
        {
            var waiting = await db.ScalarAsync<long>(
                """
                SELECT count(*) FROM pg_stat_activity
                WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE '%' || @f || '%'
                  AND pid <> pg_backend_pid()
                """, ("f", function));
            if (waiting > 0) return;
            await Task.Delay(50);
        }
        Assert.Fail($"No session running {function} came to wait on a lock.");
    }

    // ---- arrangements ----

    private static LegacyCategory Category(long legacyId, string name) =>
        new(legacyId, $"{name} {legacyId}", null, null, true, 0, "normal", true);

    private static LegacyTicket Ticket(long legacyId, string requesterSub) =>
        new(legacyId, null, requesterSub, null, "open", "normal", "Can't sign in", "web", "web", false, T0, T0);

    /// <summary>
    /// One category, a web intake ticket with four messages (a system dossier and an assistant note among them, a masked
    /// staff reply) and a Discord ticket bound to its channel with a Discord message and an undelivered web reply.
    /// </summary>
    private sealed class Sample
    {
        public long Category { get; } = SupportDatabaseFixture.Unique();
        public long WebTicket { get; } = SupportDatabaseFixture.Unique();
        public long DiscordTicket { get; } = SupportDatabaseFixture.Unique();
        public long Message1 { get; } = SupportDatabaseFixture.Unique();
        public long Dossier { get; } = SupportDatabaseFixture.Unique();
        public long AssistantNote { get; } = SupportDatabaseFixture.Unique();
        public long StaffReply { get; } = SupportDatabaseFixture.Unique();
        public long DiscordMessage { get; } = SupportDatabaseFixture.Unique();
        public long PendingReply { get; } = SupportDatabaseFixture.Unique();
        public string RequesterSub { get; } = $"{SupportDatabaseFixture.Unique()}";
        public string StaffSub { get; } = $"{SupportDatabaseFixture.Unique()}";
        public ulong App { get; } = 920_000_000_000_000_000 + (ulong)SupportDatabaseFixture.Unique();
        public ulong Guild { get; } = 930_000_000_000_000_000 + (ulong)SupportDatabaseFixture.Unique();
        public ulong Channel { get; } = 940_000_000_000_000_000 + (ulong)SupportDatabaseFixture.Unique();
        public ulong LogChannel { get; } = 950_000_000_000_000_000 + (ulong)SupportDatabaseFixture.Unique();
        private readonly ulong _discordMessageId = 970_000_000_000_000_000 + (ulong)SupportDatabaseFixture.Unique();

        public LegacyCategory CategoryRow() => new(Category, "Billing", "Payments and refunds", "💳", true, 2, "high", true);

        public LegacyTicket WebTicketRow() =>
            new(WebTicket, Category, RequesterSub, StaffSub, "waiting", "high", "Refund please", "web", "intake", false, T0, T0.AddHours(2),
                Refs: ["filed_report:77"]);

        public LegacyTicket DiscordTicketRow() =>
            new(DiscordTicket, null, RequesterSub, null, "open", "normal", "Can't see my channel", "discord", "discord", true,
                T0.AddMinutes(5), T0.AddHours(4));

        public LegacyMessage FirstMessage() =>
            new(Message1, WebTicket, "requester", "public", false, false, "My card was charged twice.", "web", T0, RequesterSub);

        public LegacyMessage DossierMessage() =>
            new(Dossier, WebTicket, "system", "internal", false, false, "Dossier: two charges on 1 March.", "web", T0.AddMinutes(1));

        public LegacyMessage PendingReplyMessage() =>
            new(PendingReply, DiscordTicket, "staff", "public", false, false, "Following up from the web.", "web", T0.AddHours(4), StaffSub);

        /// <summary>The whole sample; messages deliberately out of time order.</summary>
        public IngestBatchRequest Batch() => new(
            "1",
            Categories: [CategoryRow()],
            Tickets: [WebTicketRow(), DiscordTicketRow()],
            Messages:
            [
                new LegacyMessage(StaffReply, WebTicket, "staff", "public", true, false, "We are on it.", "web", T0.AddHours(1), StaffSub),
                PendingReplyMessage(),
                new LegacyMessage(AssistantNote, WebTicket, "system", "internal", false, true, "Assistant summary: duplicate charge.", "web", T0.AddMinutes(2)),
                FirstMessage(),
                new LegacyMessage(DiscordMessage, DiscordTicket, "requester", "public", false, false, "hi from discord", "discord", T0.AddMinutes(6),
                    RequesterSub, DiscordMessageId: _discordMessageId),
                DossierMessage(),
            ],
            Bindings: [new LegacyBinding(DiscordTicket, App, Guild, Channel, T0.AddMinutes(5))],
            Settings: [new LegacyDiscordSettings(App, new DiscordTicketSettings(Guild, null, LogChannel, null, null, 5, "Welcome!"))],
            Deliveries: [new LegacyPendingDelivery(PendingReply, 2)]);
    }
}
