using System.Net;
using System.Text;
using AgentSupport.Client.Wire;
using AgentSupport.Core.Authorization;
using AgentSupport.Api.Adapter;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AgentSupport.Api.Tests;

/// <summary>
/// The service's side of the adapter contract ('s the platform routes): Support.Core can't reference the
/// wire client, so the vocabulary is pinned equal here; and the HTTP client sends what the platform accepts — its own secret
/// header, the support family's base path, the delivery id as the notification's idempotency key — and reads the
/// standing exactly.
/// </summary>
public sealed class AdapterContractTests
{
    private const string Secret = "adapter-secret-0123456789abcdef0123456789";

    [Fact]
    public void The_capability_strings_are_the_adapters()
    {
        Assert.Equal(SupportAdapterVocabulary.TicketView, SupportCapabilities.TicketView);
        Assert.Equal(SupportAdapterVocabulary.TicketAct, SupportCapabilities.TicketAct);
    }

    [Theory]
    [InlineData(SupportAdapterVocabulary.StandingOk, AccountStanding.Ok)]
    [InlineData(SupportAdapterVocabulary.StandingBanned, AccountStanding.Banned)]
    [InlineData(SupportAdapterVocabulary.StandingDeleted, AccountStanding.Deleted)]
    [InlineData(SupportAdapterVocabulary.StandingUnknown, AccountStanding.Unknown)]
    [InlineData("suspended", AccountStanding.Unknown)]
    public async Task Each_standing_reads_as_its_own_and_only_ok_grants(string standing, AccountStanding expected)
    {
        var (client, _) = Client(_ => Json($$"""{"standing":"{{standing}}","capabilities":["ticket.view","ticket.act"],"displayName":"Kim"}"""));

        var snapshot = await ((ICapabilitySource)client).GetAsync("7", CancellationToken.None);

        Assert.Equal(expected, snapshot.Standing);
        Assert.Equal(expected == AccountStanding.Ok, snapshot.Grants(SupportCapabilities.TicketAct));
    }

    [Fact]
    public async Task A_call_carries_supports_own_secret_header_on_the_support_family_and_never_the_shared_one()
    {
        var (client, requests) = Client(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        await client.NotificationAsync(new NotificationRequest("7", SupportAdapterVocabulary.NotifyStaffReply, 12, "waiting"), "a1b2c3", CancellationToken.None);

        var sent = Assert.Single(requests);
        Assert.Equal("http://adminapi.test/api/internal/support/notifications", sent.RequestUri!.ToString());
        Assert.Equal(Secret, sent.Headers.GetValues(SupportAdapter.SecretHeader).Single());
        Assert.Equal("a1b2c3", sent.Headers.GetValues(SupportAdapter.IdempotencyKeyHeader).Single());
        Assert.False(sent.Headers.Contains("X-Internal-Secret"));
    }

    [Fact]
    public async Task An_adapter_refusal_is_not_retried_and_an_outage_is()
    {
        var (refusing, _) = Client(_ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"code":"invalid_request"}""") });
        var (down, _) = Client(_ => throw new HttpRequestException("refused"));

        var refused = await Assert.ThrowsAsync<TenantAdapterUnavailableException>(() => refusing.StaffEventAsync(new StaffEventRequest("ticket_status", 1, "open"), CancellationToken.None));
        var outage = await Assert.ThrowsAsync<TenantAdapterUnavailableException>(() => down.StaffEventAsync(new StaffEventRequest("ticket_status", 1, "open"), CancellationToken.None));

        Assert.False(refused.Retryable);
        Assert.True(outage.Retryable);
    }

    [Fact]
    public async Task Unconfigured_the_adapter_is_dark_not_called()
    {
        var unconfigured = new TenantAdapterClient(new Factory(new Recorder(_ => new HttpResponseMessage(HttpStatusCode.OK))), new ConfigurationBuilder().Build());

        Assert.False(unconfigured.IsConfigured);
        await Assert.ThrowsAsync<CapabilitySourceUnavailableException>(() => ((ICapabilitySource)unconfigured).GetAsync("7", CancellationToken.None));
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static (TenantAdapterClient Client, List<HttpRequestMessage> Requests) Client(Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        var recorder = new Recorder(answer);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [TenantAdapterClient.UrlVariable] = "http://adminapi.test",
            [SupportAdapter.SecretVariable] = Secret,
        }).Build();
        return (new TenantAdapterClient(new Factory(recorder), configuration), recorder.Requests);
    }

    private sealed class Recorder(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
