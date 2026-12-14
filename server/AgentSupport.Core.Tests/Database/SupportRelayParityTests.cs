using AgentSupport.Client.Wire;
using Xunit;

namespace AgentSupport.Core.Tests.Database;

/// <summary>
/// The Discord relay's outbox keeps today's sync rules (
/// "Sync failure handling", "Don't drop, resync"), against a real PostgreSQL
/// (the schema migrations): a deferral spends no attempt and waits; no answer waits with no
/// cap and any other failure before the send counts once it has waited 30 minutes; a counted failure (Discord refused the
/// message) waits 1, 5, 10, then 15 minutes and ends at five; a lease that ran out goes again at no attempt; a ticket's
/// relays go in order while one waits; the claim answers the lease the row holds; and "channel gone" ends the binding and
/// the ticket's waiting relays while the ticket stays open.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class SupportRelayParityTests(SupportDatabaseFixture db) : IClassFixture<SupportDatabaseFixture>
{
    private sealed record World(Guid Tenant, Guid Requester, long App);

    private async Task<World> WorldAsync()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        var requester = await db.IdentityAsync(tenant, issuer);
        var app = 920_000_000_000_000_000 + SupportDatabaseFixture.Unique();
        await db.RuntimeExecuteAsync("SELECT support.fn_support_set_delivery_owner(@t, 'discord', @a)", ("t", tenant), ("a", app));
        return new World(tenant, requester, app);
    }

    /// <summary>A ticket bound to a channel of the world's application.</summary>
    private async Task<long> BoundTicketAsync(World w)
    {
        var (_, number) = await db.TicketAsync(w.Tenant, w.Requester);
        await db.RuntimeExecuteAsync("SELECT support.fn_support_bind_transport(@t, @n, @a, @g, @c)",
            ("t", w.Tenant), ("n", number), ("a", w.App), ("g", 930_000_000_000_000_000 + SupportDatabaseFixture.Unique()),
            ("c", 940_000_000_000_000_000 + SupportDatabaseFixture.Unique()));
        return number;
    }

    /// <summary>A public message on the ticket and its channel relay, as the fan-out enqueues it.</summary>
    private async Task<Guid> RelayAsync(World w, long number)
    {
        var message = (Guid)(await db.MessageAsync(w.Tenant, number, w.Requester, "requester", content: "words for the channel"))["message_id"]!;
        return (Guid)(await db.RuntimeRowAsync(
            "SELECT * FROM support.fn_support_enqueue_delivery(@t, @n, 'discord_app', 'channel_message', '{\"content\":\"x\"}'::jsonb, @k, @m)",
            ("t", w.Tenant), ("n", number), ("k", $"msg:{message}"), ("m", message)))!["delivery_id"]!;
    }

    /// <summary>
    /// <paramref name="count"/> public messages on the ticket and their relays, all written in ONE transaction (a migrator
    /// batch's shape): the rows share created_at, the transaction's time. Answers the relays in the order they were written.
    /// </summary>
    private async Task<Guid[]> RelaysInOneTransactionAsync(World w, long number, int count)
    {
        var key = $"tie:{SupportDatabaseFixture.Unique()}:";
        await db.RuntimeRowsAsTenantAsync(w.Tenant, $$"""
            DO $do$
            DECLARE
                v_m UUID;
            BEGIN
                FOR i IN 1..{{count}} LOOP
                    SELECT message_id INTO v_m FROM support.fn_support_add_message(
                        p_tenant_id => '{{w.Tenant}}'::uuid, p_number => {{number}}, p_author_identity_id => '{{w.Requester}}'::uuid,
                        p_author_role => 'requester', p_visibility => 'public', p_content => 'tied words ' || i, p_origin => 'web');
                    PERFORM support.fn_support_enqueue_delivery('{{w.Tenant}}'::uuid, {{number}}, 'discord_app', 'channel_message',
                        '{"content":"x"}'::jsonb, '{{key}}' || i, v_m);
                END LOOP;
            END $do$
            """);
        var rows = await db.RuntimeRowsAsync(
            "SELECT delivery_id, idempotency_key, created_at FROM support.vw_support_deliveries WHERE tenant_id = @t AND idempotency_key LIKE @k",
            ("t", w.Tenant), ("k", key + "%"));
        Assert.Equal(count, rows.Count);
        // The tie this is about: one created_at for all of them.
        Assert.Single(rows.Select(r => (DateTime)r["created_at"]!).Distinct());
        return [.. rows.OrderBy(r => int.Parse(((string)r["idempotency_key"]!)[key.Length..], System.Globalization.CultureInfo.InvariantCulture)).Select(Id)];
    }

    private Task<bool> CompleteAsync(World w, Guid delivery) =>
        db.RuntimeScalarAsync<bool>("SELECT support.fn_support_complete_delivery(@t, @d, 'discord_app', @a, '1')",
            ("t", w.Tenant), ("d", delivery), ("a", w.App));

    private Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ClaimAsync(World w, int limit = 10) =>
        db.RuntimeRowsAsync("SELECT * FROM support.fn_support_claim_deliveries(@t, 'discord_app', @a, @l, 60)",
            ("t", w.Tenant), ("a", w.App), ("l", limit));

    /// <summary>The relay defers with <paramref name="reason"/>; Support reads its wait from the code, as the service does.</summary>
    private Task<string?> DeferAsync(World w, Guid delivery, string reason) =>
        db.RuntimeScalarAsync<string>("SELECT support.fn_support_defer_delivery(@t, @d, @a, @r, @na)",
            ("t", w.Tenant), ("d", delivery), ("a", w.App), ("r", reason), ("na", DeliveryReasons.WaitOf(reason)));

    private Task<string?> FailAsync(World w, Guid delivery, string reason, bool retryable) =>
        db.RuntimeScalarAsync<string>("SELECT support.fn_support_fail_delivery(@t, @d, 'discord_app', @a, @r, @rt)",
            ("t", w.Tenant), ("d", delivery), ("a", w.App), ("r", reason), ("rt", retryable));

    private async Task<(string State, int Attempts, int Deferrals, bool Waiting, double WaitSeconds, string? LastError)> RowAsync(World w, Guid delivery)
    {
        var row = await db.RuntimeRowAsync(
            """
            SELECT state, attempts, deferrals, send_waiting_since IS NOT NULL AS waiting,
                   EXTRACT(EPOCH FROM (available_at - NOW()))::float8 AS wait_s, last_error
            FROM support.vw_support_deliveries WHERE tenant_id = @t AND delivery_id = @d
            """, ("t", w.Tenant), ("d", delivery));
        return ((string)row!["state"]!, (int)row["attempts"]!, (int)row["deferrals"]!, (bool)row["waiting"]!,
            (double)row["wait_s"]!, (string?)row["last_error"]);
    }

    /// <summary>Lets the delivery's wait run out now (the clock moving on).</summary>
    private Task DueNowAsync(Guid delivery) =>
        db.ExecuteAsync("UPDATE support.support_deliveries SET available_at = NOW() WHERE id = @d", ("d", delivery));

    private static Guid Id(IReadOnlyDictionary<string, object?> claimed) => (Guid)claimed["delivery_id"]!;

    [Fact]
    public async Task A_deferral_spends_no_attempt_waits_and_lets_another_tickets_relay_go_first()
    {
        var w = await WorldAsync();
        var first = await RelayAsync(w, await BoundTicketAsync(w));
        var other = await RelayAsync(w, await BoundTicketAsync(w));

        Assert.Equal(first, Id(Assert.Single(await ClaimAsync(w, limit: 1))));
        Assert.Equal("pending", await DeferAsync(w, first, "no_answer"));

        var deferred = await RowAsync(w, first);
        // A send with no answer: no clock (it never counts), and it holds the ticket's later relays.
        Assert.Equal(("pending", 0, 1, false, "no_answer"), (deferred.State, deferred.Attempts, deferred.Deferrals, deferred.Waiting, deferred.LastError));
        Assert.InRange(deferred.WaitSeconds, 20, 31);
        // The head of the claim order is not held by the waiting row: the next delivery goes.
        Assert.Equal(other, Id(Assert.Single(await ClaimAsync(w, limit: 1))));

        // Each wait in a row doubles, to at most five minutes.
        await DueNowAsync(first);
        Assert.Single(await ClaimAsync(w), r => Id(r) == first);
        await DeferAsync(w, first, "no_answer");
        Assert.InRange((await RowAsync(w, first)).WaitSeconds, 50, 61);
        await db.ExecuteAsync("UPDATE support.support_deliveries SET deferrals = 9, available_at = NOW() WHERE id = @d", ("d", first));
        Assert.Single(await ClaimAsync(w), r => Id(r) == first);
        await DeferAsync(w, first, "no_answer");
        Assert.InRange((await RowAsync(w, first)).WaitSeconds, 290, 301);
    }

    [Fact]
    public async Task No_answer_never_counts_and_a_failure_before_the_send_counts_once_it_has_waited_30_minutes()
    {
        var w = await WorldAsync();
        var quiet = await RelayAsync(w, await BoundTicketAsync(w));
        var presend = await RelayAsync(w, await BoundTicketAsync(w));
        await ClaimAsync(w);

        // 29 minutes into the wait: a cache miss still costs nothing.
        await DeferAsync(w, quiet, "no_answer");
        await DeferAsync(w, presend, "cache_miss");
        await db.ExecuteAsync("UPDATE support.support_deliveries SET send_waiting_since = NOW() - INTERVAL '29 minutes', available_at = NOW() WHERE id = ANY(@ids)",
            ("ids", new[] { quiet, presend }));
        Assert.Equal(2, (await ClaimAsync(w)).Count);
        await DeferAsync(w, presend, "cache_miss");
        await DeferAsync(w, quiet, "no_answer");
        Assert.Equal((0, 2), ((await RowAsync(w, presend)).Attempts, (await RowAsync(w, presend)).Deferrals));

        // 31 minutes: the same failure counts one attempt and waits its spacing; no answer still spends nothing.
        await db.ExecuteAsync("UPDATE support.support_deliveries SET send_waiting_since = NOW() - INTERVAL '31 minutes', available_at = NOW() WHERE id = ANY(@ids)",
            ("ids", new[] { quiet, presend }));
        Assert.Equal(2, (await ClaimAsync(w)).Count);
        Assert.Equal("pending", await DeferAsync(w, presend, "cache_miss"));
        Assert.Equal("pending", await DeferAsync(w, quiet, "no_answer"));

        var counted = await RowAsync(w, presend);
        Assert.Equal(("pending", 1, 0, "cache_miss"), (counted.State, counted.Attempts, counted.Deferrals, counted.LastError));
        Assert.InRange(counted.WaitSeconds, 50, 61);
        var waiting = await RowAsync(w, quiet);
        Assert.Equal(("pending", 0, 3), (waiting.State, waiting.Attempts, waiting.Deferrals));

        // No answer for hours never ends the delivery (Relay, "Don't drop, resync").
        for (var i = 0; i < 8; i++)
        {
            await db.ExecuteAsync("UPDATE support.support_deliveries SET send_waiting_since = NOW() - INTERVAL '5 hours', available_at = NOW() WHERE id = @d", ("d", quiet));
            Assert.Single(await ClaimAsync(w), r => Id(r) == quiet);
            Assert.Equal("pending", await DeferAsync(w, quiet, "bot_refused"));
        }
        Assert.Equal(("pending", 0), ((await RowAsync(w, quiet)).State, (await RowAsync(w, quiet)).Attempts));
    }

    [Fact]
    public async Task A_refused_message_waits_1_5_10_then_15_minutes_and_ends_at_the_fifth_attempt()
    {
        var w = await WorldAsync();
        var relay = await RelayAsync(w, await BoundTicketAsync(w));
        var spacing = new[] { 60.0, 300, 600, 900 };

        for (var attempt = 1; attempt <= 4; attempt++)
        {
            Assert.Single(await ClaimAsync(w), r => Id(r) == relay);
            Assert.Equal("pending", await FailAsync(w, relay, "discord 400", retryable: true));
            var row = await RowAsync(w, relay);
            Assert.Equal(attempt, row.Attempts);
            Assert.InRange(row.WaitSeconds, spacing[attempt - 1] - 10, spacing[attempt - 1] + 1);
            Assert.Empty(await ClaimAsync(w));
            await DueNowAsync(relay);
        }
        Assert.Single(await ClaimAsync(w), r => Id(r) == relay);
        Assert.Equal("failed", await FailAsync(w, relay, "discord 400", retryable: true));

        // Never handed out a sixth time.
        await DueNowAsync(relay);
        Assert.Empty(await ClaimAsync(w));
        Assert.Equal(("failed", 5), ((await RowAsync(w, relay)).State, (await RowAsync(w, relay)).Attempts));
    }

    [Fact]
    public async Task A_lease_that_ran_out_goes_again_at_no_attempt_and_never_ends_the_relay()
    {
        var w = await WorldAsync();
        var relay = await RelayAsync(w, await BoundTicketAsync(w));
        Assert.Single(await ClaimAsync(w));

        // Still leased: nobody else gets it.
        Assert.Empty(await ClaimAsync(w));

        for (var lost = 1; lost <= 7; lost++)
        {
            await db.ExecuteAsync("UPDATE support.support_deliveries SET claimed_until = NOW() - INTERVAL '1 second' WHERE id = @d", ("d", relay));
            Assert.Single(await ClaimAsync(w), r => Id(r) == relay);
            var row = await RowAsync(w, relay);
            // The lost claim's attempt carries over, and the pre-send clock starts again (as a restart forgets it).
            Assert.Equal(("claimed", 1, lost, false), (row.State, row.Attempts, row.Deferrals, row.Waiting));
        }

        // The one counted try is the one Discord answers.
        Assert.Equal("pending", await FailAsync(w, relay, "discord 400", retryable: true));
        Assert.Equal(1, (await RowAsync(w, relay)).Attempts);
    }

    [Fact]
    public async Task The_claim_answers_the_lease_the_row_holds()
    {
        var w = await WorldAsync();
        var relay = await RelayAsync(w, await BoundTicketAsync(w));

        var claimed = Assert.Single(await ClaimAsync(w));
        var held = await db.RuntimeScalarAsync<DateTime>(
            "SELECT claimed_until FROM support.vw_support_deliveries WHERE tenant_id = @t AND delivery_id = @d", ("t", w.Tenant), ("d", relay));

        Assert.Equal(held, (DateTime)claimed["claimed_until"]!);
        Assert.InRange((held - DateTime.UtcNow).TotalSeconds, 50, 61);
    }

    [Fact]
    public async Task A_tickets_relays_go_in_order_while_one_waits_and_a_refused_one_holds_nothing_back()
    {
        var w = await WorldAsync();
        var number = await BoundTicketAsync(w);
        var first = await RelayAsync(w, number);
        var second = await RelayAsync(w, number);

        // The bot took both, heard no answer on the first and left the second for later.
        Assert.Equal(2, (await ClaimAsync(w)).Count);
        await DeferAsync(w, first, "no_answer");
        await DeferAsync(w, second, "no_answer");
        await DueNowAsync(first);
        await DueNowAsync(second);

        // Only the first goes while it waits; the second follows once it is sent.
        Assert.Equal(first, Id(Assert.Single(await ClaimAsync(w))));
        Assert.Empty(await ClaimAsync(w));
        Assert.True(await db.RuntimeScalarAsync<bool>("SELECT support.fn_support_complete_delivery(@t, @d, 'discord_app', @a, '1')",
            ("t", w.Tenant), ("d", first), ("a", w.App)));
        Assert.Equal(second, Id(Assert.Single(await ClaimAsync(w))));

        // A message Discord refused waits its spacing without holding the next one (today's sync).
        var third = await RelayAsync(w, number);
        Assert.Equal("pending", await FailAsync(w, second, "discord 400", retryable: true));
        Assert.Equal(third, Id(Assert.Single(await ClaimAsync(w))));
    }

    [Fact]
    public async Task A_tickets_relays_written_in_one_transaction_go_in_the_order_they_were_written()
    {
        // Several rounds: rows that tie on created_at must not fall back to the order of their random ids.
        for (var round = 0; round < 5; round++)
        {
            var w = await WorldAsync();
            var relays = await RelaysInOneTransactionAsync(w, await BoundTicketAsync(w), 6);

            // One claim takes them all and hands them to the bot first to last.
            Assert.Equal(relays, (await ClaimAsync(w, limit: 100)).Select(Id));

            // No answer on any of them: each waits, and only the first goes until it is sent, then the next.
            foreach (var relay in relays)
            {
                await DeferAsync(w, relay, "no_answer");
                await DueNowAsync(relay);
            }
            foreach (var relay in relays)
            {
                Assert.Equal(relay, Id(Assert.Single(await ClaimAsync(w, limit: 100))));
                Assert.True(await CompleteAsync(w, relay));
            }
            Assert.Empty(await ClaimAsync(w, limit: 100));
        }
    }

    [Fact]
    public async Task One_at_a_time_the_claim_takes_a_tickets_relays_written_in_one_transaction_first_to_last()
    {
        for (var round = 0; round < 3; round++)
        {
            var w = await WorldAsync();
            var relays = await RelaysInOneTransactionAsync(w, await BoundTicketAsync(w), 6);

            foreach (var relay in relays)
            {
                Assert.Equal(relay, Id(Assert.Single(await ClaimAsync(w, limit: 1))));
                // The rest of the ticket's relays wait while it is out with the bot.
                Assert.Empty(await ClaimAsync(w, limit: 100));
                Assert.True(await CompleteAsync(w, relay));
            }
        }
    }

    [Fact]
    public async Task Channel_gone_ends_the_binding_and_the_tickets_waiting_relays_and_the_ticket_stays_open()
    {
        var w = await WorldAsync();
        var number = await BoundTicketAsync(w);
        var sent = await RelayAsync(w, number);
        var owed = await RelayAsync(w, number);
        var elsewhere = await RelayAsync(w, await BoundTicketAsync(w));

        Assert.Equal(sent, Id(Assert.Single(await ClaimAsync(w, limit: 1))));
        Assert.Equal("failed", await FailAsync(w, sent, "channel_gone", retryable: true));

        Assert.Equal(("failed", "channel_gone"), ((await RowAsync(w, sent)).State, (await RowAsync(w, sent)).LastError));
        Assert.Equal(("failed", "channel_deleted"), ((await RowAsync(w, owed)).State, (await RowAsync(w, owed)).LastError));
        Assert.Equal("pending", (await RowAsync(w, elsewhere)).State);

        var binding = await db.RuntimeRowAsync(
            "SELECT is_live, unbound_reason FROM support.vw_support_transport_bindings WHERE tenant_id = @t AND number = @n", ("t", w.Tenant), ("n", number));
        Assert.Equal((false, "channel_deleted"), ((bool)binding!["is_live"]!, (string?)binding["unbound_reason"]));
        Assert.Equal("open", await db.StatusAsync(w.Tenant, number));
        Assert.Equal(2L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_messages m JOIN support.support_tickets k ON k.id = m.ticket_id WHERE k.tenant_id = @t AND k.number = @n",
            ("t", w.Tenant), ("n", number)));
        Assert.Equal(1L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_ticket_events e JOIN support.support_tickets k ON k.id = e.ticket_id " +
            "WHERE k.tenant_id = @t AND k.number = @n AND e.kind = 'transport_unbound' AND e.note = 'channel_deleted'",
            ("t", w.Tenant), ("n", number)));
    }

    [Fact]
    public async Task A_deferral_is_refused_for_a_row_the_relay_doesnt_hold_or_a_reason_that_isnt_a_code()
    {
        var w = await WorldAsync();
        var relay = await RelayAsync(w, await BoundTicketAsync(w));

        var unclaimed = await SupportDatabaseFixture.RefusedAsync(() => DeferAsync(w, relay, "no_answer"));
        Assert.Equal(("SU404", "delivery_not_found"), (unclaimed.SqlState, unclaimed.MessageText));

        await ClaimAsync(w);
        var anotherApp = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeScalarAsync<string>(
            "SELECT support.fn_support_defer_delivery(@t, @d, @a, 'no_answer', 'send')", ("t", w.Tenant), ("d", relay), ("a", w.App + 1)));
        Assert.Equal("delivery_not_found", anotherApp.MessageText);
        foreach (var reason in new[] { "Channel 123 isn't cached", "", "NO_ANSWER", new string('a', 65) })
        {
            var text = await SupportDatabaseFixture.RefusedAsync(() => DeferAsync(w, relay, reason));
            Assert.Equal(("SU422", "delivery_invalid"), (text.SqlState, text.MessageText));
        }
        Assert.Equal(("claimed", 1), ((await RowAsync(w, relay)).State, (await RowAsync(w, relay)).Attempts));
    }

    [Fact]
    public async Task A_deferral_with_an_unknown_wait_is_refused()
    {
        var w = await WorldAsync();
        var relay = await RelayAsync(w, await BoundTicketAsync(w));
        await ClaimAsync(w);

        var unknown = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeScalarAsync<string>(
            "SELECT support.fn_support_defer_delivery(@t, @d, @a, 'no_answer', 'later')", ("t", w.Tenant), ("d", relay), ("a", w.App)));
        Assert.Equal(("SU422", "delivery_invalid"), (unknown.SqlState, unknown.MessageText));
    }

    [Fact]
    public async Task A_lease_that_ran_out_long_ago_doesnt_spend_the_next_failure_before_the_send()
    {
        var w = await WorldAsync();
        var relay = await RelayAsync(w, await BoundTicketAsync(w));
        Assert.Single(await ClaimAsync(w));

        // The bot was down through a deploy: its lease ran out 40 minutes ago. Back, it can't find the channel yet.
        await db.ExecuteAsync("UPDATE support.support_deliveries SET claimed_until = NOW() - INTERVAL '40 minutes' WHERE id = @d", ("d", relay));
        Assert.Single(await ClaimAsync(w));
        await DeferAsync(w, relay, "cache_miss");

        var row = await RowAsync(w, relay);
        Assert.Equal(("pending", 0, 2, true), (row.State, row.Attempts, row.Deferrals, row.Waiting));
    }

    [Fact]
    public async Task A_send_with_no_answer_and_a_refused_message_each_start_the_pre_send_clock_again()
    {
        var w = await WorldAsync();
        var afterSilence = await RelayAsync(w, await BoundTicketAsync(w));
        var afterRefusal = await RelayAsync(w, await BoundTicketAsync(w));
        Assert.Equal(2, (await ClaimAsync(w)).Count);

        // A cache miss 25 minutes ago, then a send nobody answered (afterSilence) or Discord refused (afterRefusal).
        await DeferAsync(w, afterSilence, "cache_miss");
        await DeferAsync(w, afterRefusal, "cache_miss");
        await db.ExecuteAsync("UPDATE support.support_deliveries SET send_waiting_since = NOW() - INTERVAL '35 minutes', available_at = NOW() WHERE id = ANY(@ids)",
            ("ids", new[] { afterSilence, afterRefusal }));
        Assert.Equal(2, (await ClaimAsync(w)).Count);
        await DeferAsync(w, afterSilence, "no_answer");
        Assert.Equal("pending", await FailAsync(w, afterRefusal, "discord 400", retryable: true));

        // The next failure before the send is a first one again: it waits, it doesn't count.
        await DueNowAsync(afterSilence);
        await DueNowAsync(afterRefusal);
        Assert.Equal(2, (await ClaimAsync(w)).Count);
        await DeferAsync(w, afterSilence, "cache_miss");
        await DeferAsync(w, afterRefusal, "file_read");

        var silence = await RowAsync(w, afterSilence);
        Assert.Equal(("pending", 0, true), (silence.State, silence.Attempts, silence.Waiting));
        var refusal = await RowAsync(w, afterRefusal);
        Assert.Equal(("pending", 1, 1, true), (refusal.State, refusal.Attempts, refusal.Deferrals, refusal.Waiting));
    }

    [Fact]
    public async Task Past_its_30_minutes_each_failure_before_the_send_counts_until_the_fifth_ends_it()
    {
        var w = await WorldAsync();
        var relay = await RelayAsync(w, await BoundTicketAsync(w));
        Assert.Single(await ClaimAsync(w));
        await DeferAsync(w, relay, "file_read");
        await db.ExecuteAsync("UPDATE support.support_deliveries SET send_waiting_since = NOW() - INTERVAL '31 minutes' WHERE id = @d", ("d", relay));

        for (var attempt = 1; attempt <= 4; attempt++)
        {
            await DueNowAsync(relay);
            Assert.Single(await ClaimAsync(w), r => Id(r) == relay);
            Assert.Equal("pending", await DeferAsync(w, relay, "file_read"));
            Assert.Equal(attempt, (await RowAsync(w, relay)).Attempts);
        }
        await DueNowAsync(relay);
        Assert.Single(await ClaimAsync(w), r => Id(r) == relay);
        Assert.Equal("failed", await DeferAsync(w, relay, "file_read"));
    }

    [Fact]
    public async Task A_failure_before_the_send_holds_none_of_the_tickets_later_relays()
    {
        var w = await WorldAsync();
        var number = await BoundTicketAsync(w);
        var first = await RelayAsync(w, number);
        var second = await RelayAsync(w, number);

        Assert.Equal(first, Id(Assert.Single(await ClaimAsync(w, limit: 1))));
        await DeferAsync(w, first, "file_read");

        Assert.Equal(second, Id(Assert.Single(await ClaimAsync(w))));
    }

    [Fact]
    public async Task Channel_gone_after_the_ticket_was_bound_again_spares_the_new_channel_and_its_relays()
    {
        var w = await WorldAsync();
        var number = await BoundTicketAsync(w);
        var first = await RelayAsync(w, number);
        var second = await RelayAsync(w, number);
        Assert.Equal(2, (await ClaimAsync(w)).Count);

        // The first report ends the old channel; staff bind a new one and reply there; then the second, late report.
        Assert.Equal("failed", await FailAsync(w, first, "channel_gone", retryable: false));
        var channel = 940_000_000_000_000_000 + SupportDatabaseFixture.Unique();
        await db.RuntimeExecuteAsync("SELECT support.fn_support_bind_transport(@t, @n, @a, 930000000000000001, @c)",
            ("t", w.Tenant), ("n", number), ("a", w.App), ("c", channel));
        var reply = await RelayAsync(w, number);
        Assert.Equal("failed", await FailAsync(w, second, "channel_gone", retryable: false));

        Assert.Equal("pending", (await RowAsync(w, reply)).State);
        Assert.True(await db.RuntimeScalarAsync<bool>(
            "SELECT is_live FROM support.vw_support_transport_bindings WHERE tenant_id = @t AND number = @n AND channel_id = @c",
            ("t", w.Tenant), ("n", number), ("c", channel)));
    }

    [Fact]
    public async Task Support_or_its_store_not_answering_a_file_read_waits_with_no_cap()
    {
        var w = await WorldAsync();
        var relay = await RelayAsync(w, await BoundTicketAsync(w));
        Assert.Single(await ClaimAsync(w));
        await DeferAsync(w, relay, DeliveryReasons.SupportNoAnswer);

        // An outage of the store well past 30 minutes: the delivery keeps waiting, it is never counted or ended.
        for (var i = 0; i < 7; i++)
        {
            await db.ExecuteAsync("UPDATE support.support_deliveries SET send_waiting_since = NOW() - INTERVAL '65 minutes', available_at = NOW() WHERE id = @d", ("d", relay));
            Assert.Single(await ClaimAsync(w), r => Id(r) == relay);
            Assert.Equal("pending", await DeferAsync(w, relay, DeliveryReasons.SupportNoAnswer));
        }
        Assert.Equal(("pending", 0), ((await RowAsync(w, relay)).State, (await RowAsync(w, relay)).Attempts));
    }

    [Fact]
    public async Task A_pre_send_failure_after_an_hour_of_only_no_answers_counts_at_once_as_todays_sync_does()
    {
        // Pinned on purpose (third adversary, 2026-11-25): a pre-send wait STARTS the 30-minute clock when none runs
        // (it never counts itself), so the first answered pre-send failure after it counts with no grace. Today's sync does
        // the same (the previous relay.Waits: the first failure of any kind starts the window). A change here is a
        // decision, not a drift.
        var w = await WorldAsync();
        var relay = await RelayAsync(w, await BoundTicketAsync(w));
        Assert.Single(await ClaimAsync(w));
        Assert.Equal("pending", await DeferAsync(w, relay, DeliveryReasons.SupportNoAnswer));
        await db.ExecuteAsync("UPDATE support.support_deliveries SET send_waiting_since = NOW() - INTERVAL '65 minutes', available_at = NOW() WHERE id = @d", ("d", relay));
        Assert.Single(await ClaimAsync(w), r => Id(r) == relay);

        Assert.Equal("pending", await DeferAsync(w, relay, DeliveryReasons.CacheMiss));

        Assert.Equal(1, (await RowAsync(w, relay)).Attempts);
    }
}
