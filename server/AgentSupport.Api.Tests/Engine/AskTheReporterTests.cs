using System.Net;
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
/// "Ask the reporter" on Support (today's fn_ask_filed_report_reporter): the
/// platform files <c>createdVia: "staff"</c> for the reporter, whose ticket opens waiting on them with the staffer's public
/// question, tells them like a staff reply, and is the same ticket on a repeat; the filed-report case page reads where it
/// stands by number. A staff message rides on no other filing.
/// </summary>
[Collection(ActiveSupportDatabase.Name)]
[Trait("Category", "RequiresPostgres")]
public sealed class AskTheReporterTests(SupportDatabaseFixture database) : IAsyncLifetime
{
    private const string Svc = "/api/internal/helpdesk/tenants/main";
    private readonly SupportApiFactory _api = new(database);

    public async ValueTask InitializeAsync() => await _api.ActivateAsync();

    public ValueTask DisposeAsync() => _api.DisposeAsync();

    private static FilingRequest Ask(string reporter, string staffer, string key, string question = "Could you tell us what you clicked first?") =>
        new(reporter, "staff", "About your report: Login loop", key,
            [new FilingMessage($"{key}:m", "staff", false, "public", question, AuthorSub: staffer)]);

    [Fact]
    public async Task Ask_the_reporter_opens_one_ticket_waiting_on_the_reporter_with_the_staffers_question_and_tells_them()
    {
        using var platform = _api.Service(SupportServiceCallers.Platform, SupportApiFactory.PlatformSecret);
        var reporter = $"r{SupportDatabaseFixture.Unique()}";
        var staffer = $"s{SupportDatabaseFixture.Unique()}";
        var key = $"frask-{Guid.NewGuid():N}";

        var asked = await platform.PostJsonAsync($"{Svc}/filings", Ask(reporter, staffer, key));
        var again = await platform.PostJsonAsync($"{Svc}/filings", Ask(reporter, staffer, key));

        Assert.Equal(HttpStatusCode.OK, asked.StatusCode);
        var number = (await asked.JsonAsync()).GetProperty("ticketId").GetInt64();
        Assert.Equal(number, (await again.JsonAsync()).GetProperty("ticketId").GetInt64());

        var tenant = SupportDatabaseFixture.IntegratedTenantId;
        var ticket = await database.RuntimeRowAsync(
            """
            SELECT k.status, k.created_via, r.subject AS requester
            FROM support.vw_support_tickets k JOIN support.vw_support_identities r ON r.identity_id = k.requester_identity_id
            WHERE k.tenant_id = @t AND k.number = @n
            """, ("t", tenant), ("n", number));
        Assert.Equal(("waiting", "staff", reporter), ((string)ticket!["status"]!, (string)ticket["created_via"]!, (string)ticket["requester"]!));
        var message = Assert.Single(await database.RuntimeRowsAsync(
            """
            SELECT m.author_role, m.visibility, a.subject AS author
            FROM support.vw_support_ticket_messages m LEFT JOIN support.vw_support_identities a ON a.identity_id = m.author_identity_id
            WHERE m.tenant_id = @t AND m.number = @n
            """, ("t", tenant), ("n", number)));
        Assert.Equal(("staff", "public", staffer), ((string)message["author_role"]!, (string)message["visibility"]!, (string)message["author"]!));

        // The reporter hears it as a staff reply moving their ticket to waiting (the reply's event, the status event and one
        // inbox notification, as for a staff composer reply), once, though it was filed twice.
        var toReporter = (await database.RuntimeRowsAsync(
            """
            SELECT d.kind FROM support.vw_support_deliveries d JOIN support.vw_support_identities r ON r.identity_id = d.recipient_identity_id
            WHERE d.tenant_id = @t AND d.number = @n AND r.subject = @s
            """, ("t", tenant), ("n", number), ("s", reporter))).Select(r => (string)r["kind"]!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "notification", "user_event", "user_event" }, toReporter);

        // The case page's read: where the ticket stands, no subject, no text.
        var status = await platform.GetAsync($"{Svc}/tickets/{number}/status");
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        var body = await status.JsonAsync();
        Assert.Equal((number, "waiting"), (body.GetProperty("number").GetInt64(), body.GetProperty("status").GetString()));
        Assert.Equal(System.Text.Json.JsonValueKind.Null, body.GetProperty("closedAt").ValueKind);
        Assert.False(body.TryGetProperty("subject", out _));
        var missing = await platform.GetAsync($"{Svc}/tickets/{long.MaxValue - 7}/status");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(SupportErrorCodes.NotFound, await missing.CodeAsync());

