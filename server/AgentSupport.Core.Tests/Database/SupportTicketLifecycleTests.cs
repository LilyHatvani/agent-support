using Npgsql;
using Xunit;

namespace AgentSupport.Core.Tests.Database;

/// <summary>
/// Tickets, messages, the status machine, events and the outbox against a real PostgreSQL
/// (the schema migrations):
/// idempotent create and send, a requester confined to their own ticket, today's automatic transitions, the reopen
/// paths, the append-only event guard, and the outbox refusing an internal note to Discord and to anyone but its owner.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class SupportTicketLifecycleTests(SupportDatabaseFixture db) : IClassFixture<SupportDatabaseFixture>
{
    private async Task<(Guid Tenant, Guid Requester, Guid Staff)> WorldAsync()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        return (tenant, await db.IdentityAsync(tenant, issuer, displayName: "Requester"),
                await db.IdentityAsync(tenant, issuer, displayName: "Staff"));
    }

    [Fact]
    public async Task The_same_client_request_id_returns_the_same_ticket_and_creates_nothing_more()
    {
        var (tenant, requester, _) = await WorldAsync();

        var first = await db.TicketAsync(tenant, requester, clientRequestId: "req-1");
        var repeat = await db.TicketAsync(tenant, requester, clientRequestId: "req-1");

        Assert.Equal(first, repeat);
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM support.support_tickets WHERE tenant_id = @t", ("t", tenant)));
        Assert.Equal(1L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_ticket_events WHERE ticket_id = @k AND kind = 'created'", ("k", first.Id)));
    }

    [Fact]
    public async Task A_requester_cannot_write_on_someone_elses_ticket_and_gets_the_uniform_not_found()
    {
        var (tenant, owner, staff) = await WorldAsync();
        var (_, number) = await db.TicketAsync(tenant, owner);

        var refused = await SupportDatabaseFixture.RefusedAsync(() =>
            db.MessageAsync(tenant, number, staff, "requester", content: "not mine"));
        Assert.Equal("SU404", refused.SqlState);
        Assert.Equal("ticket_not_found", refused.MessageText);

        var close = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
            "SELECT * FROM support.fn_support_set_status(@t, @n, @a, 'requester', 'closed')",
            ("t", tenant), ("n", number), ("a", staff)));
        Assert.Equal("ticket_not_found", close.MessageText);
        Assert.Equal("open", await db.StatusAsync(tenant, number));
    }

    [Fact]
    public async Task Staff_replies_and_requester_replies_move_status_as_today_and_an_internal_note_moves_nothing()
    {
        var (tenant, requester, staff) = await WorldAsync();

        var (_, a) = await db.TicketAsync(tenant, requester);
        var note = await db.MessageAsync(tenant, a, staff, "staff", visibility: "internal");
        Assert.Equal(false, note["status_changed"]);
        Assert.Equal("open", await db.StatusAsync(tenant, a));

        var waiting = await db.MessageAsync(tenant, a, staff, "staff", setWaiting: true);
        Assert.Equal("waiting", waiting["ticket_status"]);

        // Requester answers a waiting, unassigned ticket: back to open.
        var back = await db.MessageAsync(tenant, a, requester, "requester");
        Assert.Equal("open", back["ticket_status"]);

        // Staff public reply without "set waiting" on an open ticket: in_progress.
        var (_, b) = await db.TicketAsync(tenant, requester);
        var reply = await db.MessageAsync(tenant, b, staff, "staff", setWaiting: false);
        Assert.Equal("in_progress", reply["ticket_status"]);

        // Assigned, waiting, the requester answers: in_progress.
        await db.RuntimeExecuteAsync("SELECT * FROM support.fn_support_set_status(@t, @n, @a, 'staff', 'waiting')",
            ("t", tenant), ("n", b), ("a", staff));
        await db.RuntimeExecuteAsync("SELECT * FROM support.fn_support_assign(@t, @n, @a, @a)",
            ("t", tenant), ("n", b), ("a", staff));
        var answered = await db.MessageAsync(tenant, b, requester, "requester");
        Assert.Equal("in_progress", answered["ticket_status"]);

        var events = await db.RuntimeRowsAsync(
            "SELECT kind, audience, from_value, to_value FROM support.vw_support_ticket_events WHERE tenant_id = @t AND number = @n ORDER BY event_id",
            ("t", tenant), ("n", a));
        Assert.Equal(new[] { "created", "status", "status" }, events.Select(e => (string)e["kind"]!).ToArray());
        Assert.All(events, e => Assert.Equal("requester", e["audience"]));
        Assert.Equal("waiting", events[1]["to_value"]);
    }

    [Fact]
    public async Task A_repeated_send_returns_the_stored_message_once()
    {
        var (tenant, requester, _) = await WorldAsync();
        var (ticket, number) = await db.TicketAsync(tenant, requester);

        var first = await db.MessageAsync(tenant, number, requester, "requester", clientMessageId: "cm-1");
        var repeat = await db.MessageAsync(tenant, number, requester, "requester", clientMessageId: "cm-1", content: "changed");

        Assert.Equal(false, first["duplicate"]);
        Assert.Equal(true, repeat["duplicate"]);
        Assert.Equal(first["message_id"], repeat["message_id"]);
        Assert.Equal("hello", await db.ScalarAsync<string>(
            "SELECT string_agg(content, '|') FROM support.support_messages WHERE ticket_id = @k", ("k", ticket)));
    }

    [Fact]
    public async Task A_manual_staff_move_outside_the_machine_is_refused()
    {
        var (tenant, requester, staff) = await WorldAsync();
        var (_, number) = await db.TicketAsync(tenant, requester);

        var refused = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
            "SELECT * FROM support.fn_support_set_status(@t, @n, @a, 'staff', 'waiting')",
            ("t", tenant), ("n", number), ("a", staff)));
        Assert.Equal("SU409", refused.SqlState);
        Assert.Equal("transition_not_allowed", refused.MessageText);
    }

    [Fact]
    public async Task A_closed_ticket_takes_no_reply_one_reopen_request_and_a_staff_reopen_with_a_note()
    {
        var (tenant, requester, staff) = await WorldAsync();
        var (_, number) = await db.TicketAsync(tenant, requester);
        await db.RuntimeExecuteAsync("SELECT * FROM support.fn_support_set_status(@t, @n, @a, 'requester', 'closed')",
            ("t", tenant), ("n", number), ("a", requester));

        var reply = await SupportDatabaseFixture.RefusedAsync(() => db.MessageAsync(tenant, number, requester, "requester"));
        Assert.Equal("ticket_closed", reply.MessageText);
        // Staff can still leave an internal note on it.
        await db.MessageAsync(tenant, number, staff, "staff", visibility: "internal");

        await db.RuntimeExecuteAsync("SELECT support.fn_support_request_reopen(@t, @n, @a, 'please')",
            ("t", tenant), ("n", number), ("a", requester));
        var again = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
            "SELECT support.fn_support_request_reopen(@t, @n, @a, 'please')", ("t", tenant), ("n", number), ("a", requester)));
        Assert.Equal("reopen_already_requested", again.MessageText);

        var noNote = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
            "SELECT * FROM support.fn_support_reopen(@t, @n, @a, '  ')", ("t", tenant), ("n", number), ("a", staff)));
        Assert.Equal("SU422", noNote.SqlState);
        Assert.Equal("note_required", noNote.MessageText);

        await db.RuntimeExecuteAsync("SELECT * FROM support.fn_support_reopen(@t, @n, @a, 'Looking again')",
            ("t", tenant), ("n", number), ("a", staff));
        var reopened = await db.RuntimeRowAsync(
            "SELECT status, closed_at, reopen_requested FROM support.vw_support_tickets WHERE tenant_id = @t AND number = @n",
            ("t", tenant), ("n", number));
        Assert.Equal("open", reopened!["status"]);
        Assert.Null(reopened["closed_at"]);
        Assert.Equal(false, reopened["reopen_requested"]);

        var notClosed = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
            "SELECT * FROM support.fn_support_reopen(@t, @n, @a, 'again')", ("t", tenant), ("n", number), ("a", staff)));
        Assert.Equal("ticket_not_closed", notClosed.MessageText);
    }

    [Fact]
    public async Task Events_refuse_every_change_but_a_note_redaction_and_are_never_deleted_on_an_active_tenant()
    {
        var (tenant, requester, _) = await WorldAsync();
        var (ticket, _) = await db.TicketAsync(tenant, requester);
        var eventId = await db.ScalarAsync<long>(
            "SELECT id FROM support.support_ticket_events WHERE ticket_id = @k AND kind = 'created'", ("k", ticket));

        // Even the server login: the guard is a trigger, not a grant.
        foreach (var sql in new[]
                 {
                     "UPDATE support.support_ticket_events SET to_value = 'closed' WHERE id = @e",
                     "UPDATE support.support_ticket_events SET note = 'rewritten history' WHERE id = @e",
                     "DELETE FROM support.support_ticket_events WHERE id = @e",
                 })
        {
            var refused = await SupportDatabaseFixture.RefusedAsync(() => db.ExecuteAsync(sql, ("e", eventId)));
            Assert.Equal("SU500", refused.SqlState);
            Assert.Equal("events_append_only", refused.MessageText);
        }
        var truncate = await SupportDatabaseFixture.RefusedAsync(() => db.ExecuteAsync("TRUNCATE support.support_ticket_events CASCADE"));
        Assert.Equal("events_append_only", truncate.MessageText);

        // The one change erasure makes.
        await db.ExecuteAsync("UPDATE support.support_ticket_events SET note = '[note deleted - account removed]' WHERE id = @e", ("e", eventId));
        Assert.Equal("[note deleted - account removed]", await db.ScalarAsync<string>(
            "SELECT note FROM support.support_ticket_events WHERE id = @e", ("e", eventId)));
        Assert.Equal("open", await db.ScalarAsync<string>(
            "SELECT to_value FROM support.support_ticket_events WHERE id = @e", ("e", eventId)));
    }

    [Fact]
    public async Task An_internal_note_never_reaches_the_relay_and_only_the_delivery_owner_can_claim()
    {
        var (tenant, requester, staff) = await WorldAsync();
        var (_, number) = await db.TicketAsync(tenant, requester);
        var internalNote = (Guid)(await db.MessageAsync(tenant, number, staff, "staff", visibility: "internal"))["message_id"]!;
        var publicReply = (Guid)(await db.MessageAsync(tenant, number, staff, "staff", setWaiting: true))["message_id"]!;
        const long ownerApp = 920_000_000_000_000_777;
        await db.RuntimeExecuteAsync("SELECT support.fn_support_set_delivery_owner(@t, 'discord', @a)", ("t", tenant), ("a", ownerApp));

        foreach (var (owner, kind) in new[] { ("discord_app", "channel_message"), ("adapter", "user_event"), ("adapter", "notification") })
        {
            var refused = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
                "SELECT * FROM support.fn_support_enqueue_delivery(@t, @n, @o, @k, '{}'::jsonb, @key, @m, @rcp)",
                ("t", tenant), ("n", number), ("o", owner), ("k", kind), ("key", $"{kind}:{internalNote}"), ("m", internalNote),
                ("rcp", kind == "channel_message" ? null : requester)));
            Assert.Equal("SU422", refused.SqlState);
            Assert.Equal("message_internal", refused.MessageText);
        }

        var enqueued = await db.RuntimeRowAsync(
            "SELECT * FROM support.fn_support_enqueue_delivery(@t, @n, 'discord_app', 'channel_message', '{\"content\":\"hi\"}'::jsonb, @key, @m)",
            ("t", tenant), ("n", number), ("key", $"msg:{publicReply}"), ("m", publicReply));
        Assert.Equal(true, enqueued!["created"]);
        var repeat = await db.RuntimeRowAsync(
            "SELECT * FROM support.fn_support_enqueue_delivery(@t, @n, 'discord_app', 'channel_message', '{}'::jsonb, @key, @m)",
            ("t", tenant), ("n", number), ("key", $"msg:{publicReply}"), ("m", publicReply));
        Assert.Equal(false, repeat!["created"]);
        Assert.Equal(enqueued["delivery_id"], repeat["delivery_id"]);

        var stranger = await db.RuntimeRowsAsync("SELECT * FROM support.fn_support_claim_deliveries(@t, 'discord_app', @a, 10)",
            ("t", tenant), ("a", ownerApp + 1));
        Assert.Empty(stranger);

        var claimed = await db.RuntimeRowsAsync("SELECT * FROM support.fn_support_claim_deliveries(@t, 'discord_app', @a, 10)",
            ("t", tenant), ("a", ownerApp));
        Assert.Single(claimed);
        Assert.Equal(publicReply, claimed[0]["message_id"]);
        Assert.Equal(number, claimed[0]["number"]);

        // Leased: a second claim finds nothing until the lease runs out.
        Assert.Empty(await db.RuntimeRowsAsync("SELECT * FROM support.fn_support_claim_deliveries(@t, 'discord_app', @a, 10)",
            ("t", tenant), ("a", ownerApp)));

        Assert.True(await db.RuntimeScalarAsync<bool>(
            "SELECT support.fn_support_complete_delivery(@t, @d, 'discord_app', @a, '940000000000000999')",
            ("t", tenant), ("d", claimed[0]["delivery_id"]), ("a", ownerApp)));
        Assert.False(await db.RuntimeScalarAsync<bool>(
            "SELECT support.fn_support_complete_delivery(@t, @d, 'discord_app', @a, '940000000000000999')",
            ("t", tenant), ("d", claimed[0]["delivery_id"]), ("a", ownerApp)));

        var transfer = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
            "SELECT support.fn_support_set_delivery_owner(@t, 'discord', @a)", ("t", tenant), ("a", ownerApp + 1)));
        Assert.Equal("delivery_owner_fixed", transfer.MessageText);

        // The internal-message check can't be skipped by leaving the message out, nor a recipient omitted or invented.
        foreach (var (kind, message, recipient) in new (string, Guid?, Guid?)[]
                 {
                     ("channel_message", null, null),
                     ("user_event", publicReply, null),
                     ("staff_event", null, requester),
                 })
        {
            var invalid = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
                "SELECT * FROM support.fn_support_enqueue_delivery(@t, @n, @o, @k, '{}'::jsonb, @key, @m, @rcp)",
                ("t", tenant), ("n", number), ("o", kind == "channel_message" ? "discord_app" : "adapter"), ("k", kind),
                ("key", $"invalid:{kind}"), ("m", message), ("rcp", recipient)));
            Assert.Equal("SU422", invalid.SqlState);
            Assert.Equal("delivery_invalid", invalid.MessageText);
        }
    }

    [Fact]
    public async Task A_malformed_attachment_list_is_the_callers_422_not_a_cast_error()
    {
        var (tenant, requester, _) = await WorldAsync();
        var (_, number) = await db.TicketAsync(tenant, requester);
        foreach (var attachments in new[]
                 {
                     """[{"uploadId": "not-a-uuid", "objectKey": "k", "sizeBytes": 1, "sha256": "a"}]""",
                     """[{"uploadId": "00000000-0000-4000-8000-000000000000", "objectKey": "k", "sizeBytes": "big", "sha256": "a"}]""",
                     """[{"uploadId": "00000000-0000-4000-8000-000000000000", "objectKey": "k", "sizeBytes": 1e30, "sha256": "a"}]""",
                     """["just a string"]""",
                     """{"not": "an array"}""",
                 })
        {
            var refused = await SupportDatabaseFixture.RefusedAsync(() =>
                db.MessageAsync(tenant, number, requester, "requester", attachments: attachments));
            Assert.Equal("SU422", refused.SqlState);
            Assert.Equal("attachments_invalid", refused.MessageText);
        }
    }

    [Fact]
    public async Task A_file_key_carries_no_name_and_must_sit_under_its_own_tenant_and_ticket()
    {
        var (tenant, requester, _) = await WorldAsync();
        var (ticket, number) = await db.TicketAsync(tenant, requester);
        var message = (Guid)(await db.MessageAsync(tenant, number, requester, "requester"))["message_id"]!;

        foreach (var key in new[]
                 {
                     $"t/{tenant}/k/{ticket}/screenshot.png",           // a file name
                     $"t/{Guid.NewGuid()}/k/{ticket}/AbCdEfGhIjKlMnOp", // another tenant's prefix
                     $"t/{tenant}/k/{Guid.NewGuid()}/AbCdEfGhIjKlMnOp", // another ticket's prefix
                 })
        {
            var refused = await SupportDatabaseFixture.RefusedAsync(() => db.ExecuteAsync(
                """
                INSERT INTO support.support_attachments (tenant_id, ticket_id, message_id, uploader_identity_id, object_key,
                    file_name, size_bytes, content_type, source, sha256)
                VALUES (@t, @k, @m, @u, @key, 'f', 1, 'image/png', 'web', repeat('a', 64))
                """, ("t", tenant), ("k", ticket), ("m", message), ("u", requester), ("key", key)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, refused.SqlState);
        }
    }
}
