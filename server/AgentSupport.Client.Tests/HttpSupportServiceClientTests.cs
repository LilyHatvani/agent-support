using System.Net;
using System.Text;
using System.Text.Json;
using AgentSupport.Client.Wire;
using Xunit;

namespace AgentSupport.Client.Tests;

/// <summary>
/// <see cref="HttpSupportServiceClient"/> against a recording handler standing in for the service (the HTTP boundary):
/// the gate's headers on every request, the tenant in every route, refusals mapped to their codes, outages kept apart
/// from refusals, and a caller never reaching another caller's routes.
/// </summary>
public sealed class HttpSupportServiceClientTests
{
    private const string Secret = "s3cret-value-never-printed";

    private sealed class Recorder(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, Dictionary<string, string> Headers, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
                .ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!.ToString(), headers, body));
            return answer(request);
        }
    }

    private static HttpResponseMessage JsonAnswer(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static (HttpSupportServiceClient Client, Recorder Recorder) Client(string caller, Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        var recorder = new Recorder(answer);
        var http = new HttpClient(recorder) { BaseAddress = new Uri("http://supportapi.internal:8080/api/internal/helpdesk/") };
        return (new HttpSupportServiceClient(http, new SupportServiceClientOptions(caller, Secret, "main")), recorder);
    }

    [Fact]
    public async Task A_filing_goes_to_the_reserved_tenant_with_the_callers_id_and_secret()
    {
        var (client, recorder) = Client(SupportServiceCallers.Platform, _ => JsonAnswer(HttpStatusCode.Created, """{"ticketId":153}"""));

        var filed = await client.FileAsync(new FilingRequest(
            "42", "intake", "Login loop", "intake:9:1",
            [new FilingMessage("m1", "requester", true, "public", "Summary"), new FilingMessage("m2", "system", false, "internal", "Dossier")],
            Refs: ["character:0f8fad5b-d9cb-469f-a165-70867728950e"]));

        Assert.Equal(153, filed.TicketId);
        var sent = Assert.Single(recorder.Requests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal("http://supportapi.internal:8080/api/internal/helpdesk/tenants/main/filings", sent.Url);
        Assert.Equal(SupportServiceCallers.Platform, sent.Headers[SupportServiceCallers.CallerHeader]);
        Assert.Equal(Secret, sent.Headers[SupportServiceCallers.SecretHeader]);

        using var body = JsonDocument.Parse(sent.Body!);
        Assert.Equal("42", body.RootElement.GetProperty("actorSub").GetString());
        Assert.Equal("internal", body.RootElement.GetProperty("messages")[1].GetProperty("visibility").GetString());
    }

    [Fact]
    public async Task A_refused_transition_carries_its_code_and_the_tickets_current_status()
    {
        var (client, _) = Client(SupportServiceCallers.Bot, _ =>
            JsonAnswer(HttpStatusCode.Conflict, """{"code":"transition_not_allowed","message":"Not from closed.","currentStatus":"closed"}"""));

        var refused = await Assert.ThrowsAsync<SupportServiceException>(() => client.ActOnDiscordTicketAsync(
            7, new DiscordTicketActionRequest("42", "status", new DiscordActorFacts(5, true, []), Status: "waiting")));

        Assert.IsNotType<SupportServiceUnavailableException>(refused);
        Assert.Equal((409, SupportErrorCodes.InvalidTransition, "closed"), (refused.Status, refused.Code, refused.CurrentStatus));
    }

    [Fact]
    public async Task A_503_and_a_transport_failure_are_outages_not_refusals()
    {
        var (down, _) = Client(SupportServiceCallers.Platform, _ => JsonAnswer(HttpStatusCode.ServiceUnavailable, """{"code":"tenant_not_active"}"""));
        var unavailable = await Assert.ThrowsAsync<SupportServiceUnavailableException>(() => down.GetSummaryAsync());
        Assert.Equal(503, unavailable.Status);

        var (unreachable, _) = Client(SupportServiceCallers.Platform, _ => throw new HttpRequestException("connection refused"));
        var transport = await Assert.ThrowsAsync<SupportServiceUnavailableException>(() => unreachable.HasUnreadAsync("42"));
        Assert.Equal("unreachable", transport.Code);
        Assert.DoesNotContain("42", transport.Message, StringComparison.Ordinal); // the subject's route is redacted
    }

    [Fact]
    public async Task An_answer_that_isnt_supports_error_shape_keeps_its_status()
    {
        var (client, _) = Client(SupportServiceCallers.Platform, _ =>
            new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>bad gateway</html>", Encoding.UTF8, "text/html") });

        var refused = await Assert.ThrowsAsync<SupportServiceException>(() => client.GetSummaryAsync());
        Assert.Equal((502, "http_502"), (refused.Status, refused.Code));
    }

    [Fact]
    public async Task A_lookup_is_null_only_for_supports_own_not_found()
    {
        var (missing, _) = Client(SupportServiceCallers.Platform, _ => JsonAnswer(HttpStatusCode.NotFound, """{"code":"not_found"}"""));
        Assert.Null(await missing.GetErasureAsync(Guid.NewGuid()));

        var (proxy, _) = Client(SupportServiceCallers.Platform, _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("no route") });
        Assert.Equal(404, (await Assert.ThrowsAsync<SupportServiceException>(() => proxy.GetErasureAsync(Guid.NewGuid()))).Status);
    }

    [Fact]
    public async Task A_caller_never_sends_on_another_callers_route()
    {
        var (platform, recorder) = Client(SupportServiceCallers.Platform, _ => JsonAnswer(HttpStatusCode.OK, """{"deliveries":[]}"""));

        await Assert.ThrowsAsync<InvalidOperationException>(() => platform.ClaimDeliveriesAsync(1, 10));
        await Assert.ThrowsAsync<InvalidOperationException>(() => platform.ActivateAsync(new ActivationRequest(ActivationRequest.FrozenStore, 0)));
        Assert.Empty(recorder.Requests);
    }

    [Fact]
    public void An_unknown_caller_or_a_missing_secret_is_refused_at_construction()
    {
        var http = new HttpClient();
        Assert.Throws<ArgumentException>(() => new HttpSupportServiceClient(http, new SupportServiceClientOptions("guest", Secret, "main")));
        Assert.Throws<ArgumentException>(() => new HttpSupportServiceClient(http, new SupportServiceClientOptions(SupportServiceCallers.Bot, "", "main")));
        Assert.DoesNotContain(Secret, new SupportServiceClientOptions(SupportServiceCallers.Bot, Secret, "main").ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_claimed_delivery_reads_with_its_typed_payload()
    {
        var id = Guid.Parse("6f9619ff-8b86-d011-b42d-00cf4fc964ff");
        var (bot, recorder) = Client(SupportServiceCallers.Bot, _ => JsonAnswer(HttpStatusCode.OK, $$$"""
            {"deliveries":[{"id":"{{{id}}}","kind":"channel_message","channelId":987654321012345678,"claimedUntil":"2026-11-06T10:05:00Z",
              "nonce":"{{{SupportDeliveryNonce.For(id)}}}",
              "channelMessage":{"ticketNumber":147,"messageSeq":3,"authorRole":"staff","authorName":"Support Team","isAssistant":false,
                "content":"We reset it.","attachmentIds":[]}}]}
            """));

        var claimed = Assert.Single(await bot.ClaimDeliveriesAsync(555, 5));

        Assert.Equal((id, 987654321012345678UL, "Support Team"), (claimed.Id, claimed.ChannelId, claimed.ChannelMessage!.AuthorName));
        using var body = JsonDocument.Parse(Assert.Single(recorder.Requests).Body!);
        Assert.Equal(555UL, body.RootElement.GetProperty("applicationId").GetUInt64());
    }

    [Fact]
    public async Task Discord_facts_and_subjects_travel_escaped_in_the_query()
    {
        var (bot, recorder) = Client(SupportServiceCallers.Bot, _ => JsonAnswer(HttpStatusCode.OK, """{"items":[],"nextCursor":null}"""));

        await bot.ListDiscordTicketsAsync("a&b=c", new DiscordActorFacts(5, false, [900, 901]), status: "open");

        var url = Assert.Single(recorder.Requests).Url;
        Assert.EndsWith("tenants/main/discord/tickets?actorSub=a%26b%3Dc&guildId=5&administrator=false&roles=900%2C901&status=open", url);
    }

    [Fact]
    public async Task A_captured_file_carries_its_type_and_an_encoded_name()
    {
        var (bot, recorder) = Client(SupportServiceCallers.Bot, _ => new HttpResponseMessage(HttpStatusCode.NoContent));

        await bot.CaptureDiscordAttachmentAsync(11, 22, 33, new MemoryStream([1, 2, 3]), "image/png", "zrzut ekranu ż.png");

        var sent = Assert.Single(recorder.Requests);
        Assert.Equal(HttpMethod.Put, sent.Method);
        Assert.EndsWith("tenants/main/discord/channels/11/messages/22/attachments", sent.Url);
        Assert.Equal("image/png", sent.Headers["Content-Type"]);
        Assert.Equal(Uri.EscapeDataString("zrzut ekranu ż.png"), sent.Headers[HttpSupportServiceClient.FileNameHeader]);
        Assert.Equal("33", sent.Headers[HttpSupportServiceClient.DiscordAttachmentIdHeader]);
    }

    [Fact]
    public async Task Ask_the_reporter_files_as_staff_with_the_staffers_sub_on_its_question()
    {
        var (client, recorder) = Client(SupportServiceCallers.Platform, _ => JsonAnswer(HttpStatusCode.OK, """{"ticketId":154}"""));

        var filed = await client.FileAsync(new FilingRequest(
            "42", "staff", "About your report: Login loop", "frask:77:1",
            [new FilingMessage("frask:77:1:m", "staff", false, "public", "Could you tell us more?", AuthorSub: "9")]));

        Assert.Equal(154, filed.TicketId);
        using var body = JsonDocument.Parse(Assert.Single(recorder.Requests).Body!);
        Assert.Equal(("42", "staff"), (body.RootElement.GetProperty("actorSub").GetString(), body.RootElement.GetProperty("createdVia").GetString()));
        var question = body.RootElement.GetProperty("messages")[0];
        Assert.Equal(("staff", "9", "public"),
            (question.GetProperty("authorRole").GetString(), question.GetProperty("authorSub").GetString(), question.GetProperty("visibility").GetString()));
    }

    [Fact]
    public async Task A_ticket_status_is_read_by_number_and_is_null_only_for_supports_own_not_found()
    {
        var (client, recorder) = Client(SupportServiceCallers.Platform, _ =>
            JsonAnswer(HttpStatusCode.OK, """{"number":147,"status":"closed","updatedAt":"2026-11-20T10:00:00Z","closedAt":"2026-11-20T10:00:00Z"}"""));
        var (missing, _) = Client(SupportServiceCallers.Platform, _ => JsonAnswer(HttpStatusCode.NotFound, """{"code":"not_found"}"""));

        var status = await client.GetTicketStatusAsync(147);

        var at = new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(new PlatformTicketStatus(147, "closed", at, at), status);
        var sent = Assert.Single(recorder.Requests);
        Assert.Equal(HttpMethod.Get, sent.Method);
        Assert.EndsWith("tenants/main/tickets/147/status", sent.Url);
        Assert.Null(await missing.GetTicketStatusAsync(148));
    }

    [Fact]
    public async Task A_deferral_posts_its_code_and_a_reason_that_isnt_a_code_never_leaves()
    {
        var id = Guid.Parse("6f9619ff-8b86-d011-b42d-00cf4fc964ff");
        var (bot, recorder) = Client(SupportServiceCallers.Bot, _ => new HttpResponseMessage(HttpStatusCode.NoContent));

        await bot.DeferDeliveryAsync(id, DeliveryReasons.NoAnswer);
        await Assert.ThrowsAsync<ArgumentException>(() => bot.DeferDeliveryAsync(id, "Channel 123 not cached"));
        await Assert.ThrowsAsync<ArgumentException>(() => bot.DeferDeliveryAsync(id, ""));
        await Assert.ThrowsAsync<ArgumentException>(() => bot.DeferDeliveryAsync(id, new string('a', DeliveryReasons.MaxDeferralCodeLength + 1)));

        var sent = Assert.Single(recorder.Requests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.EndsWith($"tenants/main/deliveries/{id:D}/deferred", sent.Url);
        Assert.Equal("""{"reason":"no_answer"}""", sent.Body);
    }

    [Fact]
    public void A_deferral_code_reads_as_a_send_wait_a_pre_send_wait_or_a_pre_send_failure()
    {
        // (a send with no answer (no answer, a rate limit, the bot refused the channel) waits
        // with no cap and holds the channel; a step before the send with no answer (client not logged in, a lookup
        // unanswered, Support or its file store not answering) waits with no cap; any other failure before the send waits
        // 30 minutes, then counts.
        Assert.All(new[] { DeliveryReasons.NoAnswer, DeliveryReasons.RateLimited, DeliveryReasons.BotRefused },
            code => Assert.Equal(DeliveryReasons.SendWait, DeliveryReasons.WaitOf(code)));
        Assert.All(new[] { DeliveryReasons.NotReady, DeliveryReasons.LookupNoAnswer, DeliveryReasons.SupportNoAnswer },
            code => Assert.Equal(DeliveryReasons.PreSendWait, DeliveryReasons.WaitOf(code)));
        Assert.All(new[] { DeliveryReasons.CacheMiss, DeliveryReasons.FileRead, "anything_else" },
            code => Assert.Equal(DeliveryReasons.PreSend, DeliveryReasons.WaitOf(code)));
        Assert.All(DeliveryReasons.SendWaitCodes.Concat(DeliveryReasons.PreSendWaitCodes), code => Assert.True(DeliveryReasons.IsNoAnswer(code), code));
        Assert.All(new[] { DeliveryReasons.CacheMiss, DeliveryReasons.FileRead, "anything_else", null },
            code => Assert.False(DeliveryReasons.IsNoAnswer(code), code));
        Assert.All(DeliveryReasons.SendWaitCodes.Concat(DeliveryReasons.PreSendWaitCodes).Append(DeliveryReasons.CacheMiss).Append(DeliveryReasons.FileRead),
            code => Assert.True(DeliveryReasons.IsDeferralCode(code), code));
    }

    [Fact]
    public async Task A_file_read_is_file_read_only_when_support_answered_that_the_file_isnt_there()
    {
        //  third adversary (2026-11-25): a store that stalls or a the service restarting mid-file truncates the body after
        // the 200; that is no answer, never a counted failure, or a flaky store ends the relay about an hour in.
        var cases = new (string Name, Func<HttpRequestMessage, HttpResponseMessage> Answer, string Expected)[]
        {
            ("Support's 404 not_found", _ => JsonAnswer(HttpStatusCode.NotFound, """{"code":"not_found"}"""), DeliveryReasons.FileRead),
            ("a proxy's 404 page", _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("<html>404</html>") }, DeliveryReasons.SupportNoAnswer),
            ("Support's 500", _ => JsonAnswer(HttpStatusCode.InternalServerError, """{"code":"internal"}"""), DeliveryReasons.SupportNoAnswer),
            ("a 502 page", _ => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("bad gateway") }, DeliveryReasons.SupportNoAnswer),
            ("the store's 503", _ => JsonAnswer(HttpStatusCode.ServiceUnavailable, """{"code":"storage_unavailable"}"""), DeliveryReasons.SupportNoAnswer),
            ("a 429", _ => JsonAnswer((HttpStatusCode)429, """{"code":"rate_limited"}"""), DeliveryReasons.SupportNoAnswer),
            ("the gate's 401", _ => JsonAnswer(HttpStatusCode.Unauthorized, """{"code":"unauthorized"}"""), DeliveryReasons.SupportNoAnswer),
            ("a tenant still provisioning", _ => JsonAnswer(HttpStatusCode.Conflict, """{"code":"tenant_provisioning"}"""), DeliveryReasons.SupportNoAnswer),
            ("a 400", _ => JsonAnswer(HttpStatusCode.BadRequest, """{"code":"invalid_request"}"""), DeliveryReasons.SupportNoAnswer),
            ("a dropped connection", _ => throw new HttpRequestException("connection reset"), DeliveryReasons.SupportNoAnswer),
            ("a body cut short", _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new CutShortStream()) }, DeliveryReasons.SupportNoAnswer),
        };

        foreach (var (name, answer, expected) in cases)
        {
            var (bot, _) = Client(SupportServiceCallers.Bot, answer);
            var failure = await Record.ExceptionAsync(async () =>
            {
                await using var file = await bot.OpenDeliveryFileAsync(Guid.NewGuid(), Guid.NewGuid());
                await file.Content.CopyToAsync(Stream.Null);
            });
            Assert.True(failure is not null, name);
            Assert.True(expected == DeliveryReasons.ForFileRead(failure), $"{name}: {DeliveryReasons.ForFileRead(failure)}");
        }
    }

    /// <summary>A body whose first bytes arrive and whose connection then drops.</summary>
    private sealed class CutShortStream : Stream
    {
        private bool _gave;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_gave) throw new IOException("The response ended prematurely.");
            _gave = true;
            buffer[offset] = 1;
            return 1;
        }
    }

    [Fact]
    public async Task Activation_posts_the_migrators_freeze_attestation()
    {
        var (migrator, recorder) = Client(SupportServiceCallers.Importer, _ => JsonAnswer(HttpStatusCode.OK, """{"state":"active","nextNumber":12}"""));

        var activated = await migrator.ActivateAsync(new ActivationRequest(ActivationRequest.FrozenStore, 0));

        Assert.Equal(new ActivationResponse("active", 12), activated);
        var sent = Assert.Single(recorder.Requests);
        Assert.EndsWith("tenants/main/activate", sent.Url);
        Assert.Equal("""{"sourceStore":"support","finalDeltaChanges":0}""", sent.Body);
    }

    [Fact]
    public async Task The_new_routes_stay_their_callers()
    {
        var (platform, recorder) = Client(SupportServiceCallers.Platform, _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var (bot, botRecorder) = Client(SupportServiceCallers.Bot, _ => new HttpResponseMessage(HttpStatusCode.NoContent));

        await Assert.ThrowsAsync<InvalidOperationException>(() => platform.DeferDeliveryAsync(Guid.NewGuid(), DeliveryReasons.NotReady));
        await Assert.ThrowsAsync<InvalidOperationException>(() => bot.GetTicketStatusAsync(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => bot.ActivateAsync(new ActivationRequest(ActivationRequest.FrozenStore, 0)));
        Assert.Empty(recorder.Requests);
        Assert.Empty(botRecorder.Requests);
    }

    [Fact]
    public void The_handler_never_follows_a_redirect_or_a_proxy()
    {
        using var handler = HttpSupportServiceClient.CreateHttpHandler();
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
    }
}