        // Only the platform reads it.
        using var bot = _api.Service(SupportServiceCallers.Bot, SupportApiFactory.BotSecret);
        Assert.Equal(HttpStatusCode.Unauthorized, (await bot.GetAsync($"{Svc}/tickets/{number}/status")).StatusCode);
    }

    [Fact]
    public async Task A_repeat_after_a_lost_answer_still_tells_the_reporter_once()
    {
        using var platform = _api.Service(SupportServiceCallers.Platform, SupportApiFactory.PlatformSecret);
        var reporter = $"r{SupportDatabaseFixture.Unique()}";
        var key = $"frask-{Guid.NewGuid():N}";
        var staffer = $"s{SupportDatabaseFixture.Unique()}";
        var number = (await (await platform.PostJsonAsync($"{Svc}/filings", Ask(reporter, staffer, key))).JsonAsync())
            .GetProperty("ticketId").GetInt64();

        // The ticket committed but its fan-out never ran (the host stopped before it): nothing was queued for the reporter.
        const string ToReporter =
            "FROM support.support_deliveries d JOIN support.support_tickets k ON k.id = d.ticket_id " +
            "JOIN support.support_identities r ON r.id = d.recipient_identity_id WHERE k.tenant_id = @t AND k.number = @n AND r.subject = @s";
        await database.ExecuteAsync(
            "DELETE FROM support.support_deliveries d USING support.support_tickets k, support.support_identities r " +
            "WHERE k.id = d.ticket_id AND r.id = d.recipient_identity_id AND k.tenant_id = @t AND k.number = @n AND r.subject = @s",
            ("t", SupportDatabaseFixture.IntegratedTenantId), ("n", number), ("s", reporter));
        Assert.Equal(0L, await database.ScalarAsync<long>("SELECT count(*) " + ToReporter,
            ("t", SupportDatabaseFixture.IntegratedTenantId), ("n", number), ("s", reporter)));

        // The platform files again with the same key: the same ticket, and this time the reporter is told; a third time adds nothing.
        Assert.Equal(number, (await (await platform.PostJsonAsync($"{Svc}/filings", Ask(reporter, staffer, key))).JsonAsync()).GetProperty("ticketId").GetInt64());
        Assert.Equal(3L, await database.ScalarAsync<long>("SELECT count(*) " + ToReporter,
            ("t", SupportDatabaseFixture.IntegratedTenantId), ("n", number), ("s", reporter)));
        await platform.PostJsonAsync($"{Svc}/filings", Ask(reporter, staffer, key));
        Assert.Equal(3L, await database.ScalarAsync<long>("SELECT count(*) " + ToReporter,
            ("t", SupportDatabaseFixture.IntegratedTenantId), ("n", number), ("s", reporter)));
    }

    [Fact]
    public async Task A_notice_that_couldnt_be_written_answers_no_success_and_the_repeat_tells_the_reporter_once()
    {
        //  third adversary (2026-11-25): the fan-out used to log an enqueue failure and answer 200, so the platform never repeated
        // and the reporter was told nothing.
        var reporter = $"r{SupportDatabaseFixture.Unique()}";
        var staffer = $"s{SupportDatabaseFixture.Unique()}";
        var key = $"frask-{Guid.NewGuid():N}";
        var outbox = new NoticeFailsOnce(new SupportOutboxStore(database.Runtime));
        var host = _api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<ISupportOutboxStore>(outbox)));
        using var platform = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        platform.DefaultRequestHeaders.Add(SupportServiceCallers.CallerHeader, SupportServiceCallers.Platform);
        platform.DefaultRequestHeaders.Add(SupportServiceCallers.SecretHeader, SupportApiFactory.PlatformSecret);

        HttpResponseMessage? first = null;
        var thrown = await Record.ExceptionAsync(async () => first = await platform.PostJsonAsync($"{Svc}/filings", Ask(reporter, staffer, key)));
        Assert.True(outbox.Failed);
        Assert.True(thrown is not null || (int)first!.StatusCode >= 500, $"answered {(int?)first?.StatusCode}");

        var again = await platform.PostJsonAsync($"{Svc}/filings", Ask(reporter, staffer, key));
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var number = (await again.JsonAsync()).GetProperty("ticketId").GetInt64();
        var toReporter = (await database.RuntimeRowsAsync(
            """
            SELECT d.kind FROM support.vw_support_deliveries d JOIN support.vw_support_identities r ON r.identity_id = d.recipient_identity_id
            WHERE d.tenant_id = @t AND d.number = @n AND r.subject = @s
            """, ("t", SupportDatabaseFixture.IntegratedTenantId), ("n", number), ("s", reporter))).Select(r => (string)r["kind"]!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "notification", "user_event", "user_event" }, toReporter);
    }

    [Fact]
    public async Task A_repeat_whose_question_changed_its_client_message_id_is_refused_never_a_success_that_told_nobody()
    {
        using var platform = _api.Service(SupportServiceCallers.Platform, SupportApiFactory.PlatformSecret);
        var reporter = $"r{SupportDatabaseFixture.Unique()}";
        var key = $"frask-{Guid.NewGuid():N}";
        var asked = Ask(reporter, $"s{SupportDatabaseFixture.Unique()}", key);
        Assert.Equal(HttpStatusCode.OK, (await platform.PostJsonAsync($"{Svc}/filings", asked)).StatusCode);

        var changed = asked with { Messages = [asked.Messages[0] with { ClientMessageId = $"{key}:other" }] };
        var repeat = await platform.PostJsonAsync($"{Svc}/filings", changed);

        Assert.Equal(HttpStatusCode.BadRequest, repeat.StatusCode);
    }

    /// <summary>The real outbox, refusing the first requester notification it is asked to write (a database blip, made deterministic).</summary>
    private sealed class NoticeFailsOnce(ISupportOutboxStore inner) : ISupportOutboxStore
    {
        public bool Failed { get; private set; }

        public Task<(Guid DeliveryId, bool Created)> EnqueueAsync(Guid tenantId, NewSupportDelivery delivery, CancellationToken cancellationToken = default)
        {
            if (!Failed && delivery.IdempotencyKey.EndsWith(":nt", StringComparison.Ordinal))
            {
                Failed = true;
                throw new TimeoutException("The database didn't answer the notice's write.");
            }
            return inner.EnqueueAsync(tenantId, delivery, cancellationToken);
        }

        public Task<IReadOnlyList<ClaimedSupportDelivery>> ClaimAsync(
            Guid tenantId, string ownerKind, ulong? applicationId, int limit, int leaseSeconds, CancellationToken cancellationToken = default) =>
            inner.ClaimAsync(tenantId, ownerKind, applicationId, limit, leaseSeconds, cancellationToken);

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

    [Fact]
    public async Task A_staff_message_rides_on_no_other_filing_and_a_staff_filing_is_one_public_question()
    {
        using var platform = _api.Service(SupportServiceCallers.Platform, SupportApiFactory.PlatformSecret);
        var key = $"bad-{Guid.NewGuid():N}";
        var question = new FilingMessage($"{key}:m", "staff", false, "public", "Why?", AuthorSub: "9001");
        FilingRequest[] refused =
        [
            new("8101", "intake", "x", key + "1", [question]),
            new("8101", "intake", "x", key + "2", [new FilingMessage($"{key}:r", "requester", false, "public", "Hi", AuthorSub: "9001")]),
            new("8101", "staff", "x", key + "3", [new FilingMessage($"{key}:r", "requester", false, "public", "Hi")]),
            new("8101", "staff", "x", key + "4", [question with { AuthorSub = null }]),
            new("8101", "staff", "x", key + "5", [question with { Visibility = "internal" }]),
            new("8101", "staff", "x", key + "6", [question, question with { ClientMessageId = $"{key}:m2" }]),
            new("8101", "staff", "x", key + "7", [question], TicketNumber: 1),
            new("8101", "staff", "x", key + "8", [question], Refs: ["filed_report:77"]),
            new("8101", "staff", "x", key + "9", [question with { IsAssistant = true }]),
        ];

        foreach (var filing in refused)
        {
            var response = await platform.PostJsonAsync($"{Svc}/filings", filing);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.Equal(0L, await database.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_tickets WHERE client_request_id LIKE @k", ("k", key + "%")));
    }
}
