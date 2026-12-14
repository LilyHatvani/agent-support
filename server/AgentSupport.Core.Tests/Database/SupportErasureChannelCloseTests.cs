using System.Text.Json;
using AgentSupport.Client.Wire;
using Xunit;

namespace AgentSupport.Core.Tests.Database;

/// <summary>
/// An erasure and the channel close the relay still owes (the schema migrations
/// fn_support_run_erasure, fn_support_complete_delivery, fn_support_fail_delivery):
/// redacting a Discord-tainted ticket clears its binding's ids, so a pending close takes the channel's ids into its
/// payload first and the bot can still delete the channel and the erased person's words in it; the ids leave the payload
/// once the close is delivered or finally fails; a held ticket is skipped whole until its hold lapses.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class SupportErasureChannelCloseTests(SupportDatabaseFixture db) : IClassFixture<SupportDatabaseFixture>
{
    private sealed record Arranged(Guid Tenant, string Subject, long App, Guid Ticket, long Number, long Guild, long Channel, Guid Close, Guid Job, Guid Message);

    /// <summary>A person's Discord-bound ticket, closed on the web with its channel close still owed, and their erasure requested.</summary>
    private async Task<Arranged> ArrangeAsync(bool held = false, Func<long, string>? closePayload = null)
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        var subject = $"sub-{SupportDatabaseFixture.Unique()}";
        var person = await db.IdentityAsync(tenant, issuer, subject);
        var app = 920_000_000_000_000_000 + SupportDatabaseFixture.Unique();
        long guild = 930_000_000_000_000_000 + SupportDatabaseFixture.Unique(), channel = 940_000_000_000_000_000 + SupportDatabaseFixture.Unique();
        await db.RuntimeExecuteAsync("SELECT support.fn_support_set_delivery_owner(@t, 'discord', @a)", ("t", tenant), ("a", app));
        var (ticket, number) = await db.TicketAsync(tenant, person);
        await db.RuntimeExecuteAsync("SELECT support.fn_support_bind_transport(@t, @n, @a, @g, @c)",
            ("t", tenant), ("n", number), ("a", app), ("g", guild), ("c", channel));
        var message = (Guid)(await db.MessageAsync(tenant, number, person, "requester", content: "my words in the channel"))["message_id"]!;
        if (held)
            await db.ExecuteAsync("UPDATE support.support_tickets SET legal_hold_until = NOW() + INTERVAL '30 days', legal_hold_reason = 'billing' WHERE id = @k",
                ("k", ticket));
        var close = (Guid)(await db.RuntimeRowAsync(
            "SELECT * FROM support.fn_support_enqueue_delivery(@t, @n, 'discord_app', 'channel_close', @p::jsonb, @k)",
            ("t", tenant), ("n", number), ("p", (closePayload ?? FanOutClose)(number)), ("k", $"dx-{SupportDatabaseFixture.Unique()}")))!["delivery_id"]!;
        var job = (Guid)(await db.RuntimeRowAsync("SELECT * FROM support.fn_support_request_erasure(@t, @s, 'platform')",
            ("t", tenant), ("s", subject)))!["job_id"]!;
        return new Arranged(tenant, subject, app, ticket, number, guild, channel, close, job, message);
    }

    /// <summary>The close as SupportFanOut enqueues it (closing a bound ticket on the web): the wire record, default options.</summary>
    private static string FanOutClose(long number) =>
        JsonSerializer.Serialize(new RelayChannelClose { TicketNumber = number, Reason = "closed" });

    private Task RunAsync(Arranged a) => db.RuntimeRowAsync("SELECT * FROM support.fn_support_run_erasure(@t, @j)", ("t", a.Tenant), ("j", a.Job));

    private async Task<(string State, JsonElement Payload)> CloseAsync(Arranged a)
    {
        var row = await db.RuntimeRowAsync(
            "SELECT state, payload::text AS payload FROM support.vw_support_deliveries WHERE tenant_id = @t AND delivery_id = @d", ("t", a.Tenant), ("d", a.Close));
        return ((string)row!["state"]!, JsonDocument.Parse((string)row["payload"]!).RootElement.Clone());
    }

    private Task<IReadOnlyDictionary<string, object?>?> BindingAsync(Arranged a) =>
        db.RuntimeRowAsync(
            "SELECT is_live, guild_id, channel_id FROM support.vw_support_transport_bindings WHERE tenant_id = @t AND number = @n",
            ("t", a.Tenant), ("n", a.Number));

    [Fact]
    public async Task An_owed_close_takes_its_channel_before_the_binding_loses_it_and_lets_go_once_delivered()
    {
        var a = await ArrangeAsync();

        await RunAsync(a);

        // The binding is cleared as today (fn_anonymize_user_tickets); the close still knows the channel it deletes.
        var binding = await BindingAsync(a);
        Assert.Equal(false, binding!["is_live"]);
        Assert.Null(binding["guild_id"]);
        Assert.Null(binding["channel_id"]);
        var (state, payload) = await CloseAsync(a);
        Assert.Equal("pending", state);
        Assert.Equal(a.Channel, payload.GetProperty("channelId").GetInt64());
        Assert.Equal(a.Guild, payload.GetProperty("guildId").GetInt64());
        Assert.Equal(a.Number, payload.GetProperty("ticketNumber").GetInt64());

        // The bot claims it (its own application's row) and reports it delivered: the ids go.
        var claimed = Assert.Single(await db.RuntimeRowsAsync(
            "SELECT * FROM support.fn_support_claim_deliveries(@t, 'discord_app', @a, 10)", ("t", a.Tenant), ("a", a.App)));
        Assert.Equal(a.Close, claimed["delivery_id"]);
        Assert.True(await db.RuntimeScalarAsync<bool>(
            "SELECT support.fn_support_complete_delivery(@t, @d, 'discord_app', @a, @r)", ("t", a.Tenant), ("d", a.Close), ("a", a.App), ("r", a.Channel.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        var (delivered, after) = await CloseAsync(a);
        Assert.Equal("delivered", delivered);
        Assert.False(after.TryGetProperty("channelId", out _));
        Assert.False(after.TryGetProperty("guildId", out _));
        // The bot reported the channel's id as its delivered ref; the row records the fixed 'closed' instead.
        Assert.Equal("closed", await DeliveredRefAsync(a));
        Assert.Equal(0L, await TracesAsync(a));
    }

    [Fact]
    public async Task A_close_that_finally_fails_lets_go_of_its_channel_too()
    {
        var a = await ArrangeAsync();
        await RunAsync(a);
        await ClaimAsync(a);
        var channel = a.Channel.ToString(System.Globalization.CultureInfo.InvariantCulture);

        // A retryable failure whose reason names the channel: retried with the ids kept, the reason a fixed one.
        Assert.Equal("pending", await FailAsync(a, $"channel {channel} unavailable", retryable: true));
        var (_, retrying) = await CloseAsync(a);
        Assert.Equal(a.Channel, retrying.GetProperty("channelId").GetInt64());
        Assert.Equal("close_failed", await LastErrorAsync(a));

        // Its backoff over, claimed again and failed for good: the ids go, and the reason still names no channel.
        await db.ExecuteAsync("UPDATE support.support_deliveries SET available_at = NOW() - INTERVAL '1 second' WHERE id = @d", ("d", a.Close));
        await ClaimAsync(a);
        Assert.Equal("failed", await FailAsync(a, $"missing permissions on {channel}", retryable: false));

        var (_, payload) = await CloseAsync(a);
        Assert.False(payload.TryGetProperty("channelId", out _));
        Assert.Equal("close_failed", await LastErrorAsync(a));
        Assert.Equal(0L, await TracesAsync(a));
    }

    [Fact]
    public async Task A_close_the_fan_out_enqueued_names_no_channel_and_one_with_null_ids_still_takes_it()
    {
        // The fan-out's close carries no channel keys at all (they are the erasure's alone).
        Assert.DoesNotContain("channelId", FanOutClose(1), StringComparison.Ordinal);

        // A close stored with explicit nulls (written before the wire left them out) is owed its channel just the same.
        var a = await ArrangeAsync(closePayload: n => $$"""{"ticketNumber": {{n}}, "reason": "closed", "channelId": null, "guildId": null}""");
        await RunAsync(a);
        var (_, payload) = await CloseAsync(a);
        Assert.Equal(a.Channel, payload.GetProperty("channelId").GetInt64());

        await ClaimAsync(a);
        Assert.True(await db.RuntimeScalarAsync<bool>(
            "SELECT support.fn_support_complete_delivery(@t, @d, 'discord_app', @a, @r)", ("t", a.Tenant), ("d", a.Close), ("a", a.App),
            ("r", a.Channel.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        Assert.Equal("closed", await DeliveredRefAsync(a));
        Assert.Equal(0L, await TracesAsync(a));
    }

    [Fact]
    public async Task A_close_claimed_before_the_erasure_still_takes_its_channel()
    {
        var a = await ArrangeAsync();
        // The bot holds the close (its lease running) when the erasure runs.
        var claimed = Assert.Single(await ClaimAsync(a));
        Assert.DoesNotContain("channelId", (string)claimed["payload"]!, StringComparison.Ordinal);

        await RunAsync(a);

        // The binding lost the ids; the claimed row has them, for the bot's route to read again (BotRoutes.Claim).
        Assert.Null((await BindingAsync(a))!["channel_id"]);
        var (state, payload) = await CloseAsync(a);
        Assert.Equal("claimed", state);
        Assert.Equal(a.Channel, payload.GetProperty("channelId").GetInt64());
        Assert.Equal(a.Guild, payload.GetProperty("guildId").GetInt64());
    }

    [Fact]
    public async Task A_close_without_an_erasures_ids_keeps_the_bots_reason_and_records_closed_as_its_ref()
    {
        var a = await ArrangeAsync(held: true);
        await RunAsync(a);
        await ClaimAsync(a);
        Assert.Equal("pending", await FailAsync(a, "rate limited", retryable: true));
        Assert.Equal("rate limited", await LastErrorAsync(a));

        await db.ExecuteAsync("UPDATE support.support_deliveries SET available_at = NOW() - INTERVAL '1 second' WHERE id = @d", ("d", a.Close));
        await ClaimAsync(a);
        Assert.True(await db.RuntimeScalarAsync<bool>(
            "SELECT support.fn_support_complete_delivery(@t, @d, 'discord_app', @a, @r)", ("t", a.Tenant), ("d", a.Close), ("a", a.App),
            ("r", a.Channel.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        // A close's ref is of no use: whatever the bot reports (the channel's own id, as the wire allows), it is 'closed'.
        Assert.Equal("closed", await DeliveredRefAsync(a));
    }

    [Fact]
    public async Task An_erasure_leaves_no_Discord_id_the_relay_recorded_for_a_close_or_the_persons_own_relayed_message()
    {
        var a = await ArrangeAsync();
        var posted = 960_000_000_000_000_000 + SupportDatabaseFixture.Unique();
        var relay = await DeliverBeforeTheErasureAsync(a, posted);

        await RunAsync(a);

        Assert.Null(await RefOfAsync(a, relay));
        Assert.Null(await DeliveredRefAsync(a));
        foreach (var id in new[] { a.Channel, posted })
            Assert.Equal(0L, await db.ScalarAsync<long>(
                "SELECT count(*) FROM support.support_deliveries d WHERE d.tenant_id = @t AND row_to_json(d)::text LIKE '%' || @x || '%'",
                ("t", a.Tenant), ("x", id.ToString(System.Globalization.CultureInfo.InvariantCulture))));
    }

    [Fact]
    public async Task A_held_tickets_relay_keeps_its_refs_until_the_hold_lapses()
    {
        var a = await ArrangeAsync(held: true);
        var posted = 960_000_000_000_000_000 + SupportDatabaseFixture.Unique();
        var relay = await DeliverBeforeTheErasureAsync(a, posted);

        await RunAsync(a);
        Assert.Equal(posted.ToString(System.Globalization.CultureInfo.InvariantCulture), await RefOfAsync(a, relay));

        await db.ExecuteAsync("UPDATE support.support_tickets SET legal_hold_until = NOW() - INTERVAL '1 minute' WHERE id = @k", ("k", a.Ticket));
        await RunAsync(a);
        Assert.Null(await RefOfAsync(a, relay));
        Assert.Null(await DeliveredRefAsync(a));
    }

    /// <summary>
    /// The person's message relayed (Discord answered <paramref name="posted"/>) and the owed close delivered, both before
    /// the erasure runs. The close's ref is put back to the channel's id, as a build before every close recorded 'closed'
    /// stored it.
    /// </summary>
    private async Task<Guid> DeliverBeforeTheErasureAsync(Arranged a, long posted)
    {
        var relay = (Guid)(await db.RuntimeRowAsync(
            "SELECT * FROM support.fn_support_enqueue_delivery(@t, @n, 'discord_app', 'channel_message', @p::jsonb, @k, @m)",
            ("t", a.Tenant), ("n", a.Number), ("p", """{"content":"my words in the channel"}"""), ("k", $"relay-{SupportDatabaseFixture.Unique()}"),
            ("m", a.Message)))!["delivery_id"]!;
        Assert.Equal(2, (await ClaimAsync(a)).Count);
        var channel = a.Channel.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var (delivery, reported) in new[] { (relay, posted.ToString(System.Globalization.CultureInfo.InvariantCulture)), (a.Close, channel) })
            Assert.True(await db.RuntimeScalarAsync<bool>(
                "SELECT support.fn_support_complete_delivery(@t, @d, 'discord_app', @a, @r)", ("t", a.Tenant), ("d", delivery), ("a", a.App), ("r", reported)));
        Assert.Equal("closed", await DeliveredRefAsync(a));
        await db.ExecuteAsync("UPDATE support.support_deliveries SET delivered_ref = @r WHERE id = @d", ("r", channel), ("d", a.Close));
        return relay;
    }

    private Task<string?> RefOfAsync(Arranged a, Guid delivery) =>
        db.RuntimeScalarAsync<string>("SELECT delivered_ref FROM support.vw_support_deliveries WHERE tenant_id = @t AND delivery_id = @d",
            ("t", a.Tenant), ("d", delivery));

    private async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ClaimAsync(Arranged a) =>
        await db.RuntimeRowsAsync("SELECT delivery_id, payload::text AS payload FROM support.fn_support_claim_deliveries(@t, 'discord_app', @a, 10)",
            ("t", a.Tenant), ("a", a.App));

    private Task<string?> FailAsync(Arranged a, string reason, bool retryable) =>
        db.RuntimeScalarAsync<string>("SELECT support.fn_support_fail_delivery(@t, @d, 'discord_app', @a, @r, @x)",
            ("t", a.Tenant), ("d", a.Close), ("a", a.App), ("r", reason), ("x", retryable));

    private Task<string?> DeliveredRefAsync(Arranged a) =>
        db.RuntimeScalarAsync<string>("SELECT delivered_ref FROM support.vw_support_deliveries WHERE tenant_id = @t AND delivery_id = @d",
            ("t", a.Tenant), ("d", a.Close));

    private Task<string?> LastErrorAsync(Arranged a) =>
        db.RuntimeScalarAsync<string>("SELECT last_error FROM support.vw_support_deliveries WHERE tenant_id = @t AND delivery_id = @d",
            ("t", a.Tenant), ("d", a.Close));

    /// <summary>Rows of the tenant's outbox still naming the channel anywhere: payload, delivered ref, last error.</summary>
    private Task<long> TracesAsync(Arranged a) =>
        db.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_deliveries WHERE tenant_id = @t " +
            "AND (payload::text || COALESCE(delivered_ref, '') || COALESCE(last_error, '')) LIKE '%' || @c || '%'",
            ("t", a.Tenant), ("c", a.Channel.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public async Task A_held_ticket_keeps_its_channel_until_the_hold_lapses_then_the_close_carries_it()
    {
        var a = await ArrangeAsync(held: true);

        await RunAsync(a);

        // Skipped whole: the binding keeps its ids, the close needs none of its own.
        var binding = await BindingAsync(a);
        Assert.Equal(true, binding!["is_live"]);
        Assert.Equal(a.Channel, binding["channel_id"]);
        var (state, payload) = await CloseAsync(a);
        Assert.Equal("pending", state);
        Assert.False(payload.TryGetProperty("channelId", out _));

        // The hold lapses; the re-run redacts the ticket and the close takes the channel.
        await db.ExecuteAsync("UPDATE support.support_tickets SET legal_hold_until = NOW() - INTERVAL '1 minute' WHERE id = @k", ("k", a.Ticket));
        await RunAsync(a);
        Assert.Null((await BindingAsync(a))!["channel_id"]);
        var (rerunState, rerunPayload) = await CloseAsync(a);
        Assert.Equal("pending", rerunState);
        Assert.Equal(a.Channel, rerunPayload.GetProperty("channelId").GetInt64());
    }
}
