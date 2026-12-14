using Xunit;

namespace AgentSupport.Core.Tests.Database;

/// <summary>
/// The rest of the support writes against a real PostgreSQL (the schema migrations):
/// categories, priority and category moves, unassign, declining a reopen request, unbinding a channel, the adapter
/// side of the outbox and its retry backoff, Discord settings' three-state upsert, a captured Discord file, the upload
/// sweep, and wiping a provisioning tenant while an active tenant's history stays.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class SupportOperationsTests(SupportDatabaseFixture db) : IClassFixture<SupportDatabaseFixture>
{
    private async Task<(Guid Tenant, Guid Requester, Guid Staff)> WorldAsync(string state = "active")
    {
        var (tenant, _, issuer) = await db.NewTenantAsync(state: state);
        return (tenant, await db.IdentityAsync(tenant, issuer), await db.IdentityAsync(tenant, issuer));
    }

    [Fact]
    public async Task Categories_are_created_renamed_cleared_and_deactivated_and_a_ticket_moves_between_them()
    {
        var (tenant, requester, staff) = await WorldAsync();
        var billing = await db.RuntimeScalarAsync<Guid>(
            "SELECT support.fn_support_create_category(@t, 'Billing', 'Money', '💳', 1, 'high', TRUE)", ("t", tenant));
        var taken = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
            "SELECT support.fn_support_create_category(@t, 'Billing')", ("t", tenant)));
        Assert.Equal("category_name_taken", taken.MessageText);
        var badPriority = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
            "SELECT support.fn_support_create_category(@t, 'Other', NULL, NULL, 0, 'whenever')", ("t", tenant)));
        Assert.Equal("category_invalid", badPriority.MessageText);

        // NULL keeps, '' clears.
        await db.RuntimeExecuteAsync("SELECT support.fn_support_update_category(@t, @c, p_name => 'Billing & passes', p_emoji => '')",
            ("t", tenant), ("c", billing));
        var updated = await db.RuntimeRowAsync("SELECT * FROM support.vw_support_categories WHERE category_id = @c", ("t", tenant), ("c", billing));
        Assert.Equal("Billing & passes", updated!["name"]);
        Assert.Null(updated["emoji"]);
        Assert.Equal("Money", updated["description"]);
        Assert.Equal("high", updated["default_priority"]);

        // A ticket filed in it takes its default priority; staff move it out (NULL) and the move is a staff event.
        var created = await db.RuntimeRowAsync(
            "SELECT * FROM support.fn_support_create_ticket(@t, @r, 'Refund', 'web', 'web', p_category_id => @c)",
            ("t", tenant), ("r", requester), ("c", billing));
        var number = (long)created!["number"]!;
        Assert.Equal("high", await db.ScalarAsync<string>(
            "SELECT priority FROM support.support_tickets WHERE tenant_id = @t AND number = @n", ("t", tenant), ("n", number)));
        var moved = await db.RuntimeRowAsync("SELECT * FROM support.fn_support_set_category(@t, @n, @a, NULL)",
            ("t", tenant), ("n", number), ("a", staff));
        Assert.Equal(true, moved!["changed"]);
        Assert.Null(moved["category_id"]);

        Assert.True(await db.RuntimeScalarAsync<bool>("SELECT support.fn_support_deactivate_category(@t, @c)", ("t", tenant), ("c", billing)));
        Assert.False(await db.RuntimeScalarAsync<bool>("SELECT support.fn_support_deactivate_category(@t, @c)", ("t", tenant), ("c", billing)));
        var inactive = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
            "SELECT * FROM support.fn_support_set_category(@t, @n, @a, @c)", ("t", tenant), ("n", number), ("a", staff), ("c", billing)));
        Assert.Equal("category_inactive", inactive.MessageText);
        var fileThere = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
            "SELECT * FROM support.fn_support_create_ticket(@t, @r, 'Again', 'web', 'web', p_category_id => @c)",
            ("t", tenant), ("r", requester), ("c", billing)));
        Assert.Equal("category_inactive", fileThere.MessageText);

        var events = await db.RuntimeRowsAsync(
            "SELECT kind, audience FROM support.vw_support_ticket_events WHERE tenant_id = @t AND number = @n AND kind = 'category'",
            ("t", tenant), ("n", number));
        Assert.Equal("staff", Assert.Single(events)["audience"]);
    }

    [Fact]
    public async Task A_category_closed_to_intake_takes_staff_tickets_but_no_requester_filing()
    {
        var (tenant, requester, staff) = await WorldAsync();
        var reports = await db.RuntimeScalarAsync<Guid>(
            "SELECT support.fn_support_create_category(@t, 'Bug Report', p_accepts_intake => FALSE)", ("t", tenant));

        foreach (var via in new[] { "web", "discord", "intake" })
        {
            var refused = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
                "SELECT * FROM support.fn_support_create_ticket(@t, @r, 'Bug', 'web', @v, p_category_id => @c)",
                ("t", tenant), ("r", requester), ("v", via), ("c", reports)));
            Assert.Equal("category_closed_to_intake", refused.MessageText);
        }
        Assert.NotNull(await db.RuntimeRowAsync(
            "SELECT * FROM support.fn_support_create_ticket(@t, @r, 'Bug', 'web', 'staff', p_actor_identity_id => @s, p_category_id => @c)",
            ("t", tenant), ("r", requester), ("s", staff), ("c", reports)));
    }

    [Fact]
    public async Task Priority_unassign_and_a_declined_reopen_request_each_record_what_changed()
    {
        var (tenant, requester, staff) = await WorldAsync();
        var (_, number) = await db.TicketAsync(tenant, requester);

        var urgent = await db.RuntimeRowAsync("SELECT * FROM support.fn_support_set_priority(@t, @n, @a, 'urgent')",
            ("t", tenant), ("n", number), ("a", staff));
        Assert.Equal(true, urgent!["changed"]);
        var same = await db.RuntimeRowAsync("SELECT * FROM support.fn_support_set_priority(@t, @n, @a, 'urgent')",
            ("t", tenant), ("n", number), ("a", staff));
        Assert.Equal(false, same!["changed"]);
        var bad = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
            "SELECT * FROM support.fn_support_set_priority(@t, @n, @a, 'asap')", ("t", tenant), ("n", number), ("a", staff)));
        Assert.Equal("priority_invalid", bad.MessageText);

        var assigned = await db.RuntimeRowAsync("SELECT * FROM support.fn_support_assign(@t, @n, @a, @a)",
            ("t", tenant), ("n", number), ("a", staff));
        Assert.Equal("in_progress", assigned!["ticket_status"]);
        var unassigned = await db.RuntimeRowAsync("SELECT * FROM support.fn_support_assign(@t, @n, @a, NULL)",
            ("t", tenant), ("n", number), ("a", staff));
        Assert.Null(unassigned!["assignee_identity_id"]);
        Assert.Equal("in_progress", unassigned["ticket_status"]);

        var notRequested = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
            "SELECT support.fn_support_decline_reopen(@t, @n, @a, 'no')", ("t", tenant), ("n", number), ("a", staff)));
        Assert.Equal("reopen_not_requested", notRequested.MessageText);

        await db.RuntimeExecuteAsync("SELECT * FROM support.fn_support_set_status(@t, @n, @a, 'staff', 'closed')",
            ("t", tenant), ("n", number), ("a", staff));
        var closedAssign = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
            "SELECT * FROM support.fn_support_assign(@t, @n, @a, @a)", ("t", tenant), ("n", number), ("a", staff)));
        Assert.Equal("ticket_closed", closedAssign.MessageText);
        await db.RuntimeExecuteAsync("SELECT support.fn_support_request_reopen(@t, @n, @a)", ("t", tenant), ("n", number), ("a", requester));
        Assert.True(await db.RuntimeScalarAsync<bool>("SELECT support.fn_support_decline_reopen(@t, @n, @a, 'It was sent')",
            ("t", tenant), ("n", number), ("a", staff)));
        Assert.False(await db.RuntimeScalarAsync<bool>(
            "SELECT reopen_requested FROM support.vw_support_tickets WHERE tenant_id = @t AND number = @n", ("t", tenant), ("n", number)));

        var kinds = (await db.RuntimeRowsAsync(
            "SELECT kind FROM support.vw_support_ticket_events WHERE tenant_id = @t AND number = @n ORDER BY event_id",
            ("t", tenant), ("n", number))).Select(e => (string)e["kind"]!).ToArray();
        Assert.Equal(new[] { "created", "priority", "assigned", "status", "assigned", "status", "reopen_requested", "reopen_declined" }, kinds);
    }

    [Fact]
    public async Task A_channel_binds_once_unbinds_once_and_its_captured_file_is_recorded_once()
    {
        var (tenant, requester, _) = await WorldAsync();
        var (_, number) = await db.TicketAsync(tenant, requester);
        var (_, second) = await db.TicketAsync(tenant, requester);
        var channel = 930_000_000_000_000_000 + SupportDatabaseFixture.Unique();

        await db.RuntimeExecuteAsync("SELECT support.fn_support_bind_transport(@t, @n, 920000000000000001, 900000000000000001, @c)",
            ("t", tenant), ("n", number), ("c", channel));
        var sameChannel = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
            "SELECT support.fn_support_bind_transport(@t, @n, 920000000000000001, 900000000000000001, @c)",
            ("t", tenant), ("n", second), ("c", channel)));
        Assert.Equal("channel_already_bound", sameChannel.MessageText);
        Assert.True(await db.ScalarAsync<bool>(
            "SELECT discord_tainted FROM support.support_tickets WHERE tenant_id = @t AND number = @n", ("t", tenant), ("n", number)));

        // A captured Discord message and its file, twice: one row.
        var discordMessage = 940_000_000_000_000_000 + SupportDatabaseFixture.Unique();
        var captured = await db.MessageAsync(tenant, number, requester, "requester", origin: "discord", discordMessageId: discordMessage);
        var ticketId = await db.ScalarAsync<Guid>("SELECT id FROM support.support_tickets WHERE tenant_id = @t AND number = @n",
            ("t", tenant), ("n", number));
        var key = $"t/{tenant}/k/{ticketId}/{Guid.NewGuid():N}";
        var attachmentId = 950_000_000_000_000_000 + SupportDatabaseFixture.Unique();
        for (var i = 0; i < 2; i++)
        {
            var row = await db.RuntimeRowAsync(
                "SELECT * FROM support.fn_support_add_discord_attachment(@t, @m, @key, 'log.txt', 12, 'text/plain', @a, @sha)",
                ("t", tenant), ("m", discordMessage), ("key", key), ("a", attachmentId), ("sha", new string('d', 64)));
            Assert.Equal(i == 1, row!["duplicate"]);
        }
        var file = await db.RuntimeRowAsync("SELECT * FROM support.vw_support_attachments WHERE discord_attachment_id = @a", ("t", tenant), ("a", attachmentId));
        Assert.Equal(captured["message_id"], file!["message_id"]);
        Assert.Equal("discord", file["source"]);
        Assert.Equal("public", file["message_visibility"]);

        Assert.True(await db.RuntimeScalarAsync<bool>("SELECT support.fn_support_unbind_transport(@t, @n, 'channel deleted')",
            ("t", tenant), ("n", number)));
        Assert.False(await db.RuntimeScalarAsync<bool>("SELECT support.fn_support_unbind_transport(@t, @n, 'again')",
            ("t", tenant), ("n", number)));
        // The channel is free for another ticket now.
        await db.RuntimeExecuteAsync("SELECT support.fn_support_bind_transport(@t, @n, 920000000000000001, 900000000000000001, @c)",
            ("t", tenant), ("n", second), ("c", channel));
    }

    [Fact]
    public async Task The_adapter_claims_its_own_rows_a_retryable_failure_backs_off_and_the_tenth_attempt_fails_for_good()
    {
        var (tenant, requester, _) = await WorldAsync();
        var (_, number) = await db.TicketAsync(tenant, requester);
        var delivery = (Guid)(await db.RuntimeRowAsync(
            "SELECT * FROM support.fn_support_enqueue_delivery(@t, @n, 'adapter', 'staff_event', '{\"kind\":\"created\"}'::jsonb, @k)",
            ("t", tenant), ("n", number), ("k", $"se:{number}")))!["delivery_id"]!;

        var claimed = await db.RuntimeRowsAsync("SELECT * FROM support.fn_support_claim_deliveries(@t, 'adapter', NULL, 10)", ("t", tenant));
        Assert.Equal(delivery, Assert.Single(claimed)["delivery_id"]);

        Assert.Equal("pending", await db.RuntimeScalarAsync<string>(
            "SELECT support.fn_support_fail_delivery(@t, @d, 'adapter', NULL, 'adapter 503', TRUE)", ("t", tenant), ("d", delivery)));
        var backedOff = await db.RuntimeRowAsync(
            "SELECT state, available_at > NOW() + INTERVAL '20 seconds' AS later, last_error FROM support.vw_support_deliveries WHERE delivery_id = @d",
            ("t", tenant), ("d", delivery));
        Assert.Equal(true, backedOff!["later"]);
        Assert.Equal("adapter 503", backedOff["last_error"]);
        Assert.Empty(await db.RuntimeRowsAsync("SELECT * FROM support.fn_support_claim_deliveries(@t, 'adapter', NULL, 10)", ("t", tenant)));

        // Reported for a row that isn't claimed: not found.
        var notClaimed = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
            "SELECT support.fn_support_fail_delivery(@t, @d, 'adapter', NULL, 'x', TRUE)", ("t", tenant), ("d", delivery)));
        Assert.Equal("delivery_not_found", notClaimed.MessageText);

        await db.ExecuteAsync("UPDATE support.support_deliveries SET available_at = NOW(), attempts = 9 WHERE id = @d", ("d", delivery));
        Assert.Single(await db.RuntimeRowsAsync("SELECT * FROM support.fn_support_claim_deliveries(@t, 'adapter', NULL, 10)", ("t", tenant)));
        Assert.Equal("failed", await db.RuntimeScalarAsync<string>(
            "SELECT support.fn_support_fail_delivery(@t, @d, 'adapter', NULL, 'still 503', TRUE)", ("t", tenant), ("d", delivery)));
    }

    [Fact]
    public async Task Discord_settings_keep_on_null_clear_on_zero_or_empty_and_refuse_out_of_range()
    {
        var (tenant, _, _) = await WorldAsync();
        const string upsert = "SELECT support.fn_support_upsert_discord_settings(@t, 920000000000000001, 900000000000000001, @cat, @log, @admin, @sup, @max, @welcome)";

        await db.RuntimeExecuteAsync(upsert, ("t", tenant), ("cat", 930000000000000001L), ("log", 930000000000000002L),
            ("admin", 950000000000000001L), ("sup", 950000000000000002L), ("max", 5), ("welcome", "Hi"));
        await db.RuntimeExecuteAsync(upsert, ("t", tenant), ("cat", null), ("log", 0L), ("admin", null), ("sup", null),
            ("max", null), ("welcome", ""));

        var s = await db.RuntimeRowAsync("SELECT * FROM support.vw_support_discord_settings WHERE tenant_id = @t", ("t", tenant));
        Assert.Equal(930000000000000001L, s!["ticket_channel_category_id"]);
        Assert.Null(s["log_channel_id"]);
        Assert.Equal(950000000000000001L, s["admin_role_id"]);
        Assert.Equal(5, s["max_open_per_requester"]);
        Assert.Null(s["welcome_message"]);

        var tooMany = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(upsert, ("t", tenant), ("cat", null),
            ("log", null), ("admin", null), ("sup", null), ("max", 0), ("welcome", null)));
        Assert.Equal("settings_invalid", tooMany.MessageText);
    }

    [Fact]
    public async Task The_sweep_deletes_only_expired_unconsumed_upload_records_and_hands_back_their_keys()
    {
        var (tenant, requester, _) = await WorldAsync();
        var expired = (Guid)(await db.RuntimeRowAsync(
            "SELECT * FROM support.fn_support_mint_upload(@t, @u, 'requester', 'a.png', 'image/png', 10)", ("t", tenant), ("u", requester)))!["upload_id"]!;
        var open = (Guid)(await db.RuntimeRowAsync(
            "SELECT * FROM support.fn_support_mint_upload(@t, @u, 'requester', 'b.png', 'image/png', 10)", ("t", tenant), ("u", requester)))!["upload_id"]!;
        await db.ExecuteAsync(
            "UPDATE support.support_upload_records SET created_at = NOW() - INTERVAL '2 days', expires_at = NOW() - INTERVAL '1 day' WHERE id = @u",
            ("u", expired));

        var swept = await db.RuntimeRowsAsync("SELECT * FROM support.fn_support_sweep_upload_records(@t)", ("t", tenant));
        Assert.Equal($"stg/{expired}", Assert.Single(swept)["staging_key"]);
        Assert.Empty(await db.RuntimeRowsAsync("SELECT * FROM support.fn_support_sweep_upload_records(@t)", ("t", tenant)));
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM support.support_upload_records WHERE id = @u", ("u", open)));
    }

    [Fact]
    public async Task Another_tenants_ticket_number_delivery_job_and_upload_are_the_uniform_not_found()
    {
        var (a, aRequester, aStaff) = await WorldAsync();
        var (b, bRequester, bStaff) = await WorldAsync();
        await db.TicketAsync(a, aRequester);
        var (aTicket, aOnly) = await db.TicketAsync(a, aRequester); // number 2: A has it, B doesn't
        var (bTicket, bNumber) = await db.TicketAsync(b, bRequester);

        var aDelivery = (Guid)(await db.RuntimeRowAsync(
            "SELECT * FROM support.fn_support_enqueue_delivery(@t, @n, 'adapter', 'staff_event', '{}'::jsonb, 'x-1')",
            ("t", a), ("n", aOnly)))!["delivery_id"]!;
        await db.RuntimeRowsAsync("SELECT * FROM support.fn_support_claim_deliveries(@t, 'adapter', NULL, 10)", ("t", a));
        var aJob = (Guid)(await db.RuntimeRowAsync("SELECT * FROM support.fn_support_request_erasure(@t, 'someone')", ("t", a)))!["job_id"]!;
        var aUpload = (Guid)(await db.RuntimeRowAsync(
            "SELECT * FROM support.fn_support_mint_upload(@t, @u, 'requester', 'a.png', 'image/png', 10)", ("t", a), ("u", aRequester)))!["upload_id"]!;

        var calls = new (string Code, Func<Task> Call)[]
        {
            ("ticket_not_found", () => db.MessageAsync(b, aOnly, bStaff, "staff")),
            ("ticket_not_found", () => db.RuntimeExecuteAsync("SELECT * FROM support.fn_support_set_status(@t, @n, @s, 'staff', 'closed')",
                ("t", b), ("n", aOnly), ("s", bStaff))),
            ("delivery_not_found", () => db.RuntimeExecuteAsync(
                "SELECT support.fn_support_complete_delivery(@t, @d, 'adapter', NULL, 'r')", ("t", b), ("d", aDelivery))),
            ("delivery_not_found", () => db.RuntimeExecuteAsync(
                "SELECT support.fn_support_fail_delivery(@t, @d, 'adapter', NULL, 'r', TRUE)", ("t", b), ("d", aDelivery))),
            ("job_not_found", () => db.RuntimeExecuteAsync("SELECT * FROM support.fn_support_run_erasure(@t, @j)", ("t", b), ("j", aJob))),
            ("job_not_found", () => db.RuntimeExecuteAsync(
                "SELECT support.fn_support_complete_erasure_target(@t, @j, 'k', TRUE)", ("t", b), ("j", aJob))),
            ("upload_not_found", () => db.MessageAsync(b, bNumber, bRequester, "requester",
                attachments: $$"""[{"uploadId": "{{aUpload}}", "objectKey": "t/{{b}}/k/{{bTicket}}/{{Guid.NewGuid():N}}", "sizeBytes": 1, "sha256": "{{new string('a', 64)}}"}]""")),
            // A's own people, named on B's writes.
            ("tenant_mismatch", () => db.MessageAsync(b, bNumber, aStaff, "staff")),
        };
        foreach (var (code, call) in calls)
        {
            var refused = await SupportDatabaseFixture.RefusedAsync(call);
            Assert.Equal("SU404", refused.SqlState);
            Assert.Equal(code, refused.MessageText);
        }

        // And A's rows are as they were.
        Assert.Equal("claimed", await db.ScalarAsync<string>("SELECT state FROM support.support_deliveries WHERE id = @d", ("d", aDelivery)));
        Assert.Equal("open", await db.ScalarAsync<string>("SELECT status FROM support.support_tickets WHERE id = @k", ("k", aTicket)));
    }

    [Fact]
    public async Task A_suspended_tenant_keeps_draining_its_outbox_and_a_provisioning_one_does_not()
    {
        var (tenant, requester, _) = await WorldAsync();
        var (_, number) = await db.TicketAsync(tenant, requester);
        await db.RuntimeExecuteAsync(
            "SELECT * FROM support.fn_support_enqueue_delivery(@t, @n, 'adapter', 'staff_event', '{}'::jsonb, 'drain-1')",
            ("t", tenant), ("n", number));
        await db.ExecuteAsync("UPDATE support.support_tenants SET state = 'suspended' WHERE id = @t", ("t", tenant));

        Assert.Single(await db.RuntimeRowsAsync("SELECT * FROM support.fn_support_claim_deliveries(@t, 'adapter', NULL, 10)", ("t", tenant)));
        // ...while its writes stay refused.
        var write = await SupportDatabaseFixture.RefusedAsync(() => db.MessageAsync(tenant, number, requester, "requester"));
        Assert.Equal("tenant_not_active", write.MessageText);

        var (provisioning, _, _) = await db.NewTenantAsync(state: "provisioning");
        var claim = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeRowsAsync(
            "SELECT * FROM support.fn_support_claim_deliveries(@t, 'adapter', NULL, 10)", ("t", provisioning)));
        Assert.Equal("tenant_not_active", claim.MessageText);
    }

    [Fact]
    public async Task The_summary_counts_tickets_resolved_or_closed_today()
    {
        var (tenant, requester, staff) = await WorldAsync();
        var numbers = new List<long>();
        for (var i = 0; i < 4; i++)
            numbers.Add((await db.TicketAsync(tenant, requester)).Number);
        await db.RuntimeExecuteAsync("SELECT * FROM support.fn_support_set_status(@t, @n, @a, 'staff', 'resolved')", ("t", tenant), ("n", numbers[0]), ("a", staff));
        await db.RuntimeExecuteAsync("SELECT * FROM support.fn_support_set_status(@t, @n, @a, 'staff', 'closed')", ("t", tenant), ("n", numbers[1]), ("a", staff));
        await db.RuntimeExecuteAsync("SELECT * FROM support.fn_support_assign(@t, @n, @a, @a)", ("t", tenant), ("n", numbers[2]), ("a", staff));

        var summary = await db.RuntimeRowAsync("SELECT * FROM support.vw_support_ticket_summary", ("t", tenant));
        Assert.Equal(2L, summary!["resolved_today_count"]);
        Assert.Equal(1L, summary["open_count"]);
        Assert.Equal(1L, summary["unassigned_count"]);
        Assert.Equal(1L, summary["in_progress_count"]);

        // Resolved yesterday is not today's.
        await db.ExecuteAsync(
            "UPDATE support.support_tickets SET updated_at = NOW() - INTERVAL '2 days' WHERE tenant_id = @t AND number = @n",
            ("t", tenant), ("n", numbers[0]));
        Assert.Equal(1L, (await db.RuntimeRowAsync("SELECT * FROM support.vw_support_ticket_summary", ("t", tenant)))!["resolved_today_count"]);
    }

    [Fact]
    public async Task Wiping_a_tenant_keeps_an_open_erasure_job_answerable_and_finishes_it()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync(state: "provisioning");
        var subject = $"leaving-{SupportDatabaseFixture.Unique()}";
        var person = await db.IdentityAsync(tenant, issuer, subject, displayName: "Leaving");
        var job = (Guid)(await db.RuntimeRowAsync("SELECT * FROM support.fn_support_request_erasure(@t, @s)", ("t", tenant), ("s", subject)))!["job_id"]!;
        // An object an earlier run left to delete stays owed after the wipe.
        var owing = (Guid)(await db.RuntimeRowAsync("SELECT * FROM support.fn_support_request_erasure(@t, 'owing')", ("t", tenant)))!["job_id"]!;
        await db.ExecuteAsync(
            """UPDATE support.support_jobs SET targets = '[{"kind": "object", "key": "stg/x", "state": "pending"}]'::jsonb WHERE id = @j""",
            ("j", owing));

        await db.RuntimeRowsAsync("SELECT * FROM support.fn_support_wipe_provisioning_tenant(@t)", ("t", tenant));

        var jobs = (await db.RuntimeRowsAsync("SELECT job_id, state FROM support.vw_support_jobs", ("t", tenant)))
            .ToDictionary(j => (Guid)j["job_id"]!, j => (string)j["state"]!);
        Assert.Equal("completed", jobs[job]);
        Assert.Equal("pending", jobs[owing]);
        Assert.Equal($"erased:{person}", await db.ScalarAsync<string>("SELECT subject FROM support.support_identities WHERE id = @p", ("p", person)));

        Assert.Equal("completed", await db.RuntimeScalarAsync<string>(
            "SELECT support.fn_support_complete_erasure_target(@t, @j, 'stg/x', TRUE)", ("t", tenant), ("j", owing)));
    }

    [Fact]
    public async Task A_provisioning_tenant_is_wiped_whole_with_its_object_keys_and_an_active_tenant_never_is()
    {
        var (tenant, key, issuer) = await db.NewTenantAsync(state: "provisioning");
        var person = await db.IdentityAsync(tenant, issuer);
        // What an ingest leaves: a ticket with an event, a message and a sealed file, and a staged upload.
        var ticket = await db.ScalarAsync<Guid>(
            """
            INSERT INTO support.support_tickets (tenant_id, number, requester_identity_id, subject, origin, created_via, migrated)
            VALUES (@t, 7, @p, 'Legacy', 'web', 'web', TRUE) RETURNING id
            """, ("t", tenant), ("p", person));
        await db.ExecuteAsync(
            "INSERT INTO support.support_ticket_events (tenant_id, ticket_id, kind, audience) VALUES (@t, @k, 'migrated', 'staff')",
            ("t", tenant), ("k", ticket));
        var message = await db.ScalarAsync<Guid>(
            """
            INSERT INTO support.support_messages (tenant_id, ticket_id, author_identity_id, author_role, visibility, content, origin)
            VALUES (@t, @k, @p, 'requester', 'public', 'old', 'web') RETURNING id
            """, ("t", tenant), ("k", ticket), ("p", person));
        var objectKey = $"t/{tenant}/k/{ticket}/{Guid.NewGuid():N}";
        await db.ExecuteAsync(
            """
            INSERT INTO support.support_attachments (tenant_id, ticket_id, message_id, uploader_identity_id, object_key, file_name,
                size_bytes, content_type, source, sha256)
            VALUES (@t, @k, @m, @p, @key, 'old.png', 1, 'image/png', 'legacy', repeat('e', 64))
            """, ("t", tenant), ("k", ticket), ("m", message), ("p", person), ("key", objectKey));
        var staged = Guid.NewGuid();
        await db.ExecuteAsync(
            """
            INSERT INTO support.support_upload_records (id, tenant_id, uploader_identity_id, staging_key, file_name, content_type,
                ceiling_bytes, expires_at)
            VALUES (@u, @t, @p, 'stg/' || @u::text, 'x.png', 'image/png', 10, NOW() + INTERVAL '1 hour')
            """, ("u", staged), ("t", tenant), ("p", person));

        var keys = (await db.RuntimeRowsAsync("SELECT * FROM support.fn_support_wipe_provisioning_tenant(@t)", ("t", tenant)))
            .Select(r => (string)r["object_key"]!).ToArray();
        Assert.Equal(new[] { objectKey, $"stg/{staged}" }.Order(), keys.Order());
        Assert.Equal(0L, await db.ScalarAsync<long>(
            "SELECT (SELECT count(*) FROM support.support_tickets WHERE tenant_id = @t) + (SELECT count(*) FROM support.support_ticket_events WHERE tenant_id = @t) + (SELECT count(*) FROM support.support_upload_records WHERE tenant_id = @t)",
            ("t", tenant)));

        // Activated, the same call refuses, and an active tenant's events can't be deleted by cascade either.
        await db.RuntimeExecuteAsync("SELECT * FROM support.fn_support_activate_tenant(@t, 'support', 0)", ("t", tenant));
        var (_, number) = await db.TicketAsync(tenant, person);
        var active = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
            "SELECT * FROM support.fn_support_wipe_provisioning_tenant(@t)", ("t", tenant)));
        Assert.Equal("tenant_active", active.MessageText);
        var cascade = await SupportDatabaseFixture.RefusedAsync(() => db.ExecuteAsync(
            "DELETE FROM support.support_tickets WHERE tenant_id = @t AND number = @n", ("t", tenant), ("n", number)));
        Assert.Equal("events_append_only", cascade.MessageText);
        Assert.Equal(key, await db.ScalarAsync<string>("SELECT key FROM support.support_tenants WHERE id = @t", ("t", tenant)));
    }
}
