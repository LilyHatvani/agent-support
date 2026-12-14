using Xunit;

namespace AgentSupport.Core.Tests.Database;

/// <summary>
/// Upload records, seal at send, and erasure against a real PostgreSQL (the schema migrations;
///): the ceiling, the 10-open-records cap per identity, a record usable only by
/// its uploader on its ticket, and an erasure that redacts what today's account deletion redacts, skips a held ticket
/// whole, and completes only once every object is gone and no hold remains.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class SupportUploadAndErasureTests(SupportDatabaseFixture db) : IClassFixture<SupportDatabaseFixture>
{
    private Task<IReadOnlyDictionary<string, object?>?> MintAsync(Guid tenant, Guid uploader, string role = "requester",
        long size = 1024, long? ticketNumber = null) =>
        db.RuntimeRowAsync(
            "SELECT * FROM support.fn_support_mint_upload(@t, @u, @role, 'shot.png', 'image/png', @size, @n)",
            ("t", tenant), ("u", uploader), ("role", role), ("size", size), ("n", ticketNumber));

    private static string Sealed(Guid tenant, Guid ticket, Guid uploadId, long size = 1024) =>
        $$"""[{"uploadId": "{{uploadId}}", "objectKey": "t/{{tenant}}/k/{{ticket}}/{{Guid.NewGuid():N}}", "sizeBytes": {{size}}, "sha256": "{{new string('a', 64)}}"}]""";

    [Fact]
    public async Task An_identity_holds_at_most_ten_open_upload_records_and_a_send_frees_one()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        var person = await db.IdentityAsync(tenant, issuer);
        var (ticket, number) = await db.TicketAsync(tenant, person);

        var uploads = new List<Guid>();
        for (var i = 0; i < 10; i++)
            uploads.Add((Guid)(await MintAsync(tenant, person))!["upload_id"]!);

        var eleventh = await SupportDatabaseFixture.RefusedAsync(() => MintAsync(tenant, person));
        Assert.Equal("SU429", eleventh.SqlState);
        Assert.Equal("upload_limit_reached", eleventh.MessageText);

        // Sending a message consumes one; the next mint fits again.
        var sent = await db.MessageAsync(tenant, number, person, "requester", attachments: Sealed(tenant, ticket, uploads[0]));
        Assert.Equal(1L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_attachments WHERE message_id = @m", ("m", sent["message_id"])));
        Assert.NotNull(await MintAsync(tenant, person));

        // An expired record no longer counts either.
        await db.ExecuteAsync(
            "UPDATE support.support_upload_records SET created_at = NOW() - INTERVAL '2 days', expires_at = NOW() - INTERVAL '1 day' WHERE id = @u",
            ("u", uploads[1]));
        Assert.NotNull(await MintAsync(tenant, person));
    }

    [Fact]
    public async Task A_file_over_the_tenants_ceiling_is_refused_at_mint()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync(ceilingBytes: 1000);
        var person = await db.IdentityAsync(tenant, issuer);

        var refused = await SupportDatabaseFixture.RefusedAsync(() => MintAsync(tenant, person, size: 1001));
        Assert.Equal("SU413", refused.SqlState);
        Assert.Equal("file_too_large", refused.MessageText);
        Assert.NotNull(await MintAsync(tenant, person, size: 1000));
    }

    [Fact]
    public async Task An_upload_record_works_only_for_its_uploader_and_its_own_ticket()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        var owner = await db.IdentityAsync(tenant, issuer);
        var stranger = await db.IdentityAsync(tenant, issuer);
        var (ownerTicket, ownerNumber) = await db.TicketAsync(tenant, owner);
        var (strangerTicket, strangerNumber) = await db.TicketAsync(tenant, stranger);

        // A requester may not mint against someone else's ticket.
        var foreignTicket = await SupportDatabaseFixture.RefusedAsync(() => MintAsync(tenant, stranger, ticketNumber: ownerNumber));
        Assert.Equal("ticket_not_found", foreignTicket.MessageText);

        // The owner's record, bound to the owner's ticket: the stranger can't send it, nor can it go onto another ticket.
        var upload = (Guid)(await MintAsync(tenant, owner, ticketNumber: ownerNumber))!["upload_id"]!;
        var byStranger = await SupportDatabaseFixture.RefusedAsync(() =>
            db.MessageAsync(tenant, strangerNumber, stranger, "requester", attachments: Sealed(tenant, strangerTicket, upload)));
        Assert.Equal("upload_not_found", byStranger.MessageText);

        var ticketless = (Guid)(await MintAsync(tenant, owner))!["upload_id"]!;
        await db.MessageAsync(tenant, ownerNumber, owner, "requester", attachments: Sealed(tenant, ownerTicket, upload));
        var reused = await SupportDatabaseFixture.RefusedAsync(() =>
            db.MessageAsync(tenant, ownerNumber, owner, "requester", attachments: Sealed(tenant, ownerTicket, upload)));
        Assert.Equal("upload_not_found", reused.MessageText);

        // A refused send stores nothing: no message, the record still open.
        var before = await db.ScalarAsync<long>("SELECT count(*) FROM support.support_messages WHERE tenant_id = @t", ("t", tenant));
        var tooBig = await SupportDatabaseFixture.RefusedAsync(() => db.MessageAsync(tenant, ownerNumber, owner, "requester",
            attachments: Sealed(tenant, ownerTicket, ticketless, size: 60L * 1024 * 1024)));
        Assert.Equal("file_too_large", tooBig.MessageText);
        Assert.Equal(before, await db.ScalarAsync<long>("SELECT count(*) FROM support.support_messages WHERE tenant_id = @t", ("t", tenant)));
        Assert.True(await db.RuntimeScalarAsync<bool>(
            "SELECT is_open FROM support.vw_support_upload_records WHERE upload_id = @u", ("t", tenant), ("u", ticketless)));
    }

    [Fact]
    public async Task Erasure_redacts_like_account_deletion_skips_a_held_ticket_whole_and_completes_after_the_hold_and_objects()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        var subject = $"gone-{SupportDatabaseFixture.Unique()}";
        var person = await db.IdentityAsync(tenant, issuer, subject, displayName: "Leaving");
        var other = await db.IdentityAsync(tenant, issuer, displayName: "Stays");

        var (webTicket, web) = await db.TicketAsync(tenant, person);
        var (_, discord) = await db.TicketAsync(tenant, person, origin: "discord", createdVia: "discord");
        await db.RuntimeExecuteAsync("SELECT support.fn_support_bind_transport(@t, @n, 920000000000000555, 900000000000000555, 930000000000000555)",
            ("t", tenant), ("n", discord));
        var (_, others) = await db.TicketAsync(tenant, other);
        var (heldTicket, held) = await db.TicketAsync(tenant, person);
        await db.ExecuteAsync("UPDATE support.support_tickets SET legal_hold_until = NOW() + INTERVAL '30 days', legal_hold_reason = 'billing' WHERE id = @k",
            ("k", heldTicket));

        var upload = (Guid)(await MintAsync(tenant, person, ticketNumber: web))!["upload_id"]!;
        var withFile = Sealed(tenant, webTicket, upload);
        var objectKey = withFile.Split("\"objectKey\": \"")[1].Split('"')[0];
        await db.MessageAsync(tenant, web, person, "requester", content: "my secret", attachments: withFile);
        await db.MessageAsync(tenant, others, person, "participant", content: "commenting elsewhere");
        await db.MessageAsync(tenant, others, other, "requester", content: "their own words");
        await db.MessageAsync(tenant, held, person, "requester", content: "held words");
        var staleUpload = (Guid)(await MintAsync(tenant, person))!["upload_id"]!;

        // The outbox: their message relayed to Discord (delivered), an event addressed to them (pending), and someone
        // else's untouched.
        await db.RuntimeExecuteAsync("SELECT support.fn_support_set_delivery_owner(@t, 'discord', 920000000000000555)", ("t", tenant));
        var theirMessage = (Guid)(await db.MessageAsync(tenant, discord, person, "requester", content: "relayed words", origin: "discord"))["message_id"]!;
        var relayed = (Guid)(await db.RuntimeRowAsync(
            "SELECT * FROM support.fn_support_enqueue_delivery(@t, @n, 'discord_app', 'channel_message', '{\"content\":\"relayed words\"}'::jsonb, 'relay-1', @m)",
            ("t", tenant), ("n", discord), ("m", theirMessage)))!["delivery_id"]!;
        await db.RuntimeRowsAsync("SELECT * FROM support.fn_support_claim_deliveries(@t, 'discord_app', 920000000000000555, 10)", ("t", tenant));
        await db.RuntimeExecuteAsync("SELECT support.fn_support_complete_delivery(@t, @d, 'discord_app', 920000000000000555, 'm1')",
            ("t", tenant), ("d", relayed));
        var addressed = (Guid)(await db.RuntimeRowAsync(
            $$"""SELECT * FROM support.fn_support_enqueue_delivery(@t, @n, 'adapter', 'notification', '{"sub":"{{subject}}"}'::jsonb, 'nt-1', NULL, @r)""",
            ("t", tenant), ("n", web), ("r", person)))!["delivery_id"]!;
        var unrelated = (Guid)(await db.RuntimeRowAsync(
            """SELECT * FROM support.fn_support_enqueue_delivery(@t, @n, 'adapter', 'notification', '{"sub":"other"}'::jsonb, 'nt-2', NULL, @r)""",
            ("t", tenant), ("n", others), ("r", other)))!["delivery_id"]!;

        var job = (Guid)(await db.RuntimeRowAsync("SELECT * FROM support.fn_support_request_erasure(@t, @s, 'platform')",
            ("t", tenant), ("s", subject)))!["job_id"]!;
        var sameJob = await db.RuntimeRowAsync("SELECT * FROM support.fn_support_request_erasure(@t, @s, 'platform')",
            ("t", tenant), ("s", subject));
        Assert.Equal(job, sameJob!["job_id"]);
        Assert.Equal(false, sameJob["created"]);

        var run = await db.RuntimeRowAsync("SELECT * FROM support.fn_support_run_erasure(@t, @j)", ("t", tenant), ("j", job));
        Assert.Equal("pending", run!["job_state"]);
        var pending = (string[])run["pending_object_keys"]!;
        Assert.Contains(objectKey, pending);
        Assert.Contains($"stg/{staleUpload}", pending);
        Assert.Equal(new[] { held }, (long[])run["held_ticket_numbers"]!);

        Assert.Equal($"[Deleted User Ticket #{web}]", await Subject(tenant, web));
        Assert.Equal($"[Redacted Ticket #{discord}]", await Subject(tenant, discord));
        Assert.Equal("A ticket", await Subject(tenant, others));
        Assert.Equal("A ticket", await Subject(tenant, held));
        Assert.Null(await db.ScalarAsync<long?>(
            "SELECT channel_id FROM support.support_transport_bindings WHERE tenant_id = @t AND ticket_id = (SELECT id FROM support.support_tickets WHERE tenant_id = @t AND number = @n)",
            ("t", tenant), ("n", discord)));

        var contents = await db.RuntimeRowsAsync(
            "SELECT number, author_identity_id, content FROM support.vw_support_ticket_messages WHERE tenant_id = @t", ("t", tenant));
        Assert.All(contents.Where(m => (Guid?)m["author_identity_id"] == person && (long)m["number"]! != held),
            m => Assert.Equal("[message deleted - account removed]", m["content"]));
        Assert.Contains(contents, m => (string)m["content"]! == "their own words");
        Assert.Contains(contents, m => (string)m["content"]! == "held words");
        Assert.Equal(0L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_attachments WHERE tenant_id = @t AND uploader_identity_id = @p", ("t", tenant), ("p", person)));

        var deliveries = (await db.RuntimeRowsAsync(
            "SELECT delivery_id, payload::text AS payload, state FROM support.vw_support_deliveries WHERE tenant_id = @t", ("t", tenant)))
            .ToDictionary(d => (Guid)d["delivery_id"]!);
        Assert.Equal("{\"redacted\": true}", deliveries[relayed]["payload"]);
        Assert.Equal("delivered", deliveries[relayed]["state"]);
        Assert.Equal("{\"redacted\": true}", deliveries[addressed]["payload"]);
        Assert.Equal("failed", deliveries[addressed]["state"]);
        Assert.Equal("{\"sub\": \"other\"}", deliveries[unrelated]["payload"]);
        Assert.Equal("pending", deliveries[unrelated]["state"]);
        Assert.Equal(0L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_deliveries WHERE tenant_id = @t AND (payload::text LIKE '%relayed words%' OR payload::text LIKE '%' || @s || '%')",
            ("t", tenant), ("s", subject)));

        // The channel the Discord ticket was bound to survives nowhere: not on the binding, not in any event.
        Assert.Equal(0L, await db.ScalarAsync<long>(
            """
            SELECT count(*) FROM support.support_ticket_events
            WHERE tenant_id = @t AND '930000000000000555' IN (COALESCE(from_value, ''), COALESCE(to_value, ''), COALESCE(note, ''))
            """, ("t", tenant)));

        // A redacted ticket can't be reopened.
        await db.RuntimeExecuteAsync("SELECT * FROM support.fn_support_set_status(@t, @n, NULL, 'system', 'closed')", ("t", tenant), ("n", web));
        var reopen = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
            "SELECT * FROM support.fn_support_reopen(@t, @n, @a, 'try')", ("t", tenant), ("n", web), ("a", other)));
        Assert.Equal("ticket_redacted", reopen.MessageText);

        // Held: the identity stays who it was, the job stays pending even with every object deleted.
        Assert.Equal(subject, await db.ScalarAsync<string>("SELECT subject FROM support.support_identities WHERE id = @p", ("p", person)));
        foreach (var key in pending)
            await db.RuntimeExecuteAsync("SELECT support.fn_support_complete_erasure_target(@t, @j, @k, TRUE)",
                ("t", tenant), ("j", job), ("k", key));
        Assert.Equal("pending", await db.ScalarAsync<string>("SELECT state FROM support.support_jobs WHERE id = @j", ("j", job)));

        // The hold lapses; the daily re-run finishes it.
        await db.ExecuteAsync("UPDATE support.support_tickets SET legal_hold_until = NOW() - INTERVAL '1 minute' WHERE id = @k", ("k", heldTicket));
        var rerun = await db.RuntimeRowAsync("SELECT * FROM support.fn_support_run_erasure(@t, @j)", ("t", tenant), ("j", job));
        Assert.Equal("completed", rerun!["job_state"]);
        Assert.Equal($"[Deleted User Ticket #{held}]", await Subject(tenant, held));
        var erased = await db.RuntimeRowAsync(
            "SELECT subject, display_name, is_erased FROM support.vw_support_identities WHERE identity_id = @p", ("p", person));
        Assert.Equal($"erased:{person}", erased!["subject"]);
        Assert.Null(erased["display_name"]);
        Assert.Equal(true, erased["is_erased"]);
        Assert.Equal("Stays", await db.ScalarAsync<string>("SELECT display_name FROM support.support_identities WHERE id = @p", ("p", other)));
    }

    [Fact]
    public async Task Erasure_fails_what_a_redacted_tickets_outbox_still_had_waiting_but_keeps_a_held_ones_and_delivered_words()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        var subject = $"sub-{SupportDatabaseFixture.Unique()}";
        var person = await db.IdentityAsync(tenant, issuer, subject);
        var staff = await db.IdentityAsync(tenant, issuer);
        var app = 920_000_000_000_000_000 + SupportDatabaseFixture.Unique();
        await db.RuntimeExecuteAsync("SELECT support.fn_support_set_delivery_owner(@t, 'discord', @a)", ("t", tenant), ("a", app));

        // Two Discord-bound tickets the person opened; one is under a legal hold.
        var (_, bound) = await db.TicketAsync(tenant, person);
        var (heldTicket, held) = await db.TicketAsync(tenant, person);
        foreach (var number in new[] { bound, held })
            await db.RuntimeExecuteAsync("SELECT support.fn_support_bind_transport(@t, @n, @a, @g, @c)",
                ("t", tenant), ("n", number), ("a", app), ("g", 930_000_000_000_000_000 + SupportDatabaseFixture.Unique()),
                ("c", 940_000_000_000_000_000 + SupportDatabaseFixture.Unique()));
        await db.ExecuteAsync("UPDATE support.support_tickets SET legal_hold_until = NOW() + INTERVAL '30 days', legal_hold_reason = 'billing' WHERE id = @k",
            ("k", heldTicket));

        async Task<Guid> RelayAsync(long number, string words, string key)
        {
            var added = await db.MessageAsync(tenant, number, staff, "staff", content: words);
            return (Guid)(await db.RuntimeRowAsync(
                "SELECT * FROM support.fn_support_enqueue_delivery(@t, @n, 'discord_app', 'channel_message', @p::jsonb, @k, @m)",
                ("t", tenant), ("n", number), ("p", $$"""{"content": "{{words}}"}"""), ("k", key),
                ("m", (Guid)added["message_id"]!)))!["delivery_id"]!;
        }

        // A staff reply already relayed (delivered), then a staff reply on each ticket still waiting for the bot.
        var delivered = await RelayAsync(bound, "earlier staff words", $"dc-{SupportDatabaseFixture.Unique()}");
        await db.RuntimeRowsAsync("SELECT * FROM support.fn_support_claim_deliveries(@t, 'discord_app', @a, 10)", ("t", tenant), ("a", app));
        await db.RuntimeExecuteAsync("SELECT support.fn_support_complete_delivery(@t, @d, 'discord_app', @a, 'm1')",
            ("t", tenant), ("d", delivered), ("a", app));
        // A relay the bot holds right now (claimed, in flight).
        var inFlight = await RelayAsync(bound, "staff words in flight", $"dc-{SupportDatabaseFixture.Unique()}");
        await db.RuntimeRowsAsync("SELECT * FROM support.fn_support_claim_deliveries(@t, 'discord_app', @a, 10)", ("t", tenant), ("a", app));
        var waiting = await RelayAsync(bound, "staff words", $"dc-{SupportDatabaseFixture.Unique()}");
        var heldWaiting = await RelayAsync(held, "held staff words", $"dc-{SupportDatabaseFixture.Unique()}");
        // A staff event (the adapter's): ids and a status, no words.
        var staffEvent = (Guid)(await db.RuntimeRowAsync(
            """SELECT * FROM support.fn_support_enqueue_delivery(@t, @n, 'adapter', 'staff_event', '{"kind": "ticket_status", "number": 1}'::jsonb, @k)""",
            ("t", tenant), ("n", bound), ("k", $"se-{SupportDatabaseFixture.Unique()}")))!["delivery_id"]!;

        var job = (Guid)(await db.RuntimeRowAsync("SELECT * FROM support.fn_support_request_erasure(@t, @s, 'platform')",
            ("t", tenant), ("s", subject)))!["job_id"]!;
        Assert.Equal(new[] { held }, (long[])(await db.RuntimeRowAsync(
            "SELECT * FROM support.fn_support_run_erasure(@t, @j)", ("t", tenant), ("j", job)))!["held_ticket_numbers"]!);

        var deliveries = (await db.RuntimeRowsAsync(
            "SELECT delivery_id, payload::text AS payload, state, last_error FROM support.vw_support_deliveries WHERE tenant_id = @t", ("t", tenant)))
            .ToDictionary(d => (Guid)d["delivery_id"]!);
        // The redacted ticket's waiting relay of someone else's reply never posts.
        Assert.Equal("""{"redacted": true}""", deliveries[waiting]["payload"]);
        Assert.Equal("failed", deliveries[waiting]["state"]);
        Assert.Equal("erased", deliveries[waiting]["last_error"]);
        // Other people's words are kept: the delivered copy of the staff reply stays.
        Assert.Equal("""{"content": "earlier staff words"}""", deliveries[delivered]["payload"]);
        Assert.Equal("delivered", deliveries[delivered]["state"]);
        // The held ticket is skipped whole.
        Assert.Equal("""{"content": "held staff words"}""", deliveries[heldWaiting]["payload"]);
        Assert.Equal("pending", deliveries[heldWaiting]["state"]);
        // A staff event stays: no words, nothing to scrub.
        Assert.Equal("pending", deliveries[staffEvent]["state"]);
        Assert.Equal("""{"kind": "ticket_status", "number": 1}""", deliveries[staffEvent]["payload"]);

        Assert.Equal("claimed", deliveries[inFlight]["state"]);

        // The hold lapses; the re-run redacts the formerly held ticket and fails its waiting relay.
        await db.ExecuteAsync("UPDATE support.support_tickets SET legal_hold_until = NOW() - INTERVAL '1 minute' WHERE id = @k", ("k", heldTicket));
        await db.RuntimeRowAsync("SELECT * FROM support.fn_support_run_erasure(@t, @j)", ("t", tenant), ("j", job));
        var lapsed = await db.RuntimeRowAsync(
            "SELECT payload::text AS payload, state, last_error FROM support.vw_support_deliveries WHERE tenant_id = @t AND delivery_id = @d",
            ("t", tenant), ("d", heldWaiting));
        Assert.Equal("failed", lapsed!["state"]);
        Assert.Equal("erased", lapsed["last_error"]);
        Assert.Equal("""{"redacted": true}""", lapsed["payload"]);

        // The relay in flight stayed the bot's; once its lease runs out the next claim hands it back, on a ticket whose
        // channel is gone, so the bot's claim route fails it as unbound (BotRoutes.Claim, which this mirrors).
        await db.ExecuteAsync("UPDATE support.support_deliveries SET claimed_until = NOW() - INTERVAL '1 second' WHERE id = @d", ("d", inFlight));
        var reclaimed = await db.RuntimeRowsAsync("SELECT * FROM support.fn_support_claim_deliveries(@t, 'discord_app', @a, 10)", ("t", tenant), ("a", app));
        Assert.Equal(inFlight, (Guid)Assert.Single(reclaimed)["delivery_id"]!);
        Assert.Equal(0L, await db.RuntimeScalarAsync<long>(
            "SELECT count(*) FROM support.vw_support_transport_bindings WHERE tenant_id = @t AND number = @n AND is_live", ("t", tenant), ("n", bound)));
        Assert.Equal("failed", await db.RuntimeScalarAsync<string>(
            "SELECT support.fn_support_fail_delivery(@t, @d, 'discord_app', @a, 'unbound', FALSE)", ("t", tenant), ("d", inFlight), ("a", app)));
    }

    private Task<string?> Subject(Guid tenant, long number) =>
        db.ScalarAsync<string>("SELECT subject FROM support.support_tickets WHERE tenant_id = @t AND number = @n",
            ("t", tenant), ("n", number));
}
