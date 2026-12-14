using System.Net;
using AgentSupport.Client;
using AgentSupport.Client.Wire;
using AgentSupport.Core.Tests.Database;
using AgentSupport.Api.Tests.Support;
using Xunit;

namespace AgentSupport.Api.Tests;

/// <summary>
/// The bot's relay routes keep today's sync rules (route half): the claim tells
/// The bot the lease the row holds, a deferral spends no attempt and takes a code, never text, and "channel gone" marks the
/// channel deleted while the ticket stays open. Its own database per test: a claim drains every row the bot's application
/// owns.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class RelayParityRouteTests : IAsyncLifetime
{
    private const string Svc = "/api/internal/helpdesk/tenants/main";
    private static readonly Guid Tenant = SupportDatabaseFixture.IntegratedTenantId;

    private readonly SupportDatabaseFixture _database = new();

    public async ValueTask InitializeAsync() => await _database.InitializeAsync();

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    /// <summary>The integrated tenant active with the bot as its delivery owner, and a ticket bound to a channel with <paramref name="relays"/> owed.</summary>
    private async Task<(long Number, Guid[] Relays)> ArrangeAsync(SupportApiFactory api, int relays)
    {
        await api.ActivateAsync();
        await _database.RuntimeExecuteAsync("SELECT support.fn_support_set_delivery_owner(@t, 'discord', @a)",
            ("t", Tenant), ("a", (long)SupportApiFactory.BotApplication));
        var person = await _database.IdentityAsync(Tenant, SupportDatabaseFixture.IntegratedIssuer, $"c{SupportDatabaseFixture.Unique()}");
        var (_, number) = await _database.TicketAsync(Tenant, person);
        await _database.RuntimeExecuteAsync("SELECT support.fn_support_bind_transport(@t, @n, @a, @g, @c)",
            ("t", Tenant), ("n", number), ("a", (long)SupportApiFactory.BotApplication),
            ("g", 930_000_000_000_000_000 + SupportDatabaseFixture.Unique()), ("c", 940_000_000_000_000_000 + SupportDatabaseFixture.Unique()));
        var ids = new Guid[relays];
        for (var i = 0; i < relays; i++)
        {
            var message = (Guid)(await _database.MessageAsync(Tenant, number, person, "requester", content: $"words {i}"))["message_id"]!;
            ids[i] = (Guid)(await _database.RuntimeRowAsync(
                "SELECT * FROM support.fn_support_enqueue_delivery(@t, @n, 'discord_app', 'channel_message', @p::jsonb, @k, @m)",
                ("t", Tenant), ("n", number), ("p", System.Text.Json.JsonSerializer.Serialize(new RelayChannelMessage
                {
                    TicketNumber = number, MessageSeq = i + 1, AuthorRole = "requester", IsAssistant = false, Content = $"words {i}", AttachmentIds = [],
                })), ("k", $"msg:{message}"), ("m", message)))!["delivery_id"]!;
        }
        return (number, ids);
    }

    private Task<IReadOnlyDictionary<string, object?>?> RowAsync(Guid delivery) =>
        _database.RuntimeRowAsync(
            "SELECT state, attempts, deferrals, claimed_until, last_error FROM support.vw_support_deliveries WHERE tenant_id = @t AND delivery_id = @d",
            ("t", Tenant), ("d", delivery));

    [Fact]
    public async Task The_claim_tells_the_lease_the_row_holds_and_a_deferral_spends_no_attempt()
    {
        await using var api = new SupportApiFactory(_database);
        var (_, relays) = await ArrangeAsync(api, relays: 1);
        // The API's clock is not the database's: the lease must come from the row, never from the host.
        api.Clock.Advance(TimeSpan.FromHours(3));
        using var bot = api.Service(SupportServiceCallers.Bot, SupportApiFactory.BotSecret);

        var claim = await bot.PostJsonAsync($"{Svc}/deliveries/claim", new DeliveryClaimRequest(SupportApiFactory.BotApplication, 10));
        var told = Assert.Single((await claim.JsonAsync()).GetProperty("deliveries").EnumerateArray()).GetProperty("claimedUntil").GetDateTimeOffset();
        var held = (DateTime)(await RowAsync(relays[0]))!["claimed_until"]!;
        Assert.Equal(new DateTimeOffset(DateTime.SpecifyKind(held, DateTimeKind.Utc)), told.ToUniversalTime());

        // A reason that isn't a code never reaches the row.
        var text = await bot.PostJsonAsync($"{Svc}/deliveries/{relays[0]}/deferred", new { reason = "Channel 940 isn't in the cache" });
        Assert.Equal(HttpStatusCode.BadRequest, text.StatusCode);
        Assert.Equal("claimed", (await RowAsync(relays[0]))!["state"]);

        var deferred = await bot.PostJsonAsync($"{Svc}/deliveries/{relays[0]}/deferred", new DeliveryDeferredRequest(DeliveryReasons.NoAnswer));
        Assert.Equal(HttpStatusCode.NoContent, deferred.StatusCode);
        var row = await RowAsync(relays[0]);
        Assert.Equal(("pending", 0, 1, DeliveryReasons.NoAnswer), ((string)row!["state"]!, (int)row["attempts"]!, (int)row["deferrals"]!, (string?)row["last_error"]));

        // Deferred again while it isn't the bot's: the uniform not found.
        var again = await bot.PostJsonAsync($"{Svc}/deliveries/{relays[0]}/deferred", new DeliveryDeferredRequest(DeliveryReasons.NoAnswer));
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
    }

    [Fact]
    public async Task Channel_gone_marks_the_channel_deleted_ends_the_owed_relays_and_leaves_the_ticket_open()
    {
        await using var api = new SupportApiFactory(_database);
        var (number, relays) = await ArrangeAsync(api, relays: 2);
        using var bot = api.Service(SupportServiceCallers.Bot, SupportApiFactory.BotSecret);

        var claim = await bot.PostJsonAsync($"{Svc}/deliveries/claim", new DeliveryClaimRequest(SupportApiFactory.BotApplication, 1));
        Assert.Equal(relays[0], Assert.Single((await claim.JsonAsync()).GetProperty("deliveries").EnumerateArray()).GetProperty("id").GetGuid());
        var gone = await bot.PostJsonAsync($"{Svc}/deliveries/{relays[0]}/failed", new DeliveryFailedRequest(DeliveryReasons.ChannelGone, Retryable: true));
        Assert.Equal(HttpStatusCode.NoContent, gone.StatusCode);

        Assert.Equal(("failed", DeliveryReasons.ChannelGone), ((string)(await RowAsync(relays[0]))!["state"]!, (string?)(await RowAsync(relays[0]))!["last_error"]));
        Assert.Equal(("failed", DeliveryReasons.ChannelDeleted), ((string)(await RowAsync(relays[1]))!["state"]!, (string?)(await RowAsync(relays[1]))!["last_error"]));
        var binding = await _database.RuntimeRowAsync(
            "SELECT is_live, unbound_reason FROM support.vw_support_transport_bindings WHERE tenant_id = @t AND number = @n", ("t", Tenant), ("n", number));
        Assert.Equal((false, "channel_deleted"), ((bool)binding!["is_live"]!, (string?)binding["unbound_reason"]));
        Assert.Equal("open", await _database.StatusAsync(Tenant, number));
        Assert.Empty((await (await bot.PostJsonAsync($"{Svc}/deliveries/claim", new DeliveryClaimRequest(SupportApiFactory.BotApplication, 10))).JsonAsync())
            .GetProperty("deliveries").EnumerateArray());
    }
}
