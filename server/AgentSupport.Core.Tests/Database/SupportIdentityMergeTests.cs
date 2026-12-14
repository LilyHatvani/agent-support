using Npgsql;
using Xunit;

namespace AgentSupport.Core.Tests.Database;

/// <summary>
/// The orphan-account merge against a real PostgreSQL (the schema migrations
/// fn_support_merge_identities): the from identity's tickets become the
/// target's, the from identity resolves to the target in every read, history is never rewritten, the merge is safe to
/// repeat, and an erasure of the target takes the identities merged into it.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class SupportIdentityMergeTests(SupportDatabaseFixture db) : IClassFixture<SupportDatabaseFixture>
{
    private Task<int> MergeAsync(Guid tenant, string issuer, string from, string to) =>
        db.RuntimeScalarAsync<int>("SELECT support.fn_support_merge_identities(@t, @iss, @f, @to)",
            ("t", tenant), ("iss", issuer), ("f", from), ("to", to));

    private static string Subject() => $"sub-{SupportDatabaseFixture.Unique()}";

    private Task<Guid?> RequesterOf(Guid tenant, long number) =>
        db.ScalarAsync<Guid?>("SELECT requester_identity_id FROM support.support_tickets WHERE tenant_id = @t AND number = @n",
            ("t", tenant), ("n", number));

    private Task<Guid?> MergedInto(Guid identity) =>
        db.ScalarAsync<Guid?>("SELECT merged_into FROM support.support_identities WHERE id = @i", ("i", identity));

    [Fact]
    public async Task A_merge_moves_the_from_persons_tickets_to_the_target_and_counts_them()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        string orphanSub = Subject(), personSub = Subject();
        var orphan = await db.IdentityAsync(tenant, issuer, orphanSub, "Orphan");
        var person = await db.IdentityAsync(tenant, issuer, personSub, "Person");
        var (_, first) = await db.TicketAsync(tenant, orphan);
        var (_, second) = await db.TicketAsync(tenant, orphan);
        var (_, own) = await db.TicketAsync(tenant, person);

        var moved = await MergeAsync(tenant, issuer, orphanSub, personSub);

        Assert.Equal(2, moved);
        Assert.Equal(person, await RequesterOf(tenant, first));
        Assert.Equal(person, await RequesterOf(tenant, second));
        Assert.Equal(person, await RequesterOf(tenant, own));
        // The person's own list (the view every "my tickets" read filters) now holds all three; the orphan's holds none.
        var mine = await db.RuntimeRowsAsync(
            "SELECT number FROM support.vw_support_tickets WHERE tenant_id = @t AND requester_identity_id = @p", ("t", tenant), ("p", person));
        Assert.Equal(new[] { first, second, own }.Order(), mine.Select(r => (long)r["number"]!).Order());
        Assert.Empty(await db.RuntimeRowsAsync(
            "SELECT number FROM support.vw_support_tickets WHERE tenant_id = @t AND requester_identity_id = @o", ("t", tenant), ("o", orphan)));
        var identity = await db.RuntimeRowAsync(
            "SELECT merged_into, merged_at, canonical_identity_id FROM support.vw_support_identities WHERE identity_id = @o", ("o", orphan));
        Assert.Equal(person, identity!["merged_into"]);
        Assert.NotNull(identity["merged_at"]);
        Assert.Equal(person, identity["canonical_identity_id"]);
        Assert.Null(await MergedInto(person));
    }

    [Fact]
    public async Task A_repeated_merge_and_a_merge_of_a_subject_never_seen_answer_zero_and_write_nothing()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        string orphanSub = Subject(), personSub = Subject();
        var orphan = await db.IdentityAsync(tenant, issuer, orphanSub);
        var person = await db.IdentityAsync(tenant, issuer, personSub);
        var (_, number) = await db.TicketAsync(tenant, orphan);

        Assert.Equal(1, await MergeAsync(tenant, issuer, orphanSub, personSub));
        var mergedAt = await db.ScalarAsync<DateTime>("SELECT merged_at FROM support.support_identities WHERE id = @o", ("o", orphan));

        // The platform outbox delivers the same merge again: nothing left to move, the first merge's stamp kept.
        Assert.Equal(0, await MergeAsync(tenant, issuer, orphanSub, personSub));
        Assert.Equal(person, await RequesterOf(tenant, number));
        Assert.Equal(mergedAt, await db.ScalarAsync<DateTime>("SELECT merged_at FROM support.support_identities WHERE id = @o", ("o", orphan)));

        // A from-subject support never saw: 0, and the target isn't created either.
        string ghostSub = Subject(), newcomerSub = Subject();
        Assert.Equal(0, await MergeAsync(tenant, issuer, ghostSub, newcomerSub));
        Assert.Equal(0L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_identities WHERE issuer = @iss AND subject IN (@g, @n)",
            ("iss", issuer), ("g", ghostSub), ("n", newcomerSub)));
    }

    [Fact]
    public async Task A_target_seen_for_the_first_time_is_created_and_receives_the_tickets()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        string orphanSub = Subject(), personSub = Subject();
        var orphan = await db.IdentityAsync(tenant, issuer, orphanSub);
        var (_, number) = await db.TicketAsync(tenant, orphan);

        Assert.Equal(1, await MergeAsync(tenant, issuer, orphanSub, personSub));

        var person = await db.ScalarAsync<Guid?>(
            "SELECT id FROM support.support_identities WHERE issuer = @iss AND subject = @s", ("iss", issuer), ("s", personSub));
        Assert.NotNull(person);
        Assert.Equal(person, await RequesterOf(tenant, number));
        Assert.Equal(person, await MergedInto(orphan));
    }

    [Fact]
    public async Task A_merge_is_refused_for_the_same_subject_an_open_erasure_of_from_a_foreign_issuer_and_a_tenant_not_active()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        string orphanSub = Subject(), personSub = Subject();
        var orphan = await db.IdentityAsync(tenant, issuer, orphanSub);
        await db.IdentityAsync(tenant, issuer, personSub);
        var (_, number) = await db.TicketAsync(tenant, orphan);

        var same = await SupportDatabaseFixture.RefusedAsync(() => MergeAsync(tenant, issuer, personSub, personSub));
        Assert.Equal("SU422", same.SqlState);
        Assert.Equal("merge_same_identity", same.MessageText);

        var foreign = await SupportDatabaseFixture.RefusedAsync(() => MergeAsync(tenant, "https://elsewhere.test", orphanSub, personSub));
        Assert.Equal("SU404", foreign.SqlState);
        Assert.Equal("tenant_mismatch", foreign.MessageText);

        // The orphan is being erased: moving its tickets now would take them out of that erasure.
        await db.RuntimeRowAsync("SELECT * FROM support.fn_support_request_erasure(@t, @s, 'platform')", ("t", tenant), ("s", orphanSub));
        var erasing = await SupportDatabaseFixture.RefusedAsync(() => MergeAsync(tenant, issuer, orphanSub, personSub));
        Assert.Equal("SU409", erasing.SqlState);
        Assert.Equal("identity_erasure_pending", erasing.MessageText);
        Assert.Equal(orphan, await RequesterOf(tenant, number));
        Assert.Null(await MergedInto(orphan));

        var (provisioning, _, provisioningIssuer) = await db.NewTenantAsync(state: "provisioning");
        string a = Subject(), b = Subject();
        await db.IdentityAsync(provisioning, provisioningIssuer, a);
        var inactive = await SupportDatabaseFixture.RefusedAsync(() => MergeAsync(provisioning, provisioningIssuer, a, b));
        Assert.Equal("SU409", inactive.SqlState);
        Assert.Equal("tenant_not_active", inactive.MessageText);
    }

    [Fact]
    public async Task A_merge_back_into_whom_the_person_became_or_onward_from_someone_already_merged_is_refused()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        string a = Subject(), b = Subject();
        var aId = await db.IdentityAsync(tenant, issuer, a);
        await db.IdentityAsync(tenant, issuer, b);
        Assert.Equal(0, await MergeAsync(tenant, issuer, b, a));

        // b already became a: merging a into b would be a cycle.
        var cycle = await SupportDatabaseFixture.RefusedAsync(() => MergeAsync(tenant, issuer, a, b));
        Assert.Equal("SU409", cycle.SqlState);
        Assert.Equal("identity_already_merged", cycle.MessageText);
        Assert.Null(await MergedInto(aId));

        // b became a; it can't become someone else as well.
        var elsewhere = await SupportDatabaseFixture.RefusedAsync(() => MergeAsync(tenant, issuer, b, Subject()));
        Assert.Equal("SU409", elsewhere.SqlState);
        Assert.Equal("identity_already_merged", elsewhere.MessageText);
    }

    [Fact]
    public async Task A_merged_persons_old_words_read_as_the_targets_and_no_event_or_message_row_is_rewritten()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        string orphanSub = Subject(), personSub = Subject();
        var orphan = await db.IdentityAsync(tenant, issuer, orphanSub, "Orphan name");
        var person = await db.IdentityAsync(tenant, issuer, personSub, "Person name");
        var staff = await db.IdentityAsync(tenant, issuer, displayName: "Staff");
        // The orphan opened it (the 'created' event's actor), staff answered, the orphan had the last word.
        var (_, number) = await db.TicketAsync(tenant, orphan);
        await db.MessageAsync(tenant, number, staff, "staff", content: "how can we help?");
        var last = (Guid)(await db.MessageAsync(tenant, number, orphan, "requester", content: "my last word"))["message_id"]!;
        var eventsBefore = await HistoryAsync(tenant);
        Assert.Contains($"created:{orphan}", eventsBefore);

        await MergeAsync(tenant, issuer, orphanSub, personSub);

        // History stays as written, row for row: the same events with the same actors, the same message authors.
        Assert.Equal(eventsBefore, await HistoryAsync(tenant));

        // The reads resolve: the orphan's message and event are the person's, under the person's name.
        var message = await db.RuntimeRowAsync(
            "SELECT author_identity_id, author_display_name FROM support.vw_support_ticket_messages WHERE tenant_id = @t AND message_id = @m",
            ("t", tenant), ("m", last));
        Assert.Equal(person, message!["author_identity_id"]);
        Assert.Equal("Person name", message["author_display_name"]);
        var created = await db.RuntimeRowAsync(
            "SELECT actor_identity_id, actor_display_name FROM support.vw_support_ticket_events WHERE tenant_id = @t AND number = @n AND kind = 'created'",
            ("t", tenant), ("n", number));
        Assert.Equal(person, created!["actor_identity_id"]);
        Assert.Equal("Person name", created["actor_display_name"]);

        // The ticket's last public word is the person's own, so no reply is waiting for them.
        var ticket = await db.RuntimeRowAsync(
            "SELECT last_public_author_identity_id, requester_has_unread FROM support.vw_support_tickets WHERE tenant_id = @t AND number = @n",
            ("t", tenant), ("n", number));
        Assert.Equal(person, ticket!["last_public_author_identity_id"]);
        Assert.Equal(false, ticket["requester_has_unread"]);
    }

    [Fact]
    public async Task After_a_merge_the_from_subject_resolves_to_the_target_and_acts_as_them()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        string orphanSub = Subject(), personSub = Subject();
        await db.IdentityAsync(tenant, issuer, orphanSub);
        var person = await db.IdentityAsync(tenant, issuer, personSub);
        await MergeAsync(tenant, issuer, orphanSub, personSub);

        var resolved = await db.IdentityAsync(tenant, issuer, orphanSub);

        Assert.Equal(person, resolved);
        var (_, number) = await db.TicketAsync(tenant, resolved);
        Assert.Equal(person, await RequesterOf(tenant, number));
    }

    [Fact]
    public async Task Merging_the_target_onward_flattens_so_every_read_resolves_in_one_hop()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        string a = Subject(), b = Subject(), c = Subject(), d = Subject();
        var aId = await db.IdentityAsync(tenant, issuer, a);
        var bId = await db.IdentityAsync(tenant, issuer, b);
        var cId = await db.IdentityAsync(tenant, issuer, c);
        var dId = await db.IdentityAsync(tenant, issuer, d);
        var (_, aTicket) = await db.TicketAsync(tenant, aId);
        var (_, bTicket) = await db.TicketAsync(tenant, bId);

        Assert.Equal(1, await MergeAsync(tenant, issuer, a, b));
        // B's own ticket and the one it received from A move on together.
        Assert.Equal(2, await MergeAsync(tenant, issuer, b, c));

        Assert.Equal(cId, await MergedInto(aId));
        Assert.Equal(cId, await MergedInto(bId));
        Assert.Equal(cId, await RequesterOf(tenant, aTicket));
        Assert.Equal(cId, await RequesterOf(tenant, bTicket));
        Assert.Equal(cId, await db.IdentityAsync(tenant, issuer, a));

        // A merge INTO an identity that is itself merged lands on whom it became.
        var (_, dTicket) = await db.TicketAsync(tenant, dId);
        Assert.Equal(1, await MergeAsync(tenant, issuer, d, a));
        Assert.Equal(cId, await MergedInto(dId));
        Assert.Equal(cId, await RequesterOf(tenant, dTicket));
    }

    [Fact]
    public async Task A_client_request_id_both_people_used_stays_with_the_targets_ticket()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        string orphanSub = Subject(), personSub = Subject();
        var orphan = await db.IdentityAsync(tenant, issuer, orphanSub);
        var person = await db.IdentityAsync(tenant, issuer, personSub);
        var (orphanTicket, _) = await db.TicketAsync(tenant, orphan, clientRequestId: "same-key");
        var (personTicket, _) = await db.TicketAsync(tenant, person, clientRequestId: "same-key");

        Assert.Equal(1, await MergeAsync(tenant, issuer, orphanSub, personSub));

        Assert.Equal("same-key", await db.ScalarAsync<string>("SELECT client_request_id FROM support.support_tickets WHERE id = @k", ("k", personTicket)));
        Assert.Null(await db.ScalarAsync<string>("SELECT client_request_id FROM support.support_tickets WHERE id = @k", ("k", orphanTicket)));
        // The person's create with that key still answers their own ticket.
        Assert.Equal(personTicket, (await db.TicketAsync(tenant, person, clientRequestId: "same-key")).Id);
    }

    [Fact]
    public async Task Erasing_the_target_also_erases_the_identities_merged_into_them()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        string orphanSub = Subject(), personSub = Subject();
        var orphan = await db.IdentityAsync(tenant, issuer, orphanSub, "Orphan");
        var person = await db.IdentityAsync(tenant, issuer, personSub, "Person");
        var other = await db.IdentityAsync(tenant, issuer, displayName: "Stays");
        var (_, orphanTicket) = await db.TicketAsync(tenant, orphan);
        var (_, othersTicket) = await db.TicketAsync(tenant, other);
        var onOwn = (Guid)(await db.MessageAsync(tenant, orphanTicket, orphan, "requester", content: "orphan words"))["message_id"]!;
        var elsewhere = (Guid)(await db.MessageAsync(tenant, othersTicket, orphan, "participant", content: "orphan elsewhere"))["message_id"]!;
        var theirs = (Guid)(await db.MessageAsync(tenant, othersTicket, other, "requester", content: "their own words"))["message_id"]!;
        await MergeAsync(tenant, issuer, orphanSub, personSub);

        var job = (Guid)(await db.RuntimeRowAsync("SELECT * FROM support.fn_support_request_erasure(@t, @s, 'platform')",
            ("t", tenant), ("s", personSub)))!["job_id"]!;
        var run = await db.RuntimeRowAsync("SELECT * FROM support.fn_support_run_erasure(@t, @j)", ("t", tenant), ("j", job));

        Assert.Equal("completed", run!["job_state"]);
        Assert.Equal("[message deleted - account removed]", await ContentAsync(onOwn));
        Assert.Equal("[message deleted - account removed]", await ContentAsync(elsewhere));
        Assert.Equal("their own words", await ContentAsync(theirs));
        Assert.Equal($"[Deleted User Ticket #{orphanTicket}]", await db.ScalarAsync<string>(
            "SELECT subject FROM support.support_tickets WHERE tenant_id = @t AND number = @n", ("t", tenant), ("n", orphanTicket)));
        foreach (var erased in new[] { orphan, person })
        {
            var row = await db.RuntimeRowAsync(
                "SELECT subject, display_name, is_erased FROM support.vw_support_identities WHERE identity_id = @i", ("i", erased));
            Assert.Equal($"erased:{erased}", row!["subject"]);
            Assert.Null(row["display_name"]);
            Assert.Equal(true, row["is_erased"]);
        }
        Assert.Equal("Stays", await db.ScalarAsync<string>("SELECT display_name FROM support.support_identities WHERE id = @i", ("i", other)));
    }

    [Fact]
    public async Task A_write_with_an_identity_resolved_before_the_merge_is_refused_after_it()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        string orphanSub = Subject(), personSub = Subject();
        var orphan = await db.IdentityAsync(tenant, issuer, orphanSub);
        var person = await db.IdentityAsync(tenant, issuer, personSub);
        var (_, number) = await db.TicketAsync(tenant, orphan);
        await MergeAsync(tenant, issuer, orphanSub, personSub);

        // The orphan's request resolved its identity before the merge committed, and writes after it.
        var opened = await SupportDatabaseFixture.RefusedAsync(() => db.TicketAsync(tenant, orphan));
        Assert.Equal("SU409", opened.SqlState);
        Assert.Equal("identity_merged", opened.MessageText);
        var replied = await SupportDatabaseFixture.RefusedAsync(() => db.MessageAsync(tenant, number, orphan, "requester"));
        Assert.Equal("SU409", replied.SqlState);
        Assert.Equal("identity_merged", replied.MessageText);
        Assert.Equal(0L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_tickets WHERE tenant_id = @t AND requester_identity_id = @o", ("t", tenant), ("o", orphan)));

        // The next request resolves to the person and goes through.
        var resolved = await db.IdentityAsync(tenant, issuer, orphanSub);
        Assert.Equal(person, resolved);
        await db.MessageAsync(tenant, number, resolved, "requester");
    }

    [Fact]
    public async Task A_reply_and_its_notification_to_the_person_in_one_transaction_do_not_deadlock_with_their_erasure()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        var personSub = Subject();
        var person = await db.IdentityAsync(tenant, issuer, personSub);
        var staff = await db.IdentityAsync(tenant, issuer);
        var (_, number) = await db.TicketAsync(tenant, person);
        var job = (Guid)(await db.RuntimeRowAsync("SELECT * FROM support.fn_support_request_erasure(@t, @s, 'platform')",
            ("t", tenant), ("s", personSub)))!["job_id"]!;

        await using var reply = await OpenRuntimeAsync(tenant);
        await reply.ScalarAsync(
            "SELECT message_id FROM support.fn_support_add_message(p_tenant_id => @t, p_number => @n, p_author_identity_id => @a, p_author_role => 'staff', p_visibility => 'public', p_content => 'answer', p_origin => 'web')",
            ("t", tenant), ("n", number), ("a", staff));

        // The erasure takes the person, then waits on the ticket the reply holds.
        var run = db.RuntimeRowAsync("SELECT * FROM support.fn_support_run_erasure(@t, @j)", ("t", tenant), ("j", job));
        await WaitForLockWaitAsync("fn_support_run_erasure");

        var delivery = (Guid)(await reply.ScalarAsync(
            """SELECT delivery_id FROM support.fn_support_enqueue_delivery(@t, @n, 'adapter', 'notification', '{"sub":"x"}'::jsonb, @k, NULL, @r)""",
            ("t", tenant), ("n", number), ("k", $"nt-{SupportDatabaseFixture.Unique()}"), ("r", person)))!;
        await reply.CommitAsync();

        Assert.Equal("completed", (await run)!["job_state"]);
        // The notification queued while the erasure waited is scrubbed with the rest of the outbox.
        Assert.Equal("""{"redacted": true}""", await db.ScalarAsync<string>(
            "SELECT payload::text FROM support.support_deliveries WHERE id = @d", ("d", delivery)));
        Assert.Equal("failed", await db.ScalarAsync<string>(
            "SELECT state FROM support.support_deliveries WHERE id = @d", ("d", delivery)));
    }

    [Fact]
    public async Task A_ticket_the_from_person_is_opening_when_the_merge_starts_is_moved_with_the_rest()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        string orphanSub = Subject(), personSub = Subject();
        var orphan = await db.IdentityAsync(tenant, issuer, orphanSub);
        var person = await db.IdentityAsync(tenant, issuer, personSub);
        await db.TicketAsync(tenant, orphan);

        await using var open = await OpenRuntimeAsync(tenant);
        var number = (long)(await open.ScalarAsync(
            "SELECT number FROM support.fn_support_create_ticket(p_tenant_id => @t, p_requester_identity_id => @r, p_subject => 'Opening', p_origin => 'web', p_created_via => 'web')",
            ("t", tenant), ("r", orphan)))!;

        var merge = MergeAsync(tenant, issuer, orphanSub, personSub);
        await WaitForLockWaitAsync("fn_support_merge_identities");
        Assert.False(merge.IsCompleted);
        await open.CommitAsync();

        Assert.Equal(2, await merge);
        Assert.Equal(person, await RequesterOf(tenant, number));
    }

    [Fact]
    public async Task A_ticket_opened_with_the_from_identity_while_the_merge_holds_it_is_refused()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        string orphanSub = Subject(), personSub = Subject();
        var orphan = await db.IdentityAsync(tenant, issuer, orphanSub);
        await db.IdentityAsync(tenant, issuer, personSub);
        await db.TicketAsync(tenant, orphan);

        await using var merging = await OpenRuntimeAsync(tenant);
        Assert.Equal(1, (int)(await merging.ScalarAsync("SELECT support.fn_support_merge_identities(@t, @iss, @f, @to)",
            ("t", tenant), ("iss", issuer), ("f", orphanSub), ("to", personSub)))!);

        var opening = SupportDatabaseFixture.RefusedAsync(() => db.TicketAsync(tenant, orphan));
        await WaitForLockWaitAsync("fn_support_create_ticket");
        await merging.CommitAsync();

        var refused = await opening;
        Assert.Equal("SU409", refused.SqlState);
        Assert.Equal("identity_merged", refused.MessageText);
        Assert.Equal(0L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_tickets WHERE tenant_id = @t AND requester_identity_id = @o", ("t", tenant), ("o", orphan)));
    }

    [Fact]
    public async Task A_reply_and_its_notification_to_the_from_person_in_one_transaction_do_not_deadlock_with_the_merge()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        string orphanSub = Subject(), personSub = Subject();
        var orphan = await db.IdentityAsync(tenant, issuer, orphanSub);
        var person = await db.IdentityAsync(tenant, issuer, personSub);
        var staff = await db.IdentityAsync(tenant, issuer);
        var (_, number) = await db.TicketAsync(tenant, orphan);

        // Staff reply: the ticket is locked from here to the commit.
        await using var reply = await OpenRuntimeAsync(tenant);
        await reply.ScalarAsync(
            "SELECT message_id FROM support.fn_support_add_message(p_tenant_id => @t, p_number => @n, p_author_identity_id => @a, p_author_role => 'staff', p_visibility => 'public', p_content => 'answer', p_origin => 'web')",
            ("t", tenant), ("n", number), ("a", staff));

        // The merge takes both identities, then waits on that ticket.
        var merge = MergeAsync(tenant, issuer, orphanSub, personSub);
        await WaitForLockWaitAsync("fn_support_merge_identities");

        // The same transaction notifies the requester it read (the orphan): it must not wait on the merge.
        await reply.ScalarAsync(
            """SELECT delivery_id FROM support.fn_support_enqueue_delivery(@t, @n, 'adapter', 'notification', '{"sub":"x"}'::jsonb, @k, NULL, @r)""",
            ("t", tenant), ("n", number), ("k", $"nt-{SupportDatabaseFixture.Unique()}"), ("r", orphan));
        await reply.CommitAsync();

        Assert.Equal(1, await merge);
        Assert.Equal(person, await RequesterOf(tenant, number));

        // Queued after the merge, a notification to the orphan is addressed to the person.
        var after = (Guid)(await db.RuntimeRowAsync(
            """SELECT * FROM support.fn_support_enqueue_delivery(@t, @n, 'adapter', 'notification', '{"sub":"x"}'::jsonb, @k, NULL, @r)""",
            ("t", tenant), ("n", number), ("k", $"nt-{SupportDatabaseFixture.Unique()}"), ("r", orphan)))!["delivery_id"]!;
        Assert.Equal(person, await db.ScalarAsync<Guid?>(
            "SELECT recipient_identity_id FROM support.support_deliveries WHERE id = @d", ("d", after)));
    }

    [Fact]
    public async Task An_erasure_naming_a_merged_subject_is_refused()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        string orphanSub = Subject(), personSub = Subject();
        await db.IdentityAsync(tenant, issuer, orphanSub);
        await db.IdentityAsync(tenant, issuer, personSub);
        await MergeAsync(tenant, issuer, orphanSub, personSub);

        var refused = await SupportDatabaseFixture.RefusedAsync(() =>
            db.RuntimeRowAsync("SELECT * FROM support.fn_support_request_erasure(@t, @s, 'platform')", ("t", tenant), ("s", orphanSub)));
        Assert.Equal("SU409", refused.SqlState);
        Assert.Equal("identity_already_merged", refused.MessageText);
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM support.support_jobs WHERE tenant_id = @t", ("t", tenant)));
    }

    [Fact]
    public async Task An_upload_and_a_send_the_from_person_began_finish_as_the_target()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        string orphanSub = Subject(), personSub = Subject();
        var orphan = await db.IdentityAsync(tenant, issuer, orphanSub);
        var person = await db.IdentityAsync(tenant, issuer, personSub);
        var (ticket, number) = await db.TicketAsync(tenant, orphan);
        var upload = (Guid)(await db.RuntimeRowAsync(
            "SELECT * FROM support.fn_support_mint_upload(@t, @u, 'requester', 'shot.png', 'image/png', 1024)",
            ("t", tenant), ("u", orphan)))!["upload_id"]!;
        var first = await db.MessageAsync(tenant, number, orphan, "requester", content: "sent once", clientMessageId: "send-1");

        await MergeAsync(tenant, issuer, orphanSub, personSub);

        // The send retried across the merge is the same person's repeat, not a conflict.
        var retried = await db.MessageAsync(tenant, number, person, "requester", content: "sent once", clientMessageId: "send-1");
        Assert.Equal(first["message_id"], retried["message_id"]);
        // The picture the orphan uploaded goes out with the person's next message.
        var attachments =
            $$"""[{"uploadId": "{{upload}}", "objectKey": "t/{{tenant}}/k/{{ticket}}/{{Guid.NewGuid():N}}", "sizeBytes": 1024, "sha256": "{{new string('a', 64)}}"}]""";
        var sent = await db.MessageAsync(tenant, number, person, "requester", attachments: attachments);
        Assert.Equal(1L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_attachments WHERE message_id = @m", ("m", sent["message_id"])));
    }

    [Fact]
    public async Task A_legal_hold_on_a_moved_ticket_holds_the_erasure_of_the_target_for_both_identities()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        string orphanSub = Subject(), personSub = Subject();
        var orphan = await db.IdentityAsync(tenant, issuer, orphanSub);
        var person = await db.IdentityAsync(tenant, issuer, personSub);
        var (heldTicket, held) = await db.TicketAsync(tenant, orphan);
        var words = (Guid)(await db.MessageAsync(tenant, held, orphan, "requester", content: "held words"))["message_id"]!;
        await MergeAsync(tenant, issuer, orphanSub, personSub);
        await db.ExecuteAsync("UPDATE support.support_tickets SET legal_hold_until = NOW() + INTERVAL '30 days', legal_hold_reason = 'billing' WHERE id = @k",
            ("k", heldTicket));

        var job = (Guid)(await db.RuntimeRowAsync("SELECT * FROM support.fn_support_request_erasure(@t, @s, 'platform')",
            ("t", tenant), ("s", personSub)))!["job_id"]!;
        var run = await db.RuntimeRowAsync("SELECT * FROM support.fn_support_run_erasure(@t, @j)", ("t", tenant), ("j", job));

        Assert.Equal("pending", run!["job_state"]);
        Assert.Equal(new[] { held }, (long[])run["held_ticket_numbers"]!);
        Assert.Equal("held words", await ContentAsync(words));
        Assert.Equal(orphanSub, await db.ScalarAsync<string>("SELECT subject FROM support.support_identities WHERE id = @i", ("i", orphan)));
        Assert.Equal(personSub, await db.ScalarAsync<string>("SELECT subject FROM support.support_identities WHERE id = @i", ("i", person)));
    }

    /// <summary>A runtime transaction left open, scoped to the tenant the way the service's are, for the race tests.</summary>
    private async Task<OpenTransaction> OpenRuntimeAsync(Guid tenant)
    {
        var connection = await db.Runtime.OpenConnectionAsync();
        var transaction = await connection.BeginTransactionAsync();
        var open = new OpenTransaction(connection, transaction);
        await open.ScalarAsync("SELECT set_config('support.tenant_id', @s, true)", ("s", tenant.ToString()));
        return open;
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

    private sealed class OpenTransaction(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public async Task<object?> ScalarAsync(string sql, params (string Name, object? Value)[] parameters)
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            foreach (var (name, value) in parameters)
                command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            return await command.ExecuteScalarAsync();
        }

        public Task CommitAsync() => transaction.CommitAsync();

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private Task<string?> ContentAsync(Guid message) =>
        db.ScalarAsync<string>("SELECT content FROM support.support_messages WHERE id = @m", ("m", message));

    /// <summary>The tenant's raw history: every event (kind, actor, values, note) and every message's author, in order.</summary>
    private async Task<string> HistoryAsync(Guid tenant) =>
        await db.ScalarAsync<string>(
            """
            SELECT COALESCE((SELECT string_agg(e.id || '/' || e.kind || ':' || COALESCE(e.actor_identity_id::text, '') || '/'
                                               || COALESCE(e.from_value, '') || '/' || COALESCE(e.to_value, '') || '/'
                                               || COALESCE(e.note, '') || '/' || e.created_at::text, ' ' ORDER BY e.id)
                             FROM support.support_ticket_events e WHERE e.tenant_id = @t), '')
                   || ' | ' ||
                   COALESCE((SELECT string_agg(m.seq || ':' || COALESCE(m.author_identity_id::text, '') || ':' || m.author_role,
                                               ' ' ORDER BY m.seq)
                             FROM support.support_messages m WHERE m.tenant_id = @t), '')
            """, ("t", tenant)) ?? "";
}
