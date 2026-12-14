using System.Net;
using System.Text.Json;
using AgentSupport.Client;
using AgentSupport.Client.Wire;
using AgentSupport.Core.Tests.Database;
using AgentSupport.Api.Tests.Support;
using Xunit;

namespace AgentSupport.Api.Tests;

/// <summary>
/// The migrator's <c>POST ingest/batches</c>: the batch lands while the reserved
/// tenant is provisioning, the answer counts what it wrote and a repeat answers zeros, the requester reads their old
/// ticket under its old number once the tenant is active, the bot relays the legacy reply that was still waiting, a
/// malformed batch is the caller's 400 and writes nothing, and only the migrator may send one. Each test owns a fresh
/// database: the service gate reaches the integrated tenant only, and ingest needs it provisioning.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class IngestBatchTests : IAsyncLifetime
{
    private const string Ingest = "/api/internal/helpdesk/tenants/main/ingest/batches";
    private const string Checkpoint = "/api/internal/helpdesk/tenants/main/ingest/checkpoint";
    private static readonly DateTimeOffset T0 = new(2026, 2, 3, 10, 0, 0, TimeSpan.Zero);

    private readonly SupportDatabaseFixture _database = new();

    public async ValueTask InitializeAsync() => await _database.InitializeAsync();

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    private static async Task<SupportApiFactory> ProvisioningApiAsync(SupportDatabaseFixture database)
    {
        var api = new SupportApiFactory(database);
        // Readiness writes the tenant's issuer: people in a batch are filed under it.
        await api.ReadyAsync();
        return api;
    }

    private static HttpClient Migrator(SupportApiFactory api) => api.Service(SupportServiceCallers.Importer, SupportApiFactory.MigratorSecret);

    private static IngestBatchRequest Batch(string checkpoint, long ticket, string requesterSub, string staffSub, long channel) => new(
        checkpoint,
        Tickets: [new LegacyTicket(ticket, null, requesterSub, staffSub, "in_progress", "normal", "My export never arrived", "discord", "discord", true, T0, T0.AddHours(3))],
        Messages:
        [
            new LegacyMessage(ticket * 10 + 1, ticket, "requester", "public", false, false, "I asked for my export a week ago.", "discord", T0, requesterSub,
                DiscordMessageId: 980_000_000_000_000_000 + (ulong)ticket),
            new LegacyMessage(ticket * 10 + 2, ticket, "system", "internal", false, false, "Reopened by staff: export job retried.", "web", T0.AddHours(1)),
            new LegacyMessage(ticket * 10 + 3, ticket, "staff", "public", false, false, "It's on its way now.", "web", T0.AddHours(3), staffSub),
        ],
        Bindings: [new LegacyBinding(ticket, SupportApiFactory.BotApplication, 990_000_000_000_000_777, (ulong)channel, T0)],
        Deliveries: [new LegacyPendingDelivery(ticket * 10 + 3, 1)]);

    private static void AssertChanged(JsonElement answer, int tickets = 0, int messages = 0, int bindings = 0, int deliveries = 0)
    {
        var changed = answer.GetProperty("changed");
        Assert.Equal(IngestKinds.All.Order(), changed.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(0, changed.GetProperty(IngestKinds.Categories).GetInt32());
        Assert.Equal(tickets, changed.GetProperty(IngestKinds.Tickets).GetInt32());
        Assert.Equal(messages, changed.GetProperty(IngestKinds.Messages).GetInt32());
        Assert.Equal(bindings, changed.GetProperty(IngestKinds.Bindings).GetInt32());
        Assert.Equal(0, changed.GetProperty(IngestKinds.Settings).GetInt32());
        Assert.Equal(deliveries, changed.GetProperty(IngestKinds.Deliveries).GetInt32());
    }

    [Fact]
    public async Task A_batch_lands_once_reads_back_under_its_old_number_after_activation_and_its_waiting_reply_is_relayed_once()
    {
        await using var api = await ProvisioningApiAsync(_database);
        using var migrator = Migrator(api);
        var ticket = SupportDatabaseFixture.Unique();
        var requesterSub = $"{SupportDatabaseFixture.Unique()}";
        var channel = 991_000_000_000_000_000 + SupportDatabaseFixture.Unique();
        var batch = Batch("1", ticket, requesterSub, $"{SupportDatabaseFixture.Unique()}", channel);

        var first = await migrator.PostJsonAsync(Ingest, batch);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var answer = await first.JsonAsync();
        Assert.Equal("1", answer.GetProperty("checkpoint").GetString());
        AssertChanged(answer, tickets: 1, messages: 3, bindings: 1, deliveries: 1);
        Assert.Equal(0, answer.GetProperty("skipped").GetProperty(IngestKinds.Deliveries).GetInt32());

        var checkpoint = await (await migrator.GetAsync(Checkpoint)).JsonAsync();
        Assert.Equal("1", checkpoint.GetProperty("checkpoint").GetString());
        Assert.Equal(1, checkpoint.GetProperty("counts").GetProperty("ticket").GetInt64());
        Assert.Equal(3, checkpoint.GetProperty("counts").GetProperty("message").GetInt64());

        // The migrator lost the answer and sends the batch again: nothing new.
        var again = await migrator.PostJsonAsync(Ingest, batch);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        AssertChanged(await again.JsonAsync());

        // Cutover (step 5): active, the bot the delivery owner.
        Assert.Equal(HttpStatusCode.OK, (await migrator.PostJsonAsync("/api/internal/helpdesk/tenants/main/activate", new { sourceStore = "support", finalDeltaChanges = 0 })).StatusCode);
        await _database.RuntimeExecuteAsync("SELECT support.fn_support_set_delivery_owner(@t, 'discord', @a)",
            ("t", SupportDatabaseFixture.IntegratedTenantId), ("a", (long)SupportApiFactory.BotApplication));

        // The requester finds their old ticket under its old number, with its public messages and without the internal note.
        using var requester = api.As(requesterSub);
        var mine = await (await requester.GetAsync("/api/helpdesk/tenants/main/me/tickets")).JsonAsync();
        Assert.Contains(mine.GetProperty("items").EnumerateArray(), t => t.GetProperty("number").GetInt64() == ticket);
        var messages = await requester.GetAsync($"/api/helpdesk/tenants/main/me/tickets/{ticket}/messages");
        Assert.Equal(HttpStatusCode.OK, messages.StatusCode);
        Assert.Equal(new[] { "I asked for my export a week ago.", "It's on its way now." },
            (await messages.JsonAsync()).GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("content").GetString()));

        // The reply still waiting at the freeze goes to its channel once.
        using var bot = api.Service(SupportServiceCallers.Bot, SupportApiFactory.BotSecret);
        var claim = await (await bot.PostJsonAsync("/api/internal/helpdesk/tenants/main/deliveries/claim",
            new DeliveryClaimRequest(SupportApiFactory.BotApplication, 10))).JsonAsync();
        var delivery = Assert.Single(claim.GetProperty("deliveries").EnumerateArray());
        Assert.Equal((ulong)channel, delivery.GetProperty("channelId").GetUInt64());
        Assert.Equal(ticket, delivery.GetProperty("channelMessage").GetProperty("ticketNumber").GetInt64());
        Assert.Equal("It's on its way now.", delivery.GetProperty("channelMessage").GetProperty("content").GetString());

        // Ingest is over once the tenant is active.
        var late = await migrator.PostJsonAsync(Ingest, batch with { Checkpoint = "2" });
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        Assert.Equal("tenant_active", await late.CodeAsync());
    }

    [Fact]
    public async Task A_malformed_batch_is_the_callers_400_and_a_refused_one_writes_nothing()
    {
        await using var api = await ProvisioningApiAsync(_database);
        using var migrator = Migrator(api);
        var ticket = SupportDatabaseFixture.Unique();
        var good = Batch("3", ticket, $"{SupportDatabaseFixture.Unique()}", $"{SupportDatabaseFixture.Unique()}",
            991_000_000_000_000_000 + SupportDatabaseFixture.Unique());
        var row = good.Tickets![0];

        foreach (var (name, body) in new (string, object)[]
                 {
                     ("a negative checkpoint", good with { Checkpoint = "-1" }),
                     ("a fractional checkpoint", good with { Checkpoint = "1.5" }),
                     ("a word for a checkpoint", good with { Checkpoint = "latest" }),
                     ("no checkpoint", new { tickets = good.Tickets }),
                     ("an unknown status", good with { Tickets = [row with { Status = "pending" }] }),
                     ("an unknown origin", good with { Tickets = [row with { Origin = "email" }] }),
                     ("an unknown created_via", good with { Tickets = [row with { CreatedVia = "api" }] }),
                     ("an unknown channel state", good with { Tickets = [row with { ChannelState = "gone" }] }),
                     ("a zero legacy id", good with { Tickets = [row with { LegacyId = 0 }] }),
                     ("a blank requester", good with { Tickets = [row with { RequesterSub = " " }] }),
                     ("an unknown author role", good with { Messages = [good.Messages![0] with { AuthorRole = "bot" }] }),
                     ("an application id no bigint holds", good with { Bindings = [good.Bindings![0] with { ApplicationId = ulong.MaxValue }] }),
                     ("negative attempts", good with { Deliveries = [new LegacyPendingDelivery(ticket * 10 + 3, -1)] }),
                 })
        {
            var response = await migrator.PostJsonAsync(Ingest, body);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{name}: {response.StatusCode}");
            Assert.Equal("bad_request", await response.CodeAsync());
        }

        // Well-formed, but the schema refuses it whole: a message on a ticket no batch has sent.
        var orphan = await migrator.PostJsonAsync(Ingest, good with { Tickets = null, Bindings = null, Deliveries = null });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, orphan.StatusCode);
        Assert.Equal("legacy_ticket_unknown", await orphan.CodeAsync());

        var checkpoint = await (await migrator.GetAsync(Checkpoint)).JsonAsync();
        Assert.Equal(JsonValueKind.Null, checkpoint.GetProperty("checkpoint").ValueKind);
        Assert.Empty(checkpoint.GetProperty("counts").EnumerateObject());

        // The checkpoint never goes back; the last one again is a retry.
        Assert.Equal(HttpStatusCode.OK, (await migrator.PostJsonAsync(Ingest, good)).StatusCode);
        var behind = await migrator.PostJsonAsync(Ingest, good with { Checkpoint = "2" });
        Assert.Equal(HttpStatusCode.Conflict, behind.StatusCode);
        Assert.Equal("checkpoint_behind", await behind.CodeAsync());
        Assert.Equal(HttpStatusCode.OK, (await migrator.PostJsonAsync(Ingest, good)).StatusCode);
        Assert.Equal("3", (await (await migrator.GetAsync(Checkpoint)).JsonAsync()).GetProperty("checkpoint").GetString());
    }

    [Fact]
    public async Task Only_the_migrator_may_send_a_batch()
    {
        await using var api = await ProvisioningApiAsync(_database);
        var batch = Batch("1", SupportDatabaseFixture.Unique(), $"{SupportDatabaseFixture.Unique()}", $"{SupportDatabaseFixture.Unique()}",
            991_000_000_000_000_000 + SupportDatabaseFixture.Unique());
        var cases = new (string Name, HttpClient Client)[]
        {
            ("no headers", api.CreateClient()),
            ("the platform", api.Service(SupportServiceCallers.Platform, SupportApiFactory.PlatformSecret)),
            ("the bot", api.Service(SupportServiceCallers.Bot, SupportApiFactory.BotSecret)),
            ("the migrator's name with the platform's secret", api.Service(SupportServiceCallers.Importer, SupportApiFactory.PlatformSecret)),
            ("a person's token", api.As($"{SupportDatabaseFixture.Unique()}")),
        };

        foreach (var (name, client) in cases)
        {
            using (client)
            {
                var response = await client.PostJsonAsync(Ingest, batch);
                Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{name}: {response.StatusCode}");
                Assert.Equal("unauthorized", await response.CodeAsync());
            }
        }

        using var migrator = Migrator(api);
        var checkpoint = await (await migrator.GetAsync(Checkpoint)).JsonAsync();
        Assert.Equal(JsonValueKind.Null, checkpoint.GetProperty("checkpoint").ValueKind);
    }
}
