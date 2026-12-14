using System.Net;
using AgentSupport.Client;
using AgentSupport.Client.Wire;
using AgentSupport.Core.Tests.Database;
using AgentSupport.Api.Auth;
using AgentSupport.Api.Tests.Support;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentSupport.Api.Tests;

/// <summary>
/// The service-caller gate: each caller's own secret, constant-time; a fixed route set per caller; the
/// integrated tenant only; every refusal of the credential the same 401; every event a caller causes records it.
/// </summary>
[Collection(ActiveSupportDatabase.Name)]
[Trait("Category", "RequiresPostgres")]
public sealed class ServiceGateTests(SupportDatabaseFixture database) : IAsyncLifetime
{
    private const string Summary = "/api/internal/helpdesk/tenants/main/summary";
    private readonly SupportApiFactory _api = new(database);

    public async ValueTask InitializeAsync() => await _api.ActivateAsync();

    public ValueTask DisposeAsync() => _api.DisposeAsync();

    [Fact]
    public async Task The_platform_caller_with_its_secret_reads_the_summary()
    {
        using var platform = _api.Service(SupportServiceCallers.Platform, SupportApiFactory.PlatformSecret);

        var response = await platform.GetAsync(Summary);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True((await response.JsonAsync()).TryGetProperty("openCount", out _));
    }

    [Fact]
    public async Task Every_credential_refusal_is_the_same_401()
    {
        var cases = new (string Name, HttpClient Client, string Path)[]
        {
            ("no headers", _api.CreateClient(), Summary),
            ("another caller's secret", _api.Service(SupportServiceCallers.Platform, SupportApiFactory.BotSecret), Summary),
            ("a secret one character off", _api.Service(SupportServiceCallers.Platform, SupportApiFactory.PlatformSecret[..^1] + "x"), Summary),
            ("an unknown caller", _api.Service("admin", SupportApiFactory.PlatformSecret), Summary),
            ("the bot on a platform route", _api.Service(SupportServiceCallers.Bot, SupportApiFactory.BotSecret), Summary),
            ("the migrator on a platform route", _api.Service(SupportServiceCallers.Importer, SupportApiFactory.MigratorSecret), Summary),
            ("an unmapped internal path", _api.Service(SupportServiceCallers.Platform, SupportApiFactory.PlatformSecret), "/api/internal/helpdesk/tenants/main/anything"),
        };

        foreach (var (name, client, path) in cases)
        {
            using (client)
            {
                var response = await client.GetAsync(path);
                Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{name}: {response.StatusCode}");
                Assert.Equal("unauthorized", await response.CodeAsync());
            }
        }
    }

    [Fact]
    public async Task A_caller_reaches_the_reserved_tenant_and_no_other()
    {
        using var platform = _api.Service(SupportServiceCallers.Platform, SupportApiFactory.PlatformSecret);

        var response = await platform.GetAsync("/api/internal/helpdesk/tenants/acme/summary");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("not_found", await response.CodeAsync());
    }

    [Fact]
    public async Task A_filing_records_the_caller_on_every_event_it_causes()
    {
        using var platform = _api.Service(SupportServiceCallers.Platform, SupportApiFactory.PlatformSecret);
        var key = $"intake-{Guid.NewGuid():N}";

        var response = await platform.PostJsonAsync("/api/internal/helpdesk/tenants/main/filings", new FilingRequest(
            "8101", "intake", "I need a person", key,
            [
                new FilingMessage($"{key}-1", "system", true, "public", "Summary for the team."),
                new FilingMessage($"{key}-2", "system", false, "internal", "Dossier."),
            ]));
        var again = await platform.PostJsonAsync("/api/internal/helpdesk/tenants/main/filings", new FilingRequest(
            "8101", "intake", "I need a person", key, [new FilingMessage($"{key}-1", "system", true, "public", "Summary for the team.")]));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var number = (await response.JsonAsync()).GetProperty("ticketId").GetInt64();
        Assert.Equal(number, (await again.JsonAsync()).GetProperty("ticketId").GetInt64());
        var events = await database.RuntimeRowsAsync(
            "SELECT kind, via_caller FROM support.vw_support_ticket_events WHERE tenant_id = @t AND number = @n",
            ("t", SupportDatabaseFixture.IntegratedTenantId), ("n", number));
        Assert.NotEmpty(events);
        Assert.All(events, e => Assert.Equal(SupportServiceCallers.Platform, e["via_caller"]));
        var messages = await database.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_messages m JOIN support.support_tickets k ON k.id = m.ticket_id WHERE k.number = @n AND k.tenant_id = @t",
            ("n", number), ("t", SupportDatabaseFixture.IntegratedTenantId));
        Assert.Equal(2, messages);
    }

    [Fact]
    public async Task A_nul_in_any_request_string_is_the_callers_400_never_a_stripped_write()
    {
        using var platform = _api.Service(SupportServiceCallers.Platform, SupportApiFactory.PlatformSecret);
        using var person = _api.As("8102");

        var filing = await platform.PostAsync("/api/internal/helpdesk/tenants/main/filings", new StringContent(
            """{"actorSub":"8102","createdVia":"intake","subject":"a\u0000b","idempotencyKey":"nul-1","messages":[{"clientMessageId":"m","authorRole":"system","isAssistant":false,"visibility":"internal","content":"x"}]}""",
            System.Text.Encoding.UTF8, "application/json"));
        var create = await person.PostJsonAsync("/api/helpdesk/tenants/main/me/tickets", new { subject = "a\0b", content = "x", clientRequestId = "nul-2" });

        Assert.Equal(HttpStatusCode.BadRequest, filing.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);
    }

    [Fact]
    public void Every_route_under_the_internal_prefix_carries_the_service_gate_and_every_browser_route_the_person_gate()
    {
        // The pin the ServiceAuthConventionTests exemption leans on: no route under the prefix is mapped ungated.
        var endpoints = _api.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToArray();
        var service = endpoints.Where(e => e.RoutePattern.RawText!.StartsWith(HelpdeskServicePaths.InternalPrefix, StringComparison.OrdinalIgnoreCase)).ToArray();
        var browser = endpoints.Where(e => e.RoutePattern.RawText!.StartsWith(PersonGate.BrowserPrefix, StringComparison.OrdinalIgnoreCase)).ToArray();

        Assert.True(service.Length >= 29, $"only {service.Length} service routes mapped");
        Assert.All(service, e => Assert.NotNull(e.Metadata.GetMetadata<ServiceRouteMetadata>()));
        Assert.Equal(service.Length, service.Select(e => e.Metadata.GetMetadata<ServiceRouteMetadata>()!.Route).Distinct().Count());
        Assert.NotEmpty(browser);
        Assert.All(browser, e => Assert.NotNull(e.Metadata.GetMetadata<PersonRoute>()));
    }
}
