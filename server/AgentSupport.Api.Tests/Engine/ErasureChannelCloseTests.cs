using System.Net;
using System.Text.Json;
using AgentSupport.Client;
using AgentSupport.Client.Wire;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Tests.Database;
using AgentSupport.Api.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentSupport.Api.Tests;

/// <summary>
/// The bot's relay over an erased person's Discord ticket (<c>deliveries/claim</c>, <c>…/delivered</c>): the
/// erasure clears the binding's ids, and the channel close the relay still owed carries the channel itself, so the bot
/// claims it for an unbound ticket, deletes the channel, and reports it delivered. Its own database: the claim drains every
/// row the bot's application owns.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class ErasureChannelCloseTests : IAsyncLifetime
{
    private const string Svc = "/api/internal/helpdesk/tenants/main";

    private readonly SupportDatabaseFixture _database = new();

    public async ValueTask InitializeAsync() => await _database.InitializeAsync();

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    [Fact]
    public async Task The_bot_still_closes_an_erased_persons_channel_the_relay_owed_and_reports_it_delivered()
    {
        await using var api = new SupportApiFactory(_database);
        await api.ActivateAsync();
        var tenant = SupportDatabaseFixture.IntegratedTenantId;
        await _database.RuntimeExecuteAsync("SELECT support.fn_support_set_delivery_owner(@t, 'discord', @a)",
            ("t", tenant), ("a", (long)SupportApiFactory.BotApplication));

        // A person's ticket bound to a Discord channel, closed on the web: its channel close is owed.
        var sub = $"c{SupportDatabaseFixture.Unique()}";
        var person = await _database.IdentityAsync(tenant, SupportDatabaseFixture.IntegratedIssuer, sub);
        var (_, number) = await _database.TicketAsync(tenant, person);
        var channel = 940_000_000_000_000_000 + SupportDatabaseFixture.Unique();
        await _database.RuntimeExecuteAsync("SELECT support.fn_support_bind_transport(@t, @n, @a, @g, @c)",
            ("t", tenant), ("n", number), ("a", (long)SupportApiFactory.BotApplication), ("g", 930_000_000_000_000_000 + SupportDatabaseFixture.Unique()), ("c", channel));
        await _database.MessageAsync(tenant, number, person, "requester", content: "words in the channel");
        var close = (Guid)(await _database.RuntimeRowAsync(
            "SELECT * FROM support.fn_support_enqueue_delivery(@t, @n, 'discord_app', 'channel_close', @p::jsonb, @k)",
            ("t", tenant), ("n", number), ("p", JsonSerializer.Serialize(new RelayChannelClose { TicketNumber = number, Reason = "closed" })), ("k", $"dx-{SupportDatabaseFixture.Unique()}")))!["delivery_id"]!;

        // The person deletes their account: the platform files the erasure, the worker runs it.
        using var platform = api.Service(SupportServiceCallers.Platform, SupportApiFactory.PlatformSecret);
        var requested = await platform.PostJsonAsync($"{Svc}/erasures", new { sub });
        Assert.Equal(HttpStatusCode.OK, requested.StatusCode);
        var job = Guid.Parse((await requested.JsonAsync()).GetProperty("jobId").GetString()!);
        await _database.RuntimeRowAsync("SELECT * FROM support.fn_support_run_erasure(@t, @j)", ("t", tenant), ("j", job));
        Assert.Equal(0L, await _database.RuntimeScalarAsync<long>(
            "SELECT count(*) FROM support.vw_support_transport_bindings WHERE tenant_id = @t AND number = @n AND (is_live OR channel_id IS NOT NULL)",
            ("t", tenant), ("n", number)));

        // The ticket is unbound, yet the bot's claim hands it the close with the channel to delete.
        using var bot = api.Service(SupportServiceCallers.Bot, SupportApiFactory.BotSecret);
        var claim = await bot.PostJsonAsync($"{Svc}/deliveries/claim", new DeliveryClaimRequest(SupportApiFactory.BotApplication, 10));
        Assert.Equal(HttpStatusCode.OK, claim.StatusCode);
        var delivery = Assert.Single((await claim.JsonAsync()).GetProperty("deliveries").EnumerateArray(),
            d => d.GetProperty("id").GetGuid() == close);
        Assert.Equal("channel_close", delivery.GetProperty("kind").GetString());
        Assert.Equal((ulong)channel, delivery.GetProperty("channelId").GetUInt64());
        Assert.Equal(number, delivery.GetProperty("channelClose").GetProperty("ticketNumber").GetInt64());

        // Deleted (or already gone: Discord's 404 is delivered too), reported delivered: the close lets go of the channel.
        var delivered = await bot.PostJsonAsync($"{Svc}/deliveries/{close}/delivered", new DeliveryDeliveredRequest((ulong)channel));
        Assert.Equal(HttpStatusCode.NoContent, delivered.StatusCode);
        var row = await _database.RuntimeRowAsync(
            "SELECT state, payload::text AS payload FROM support.vw_support_deliveries WHERE tenant_id = @t AND delivery_id = @d", ("t", tenant), ("d", close));
        Assert.Equal("delivered", row!["state"]);
        Assert.DoesNotContain("channelId", (string)row["payload"]!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_close_claimed_just_before_the_erasure_committed_still_gets_its_channel()
    {
        await using var api = new SupportApiFactory(_database);
        await api.ActivateAsync();
        var tenant = SupportDatabaseFixture.IntegratedTenantId;
        await _database.RuntimeExecuteAsync("SELECT support.fn_support_set_delivery_owner(@t, 'discord', @a)",
            ("t", tenant), ("a", (long)SupportApiFactory.BotApplication));
        var sub = $"c{SupportDatabaseFixture.Unique()}";
        var person = await _database.IdentityAsync(tenant, SupportDatabaseFixture.IntegratedIssuer, sub);
        var (_, number) = await _database.TicketAsync(tenant, person);
        var channel = 940_000_000_000_000_000 + SupportDatabaseFixture.Unique();
        await _database.RuntimeExecuteAsync("SELECT support.fn_support_bind_transport(@t, @n, @a, @g, @c)",
            ("t", tenant), ("n", number), ("a", (long)SupportApiFactory.BotApplication), ("g", 930_000_000_000_000_000 + SupportDatabaseFixture.Unique()), ("c", channel));
        await _database.MessageAsync(tenant, number, person, "requester", content: "words in the channel");
        var close = (Guid)(await _database.RuntimeRowAsync(
            "SELECT * FROM support.fn_support_enqueue_delivery(@t, @n, 'discord_app', 'channel_close', @p::jsonb, @k)",
            ("t", tenant), ("n", number), ("p", JsonSerializer.Serialize(new RelayChannelClose { TicketNumber = number, Reason = "closed" })), ("k", $"dx-{SupportDatabaseFixture.Unique()}")))!["delivery_id"]!;
        var job = (Guid)(await _database.RuntimeRowAsync("SELECT * FROM support.fn_support_request_erasure(@t, @s, 'platform')",
            ("t", tenant), ("s", sub)))!["job_id"]!;

        // The erasure commits after the claim leased the close and before the route reads the ticket's binding.
        var racing = new EraseAfterClaim(new SupportOutboxStore(_database.Runtime),
            () => _database.RuntimeRowAsync("SELECT * FROM support.fn_support_run_erasure(@t, @j)", ("t", tenant), ("j", job)));
        var host = api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<ISupportOutboxStore>(racing)));
        using var bot = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        bot.DefaultRequestHeaders.Add(SupportServiceCallers.CallerHeader, SupportServiceCallers.Bot);
        bot.DefaultRequestHeaders.Add(SupportServiceCallers.SecretHeader, SupportApiFactory.BotSecret);

        var claim = await bot.PostJsonAsync($"{Svc}/deliveries/claim", new DeliveryClaimRequest(SupportApiFactory.BotApplication, 10));

        // The lease's payload predates the ids, and the binding has lost them: the route read the row again.
        Assert.Equal(HttpStatusCode.OK, claim.StatusCode);
        Assert.True(racing.Erased);
        Assert.DoesNotContain("channelId", Assert.Single(racing.Claimed, d => d.DeliveryId == close).PayloadJson, StringComparison.Ordinal);
        var delivery = Assert.Single((await claim.JsonAsync()).GetProperty("deliveries").EnumerateArray(),
            d => d.GetProperty("id").GetGuid() == close);
        Assert.Equal((ulong)channel, delivery.GetProperty("channelId").GetUInt64());
        var row = await _database.RuntimeRowAsync(
            "SELECT state, last_error FROM support.vw_support_deliveries WHERE tenant_id = @t AND delivery_id = @d", ("t", tenant), ("d", close));
        Assert.Equal("claimed", row!["state"]);
        Assert.Null(row["last_error"]);

        // Delivered: no trace of the channel stays, not even the id the bot reported.
        var delivered = await bot.PostJsonAsync($"{Svc}/deliveries/{close}/delivered", new DeliveryDeliveredRequest((ulong)channel));
        Assert.Equal(HttpStatusCode.NoContent, delivered.StatusCode);
        Assert.Equal("closed", await _database.RuntimeScalarAsync<string>(
            "SELECT delivered_ref FROM support.vw_support_deliveries WHERE tenant_id = @t AND delivery_id = @d", ("t", tenant), ("d", close)));
    }

    /// <summary>The real outbox, with an erasure run right after the first claim returns (the race, made deterministic).</summary>
    private sealed class EraseAfterClaim(ISupportOutboxStore inner, Func<Task> erase) : ISupportOutboxStore
    {
        public bool Erased { get; private set; }

        public IReadOnlyList<ClaimedSupportDelivery> Claimed { get; private set; } = [];

        public async Task<IReadOnlyList<ClaimedSupportDelivery>> ClaimAsync(
            Guid tenantId, string ownerKind, ulong? applicationId, int limit, int leaseSeconds, CancellationToken cancellationToken = default)
        {
            var claimed = await inner.ClaimAsync(tenantId, ownerKind, applicationId, limit, leaseSeconds, cancellationToken);
            if (!Erased)
            {
                Claimed = claimed;
                await erase();
                Erased = true;
            }
            return claimed;
        }

        public Task<(Guid DeliveryId, bool Created)> EnqueueAsync(Guid tenantId, NewSupportDelivery delivery, CancellationToken cancellationToken = default) =>
            inner.EnqueueAsync(tenantId, delivery, cancellationToken);

        public Task<bool> CompleteAsync(Guid tenantId, Guid deliveryId, string ownerKind, ulong? applicationId, string? deliveredRef, CancellationToken cancellationToken = default) =>
            inner.CompleteAsync(tenantId, deliveryId, ownerKind, applicationId, deliveredRef, cancellationToken);

        public Task<string> FailAsync(Guid tenantId, Guid deliveryId, string ownerKind, ulong? applicationId, string reason, bool retryable, CancellationToken cancellationToken = default) =>
            inner.FailAsync(tenantId, deliveryId, ownerKind, applicationId, reason, retryable, cancellationToken);

        public Task<string> DeferAsync(Guid tenantId, Guid deliveryId, ulong applicationId, string reason, string wait, CancellationToken cancellationToken = default) =>
            inner.DeferAsync(tenantId, deliveryId, applicationId, reason, wait, cancellationToken);

        public Task<SupportDeliveryRecord?> GetAsync(Guid tenantId, Guid deliveryId, CancellationToken cancellationToken = default) =>
            inner.GetAsync(tenantId, deliveryId, cancellationToken);

        public Task<IReadOnlyDictionary<Guid, string>> ChannelStatesAsync(Guid tenantId, IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken = default) =>
            inner.ChannelStatesAsync(tenantId, messageIds, cancellationToken);

        public Task<ulong?> GetDeliveryOwnerAsync(Guid tenantId, string transport, CancellationToken cancellationToken = default) =>
            inner.GetDeliveryOwnerAsync(tenantId, transport, cancellationToken);
    }
}
