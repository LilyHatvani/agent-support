using System.Net;
using System.Text.Json;
using AgentSupport.Client;
using AgentSupport.Client.Wire;
using AgentSupport.Core.Tests.Database;
using AgentSupport.Core.Persistence;
using AgentSupport.Api.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentSupport.Api.Tests;

/// <summary>
/// A Discord relay an erasure redacted while the bot held it (the r3 adversary's probe): its payload is
/// <c>{"redacted": true}</c>. Its file read answers 404 (the file isn't there), the next claim ends it <c>failed erased</c>,
/// and no claim answers 500 over it: before, every later claim answered 500 for the whole batch, so no relay of any ticket
/// was handed out again.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class RedactedRelayTests : IAsyncLifetime
{
    private const string Svc = "/api/internal/helpdesk/tenants/main";
    private readonly SupportDatabaseFixture _database = new();

    public async ValueTask InitializeAsync() => await _database.InitializeAsync();

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    private async Task<(long Number, Guid Relay)> BoundRelayAsync(Guid tenant, Guid author, Guid requester, string content, Guid[] files)
    {
        var (_, number) = await _database.TicketAsync(tenant, requester);
        await _database.RuntimeExecuteAsync("SELECT support.fn_support_bind_transport(@t, @n, @a, @g, @c)",
            ("t", tenant), ("n", number), ("a", (long)SupportApiFactory.BotApplication),
            ("g", 930_000_000_000_000_000 + SupportDatabaseFixture.Unique()), ("c", 940_000_000_000_000_000 + SupportDatabaseFixture.Unique()));
        var message = await _database.MessageAsync(tenant, number, author, "staff", content: content);
        var payload = JsonSerializer.Serialize(new RelayChannelMessage
        {
            TicketNumber = number, MessageSeq = (long)message["seq"]!, AuthorRole = "staff", IsAssistant = false, Content = content,
            AttachmentIds = files,
        }, SupportJson.Options);
        var relay = (Guid)(await _database.RuntimeRowAsync(
            "SELECT * FROM support.fn_support_enqueue_delivery(@t, @n, 'discord_app', 'channel_message', @p::jsonb, @k, @m)",
            ("t", tenant), ("n", number), ("p", payload), ("k", $"dc-{SupportDatabaseFixture.Unique()}"), ("m", (Guid)message["message_id"]!)))!["delivery_id"]!;
        return (number, relay);
    }

    [Fact]
    public async Task A_relay_an_erasure_redacted_in_flight_ends_erased_and_never_holds_another_tickets_relay()
    {
        await using var api = new SupportApiFactory(_database);
        await api.ActivateAsync();
        var tenant = SupportDatabaseFixture.IntegratedTenantId;
        await _database.RuntimeExecuteAsync("SELECT support.fn_support_set_delivery_owner(@t, 'discord', @a)",
            ("t", tenant), ("a", (long)SupportApiFactory.BotApplication));
        var requester = await _database.IdentityAsync(tenant, SupportDatabaseFixture.IntegratedIssuer, $"r{SupportDatabaseFixture.Unique()}");
        var staffSub = $"s{SupportDatabaseFixture.Unique()}";
        var staffer = await _database.IdentityAsync(tenant, SupportDatabaseFixture.IntegratedIssuer, staffSub);
        var file = Guid.NewGuid();
        var (_, relay) = await BoundRelayAsync(tenant, staffer, requester, "a staff reply with a file", [file]);
        using var bot = api.Service(SupportServiceCallers.Bot, SupportApiFactory.BotSecret);
        var claim = new DeliveryClaimRequest(SupportApiFactory.BotApplication, 10);
        Assert.Equal(HttpStatusCode.OK, (await bot.PostJsonAsync($"{Svc}/deliveries/claim", claim)).StatusCode);

        // The staffer is erased while the bot holds the relay: its payload is redacted.
        var job = (Guid)(await _database.RuntimeRowAsync("SELECT * FROM support.fn_support_request_erasure(@t, @s, 'platform')",
            ("t", tenant), ("s", staffSub)))!["job_id"]!;
        await _database.RuntimeRowAsync("SELECT * FROM support.fn_support_run_erasure(@t, @j)", ("t", tenant), ("j", job));

        // Its file read says the delivery is gone (never a 500 the bot would wait on forever, and never "the file isn't
        // there", which a relay answers by sending the text without it: the erased person's words). The bot defers on it.
        var read = await bot.GetAsync($"{Svc}/deliveries/{relay}/files/{file}");
        Assert.Equal(HttpStatusCode.Conflict, read.StatusCode);
        Assert.Equal("delivery_redacted", await read.CodeAsync());
        Assert.Equal(DeliveryReasons.SupportNoAnswer,
            DeliveryReasons.ForFileRead(new SupportServiceException((int)read.StatusCode, "delivery_redacted", "gone")));

        // Another ticket's relay, and the redacted one's lease runs out: the next claim answers, hands the other one out, and
        // ends the redacted one.
        var other = await _database.IdentityAsync(tenant, SupportDatabaseFixture.IntegratedIssuer, $"o{SupportDatabaseFixture.Unique()}");
        var (_, innocent) = await BoundRelayAsync(tenant, requester, other, "innocent", []);
        await _database.ExecuteAsync("UPDATE support.support_deliveries SET claimed_until = NOW() - INTERVAL '1 second' WHERE id = @d", ("d", relay));

        var next = await bot.PostJsonAsync($"{Svc}/deliveries/claim", claim);

        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        var handedOut = (await next.JsonAsync()).GetProperty("deliveries").EnumerateArray().Select(d => d.GetProperty("id").GetGuid()).ToArray();
        Assert.Contains(innocent, handedOut);
        Assert.DoesNotContain(relay, handedOut);
        var row = await _database.RuntimeRowAsync(
            "SELECT state, last_error FROM support.vw_support_deliveries WHERE tenant_id = @t AND delivery_id = @d", ("t", tenant), ("d", relay));
        Assert.Equal(("failed", "erased"), ((string)row!["state"]!, (string)row["last_error"]!));
    }

    [Fact]
    public async Task A_row_a_late_report_moved_on_while_the_claim_worked_it_is_left_out_and_the_batch_still_answers()
    {
        // Round 2: at a lease's end the earlier holder's late report can land between the claim and its own report about the
        // row; the claim's report is then refused 404. That row isn't this claim's: left out, never the batch's 404.
        var tenant = SupportDatabaseFixture.IntegratedTenantId;
        await using var plain = new SupportApiFactory(_database);
        await plain.ActivateAsync();
        await _database.RuntimeExecuteAsync("SELECT support.fn_support_set_delivery_owner(@t, 'discord', @a)",
            ("t", tenant), ("a", (long)SupportApiFactory.BotApplication));
        var requester = await _database.IdentityAsync(tenant, SupportDatabaseFixture.IntegratedIssuer, $"r{SupportDatabaseFixture.Unique()}");
        var staffSub = $"s{SupportDatabaseFixture.Unique()}";
        var staffer = await _database.IdentityAsync(tenant, SupportDatabaseFixture.IntegratedIssuer, staffSub);
        var (_, relay) = await BoundRelayAsync(tenant, staffer, requester, "a staff reply", []);
        var other = await _database.IdentityAsync(tenant, SupportDatabaseFixture.IntegratedIssuer, $"o{SupportDatabaseFixture.Unique()}");
        using (var first = plain.Service(SupportServiceCallers.Bot, SupportApiFactory.BotSecret))
            Assert.Equal(HttpStatusCode.OK, (await first.PostJsonAsync($"{Svc}/deliveries/claim", new DeliveryClaimRequest(SupportApiFactory.BotApplication, 10))).StatusCode);
        var job = (Guid)(await _database.RuntimeRowAsync("SELECT * FROM support.fn_support_request_erasure(@t, @s, 'platform')",
            ("t", tenant), ("s", staffSub)))!["job_id"]!;
        await _database.RuntimeRowAsync("SELECT * FROM support.fn_support_run_erasure(@t, @j)", ("t", tenant), ("j", job));
        var (_, innocent) = await BoundRelayAsync(tenant, requester, other, "innocent", []);
        await _database.ExecuteAsync("UPDATE support.support_deliveries SET claimed_until = NOW() - INTERVAL '1 second' WHERE id = @d", ("d", relay));

        var outbox = new LateReportFirst(new SupportOutboxStore(_database.Runtime), tenant);
        var host = plain.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<ISupportOutboxStore>(outbox)));
        using var bot = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        bot.DefaultRequestHeaders.Add(SupportServiceCallers.CallerHeader, SupportServiceCallers.Bot);
        bot.DefaultRequestHeaders.Add(SupportServiceCallers.SecretHeader, SupportApiFactory.BotSecret);

        var next = await bot.PostJsonAsync($"{Svc}/deliveries/claim", new DeliveryClaimRequest(SupportApiFactory.BotApplication, 10));

        Assert.True(outbox.Raced);
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        var handedOut = (await next.JsonAsync()).GetProperty("deliveries").EnumerateArray().Select(d => d.GetProperty("id").GetGuid()).ToArray();
        Assert.Contains(innocent, handedOut);
        Assert.DoesNotContain(relay, handedOut);
    }

    [Fact]
    public async Task A_payload_this_build_cant_read_ends_payload_unreadable_and_never_holds_its_ticket()
    {
        await using var api = new SupportApiFactory(_database);
        await api.ActivateAsync();
        var tenant = SupportDatabaseFixture.IntegratedTenantId;
        await _database.RuntimeExecuteAsync("SELECT support.fn_support_set_delivery_owner(@t, 'discord', @a)",
            ("t", tenant), ("a", (long)SupportApiFactory.BotApplication));
        var requester = await _database.IdentityAsync(tenant, SupportDatabaseFixture.IntegratedIssuer, $"r{SupportDatabaseFixture.Unique()}");
        var staffer = await _database.IdentityAsync(tenant, SupportDatabaseFixture.IntegratedIssuer, $"s{SupportDatabaseFixture.Unique()}");
        var (number, unreadable) = await BoundRelayAsync(tenant, staffer, requester, "first", []);
        await _database.ExecuteAsync("UPDATE support.support_deliveries SET payload = '{\"content\":\"x\"}'::jsonb WHERE id = @d", ("d", unreadable));
        var message = await _database.MessageAsync(tenant, number, staffer, "staff", content: "second");
        var second = (Guid)(await _database.RuntimeRowAsync(
            "SELECT * FROM support.fn_support_enqueue_delivery(@t, @n, 'discord_app', 'channel_message', @p::jsonb, @k, @m)",
            ("t", tenant), ("n", number),
            ("p", JsonSerializer.Serialize(new RelayChannelMessage
            {
                TicketNumber = number, MessageSeq = (long)message["seq"]!, AuthorRole = "staff", IsAssistant = false, Content = "second", AttachmentIds = [],
            }, SupportJson.Options)),
            ("k", $"dc-{SupportDatabaseFixture.Unique()}"), ("m", (Guid)message["message_id"]!)))!["delivery_id"]!;
        using var bot = api.Service(SupportServiceCallers.Bot, SupportApiFactory.BotSecret);
        var claim = new DeliveryClaimRequest(SupportApiFactory.BotApplication, 10);

        var first = await bot.PostJsonAsync($"{Svc}/deliveries/claim", claim);
        var next = await bot.PostJsonAsync($"{Svc}/deliveries/claim", claim);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var row = await _database.RuntimeRowAsync(
            "SELECT state, last_error FROM support.vw_support_deliveries WHERE tenant_id = @t AND delivery_id = @d", ("t", tenant), ("d", unreadable));
        Assert.Equal(("failed", "payload_unreadable"), ((string)row!["state"]!, (string)row["last_error"]!));
        var handedOut = (await next.JsonAsync()).GetProperty("deliveries").EnumerateArray().Select(d => d.GetProperty("id").GetGuid())
            .Concat((await first.JsonAsync()).GetProperty("deliveries").EnumerateArray().Select(d => d.GetProperty("id").GetGuid()));
        Assert.Contains(second, handedOut);
    }

    /// <summary>The real outbox, with the earlier holder's late deferral landing just before the claim's own first report.</summary>
    private sealed class LateReportFirst(ISupportOutboxStore inner, Guid tenant) : ISupportOutboxStore
    {
        public bool Raced { get; private set; }

        public async Task<string> FailAsync(Guid tenantId, Guid deliveryId, string ownerKind, ulong? applicationId, string reason, bool retryable, CancellationToken cancellationToken = default)
        {
            if (!Raced)
            {
                Raced = true;
                await inner.DeferAsync(tenant, deliveryId, applicationId!.Value, DeliveryReasons.NoAnswer, DeliveryReasons.SendWait, cancellationToken);
            }
            return await inner.FailAsync(tenantId, deliveryId, ownerKind, applicationId, reason, retryable, cancellationToken);
        }

        public Task<(Guid DeliveryId, bool Created)> EnqueueAsync(Guid tenantId, NewSupportDelivery delivery, CancellationToken cancellationToken = default) =>
            inner.EnqueueAsync(tenantId, delivery, cancellationToken);
        public Task<IReadOnlyList<ClaimedSupportDelivery>> ClaimAsync(Guid tenantId, string ownerKind, ulong? applicationId, int limit, int leaseSeconds, CancellationToken cancellationToken = default) =>
            inner.ClaimAsync(tenantId, ownerKind, applicationId, limit, leaseSeconds, cancellationToken);
        public Task<bool> CompleteAsync(Guid tenantId, Guid deliveryId, string ownerKind, ulong? applicationId, string? deliveredRef, CancellationToken cancellationToken = default) =>
            inner.CompleteAsync(tenantId, deliveryId, ownerKind, applicationId, deliveredRef, cancellationToken);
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
