using System.Net;
using AgentSupport.Client;
using AgentSupport.Core.Tests.Database;
using AgentSupport.Api.Tests.Support;
using Xunit;

namespace AgentSupport.Api.Tests;

/// <summary>
/// The tenant's state at every door (second half): while <c>provisioning</c> every person read is 409
/// <c>tenant_provisioning</c> and every write 409 <c>tenant_not_active</c>, ingest's reads run, and activation opens it;
/// once active, ingest is refused. Readiness writes the issuer and is never ready on another one.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class TenantStateTests : IAsyncLifetime
{
    private readonly SupportDatabaseFixture _database = new();

    public async ValueTask InitializeAsync() => await _database.InitializeAsync();

    public async ValueTask DisposeAsync() => await _database.DisposeAsync();

    [Fact]
    public async Task A_provisioning_tenant_serves_no_person_until_activation_and_no_ingest_after()
    {
        await using var api = new SupportApiFactory(_database);
        api.Adapter.Staff("9001", "Ada", "ticket.view", "ticket.act");
        await api.ReadyAsync();
        Assert.Equal(SupportDatabaseFixture.IntegratedIssuer,
            await _database.ScalarAsync<string>("SELECT identity_issuer FROM support.support_tenants WHERE key = 'main'"));

        using var requester = api.As("9002");
        using var staff = api.As("9001");
        using var migrator = api.Service(SupportServiceCallers.Importer, SupportApiFactory.MigratorSecret);
        using var platform = api.Service(SupportServiceCallers.Platform, SupportApiFactory.PlatformSecret);

        foreach (var read in new[] { requester.GetAsync("/api/helpdesk/tenants/main/me/tickets"), staff.GetAsync("/api/helpdesk/tenants/main/staff/summary") })
        {
            var response = await read;
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("tenant_provisioning", await response.CodeAsync());
        }
        var write = await requester.PostJsonAsync("/api/helpdesk/tenants/main/me/tickets", new { subject = "Help", content = "x", clientRequestId = "p-1" });
        Assert.Equal(HttpStatusCode.Conflict, write.StatusCode);
        Assert.Equal("tenant_not_active", await write.CodeAsync());
        var filing = await platform.PostJsonAsync("/api/internal/helpdesk/tenants/main/filings",
            new { actorSub = "9002", createdVia = "intake", subject = "x", idempotencyKey = "k", messages = Array.Empty<object>() });
        Assert.Equal("tenant_not_active", await filing.CodeAsync());
        var checkpoint = await migrator.GetAsync("/api/internal/helpdesk/tenants/main/ingest/checkpoint");
        Assert.Equal(HttpStatusCode.OK, checkpoint.StatusCode);

        //  item 5): no attestation, or one that doesn't say the platform is frozen with nothing left, activates nothing.
        var bare = await migrator.PostAsync("/api/internal/helpdesk/tenants/main/activate", null);
        Assert.Equal(HttpStatusCode.BadRequest, bare.StatusCode);
        var partial = await migrator.PostJsonAsync("/api/internal/helpdesk/tenants/main/activate", new { sourceStore = "support" });
        Assert.Equal(HttpStatusCode.BadRequest, partial.StatusCode);
        foreach (var unattested in new[] { new { sourceStore = "main", finalDeltaChanges = 0 }, new { sourceStore = "support", finalDeltaChanges = 3 } })
        {
            var refused = await migrator.PostJsonAsync("/api/internal/helpdesk/tenants/main/activate", unattested);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Equal(SupportErrorCodes.ActivationUnattested, await refused.CodeAsync());
        }
        Assert.Equal("provisioning", await _database.ScalarAsync<string>("SELECT state FROM support.support_tenants WHERE key = 'main'"));

        var attested = new { sourceStore = "support", finalDeltaChanges = 0 };
        var activated = await migrator.PostJsonAsync("/api/internal/helpdesk/tenants/main/activate", attested);
        Assert.Equal(HttpStatusCode.OK, activated.StatusCode);
        Assert.Equal("active", (await activated.JsonAsync()).GetProperty("state").GetString());

        Assert.Equal(HttpStatusCode.OK, (await requester.GetAsync("/api/helpdesk/tenants/main/me/tickets")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await staff.GetAsync("/api/helpdesk/tenants/main/staff/summary")).StatusCode);
        var again = await migrator.PostJsonAsync("/api/internal/helpdesk/tenants/main/activate", attested);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("tenant_active", await again.CodeAsync());
    }

    [Fact]
    public async Task Readiness_fails_while_the_tenant_names_another_issuer()
    {
        await _database.ExecuteAsync("UPDATE support.support_tenants SET identity_issuer = 'https://someone-else.test' WHERE key = 'main'");
        await using var api = new SupportApiFactory(_database);

        // A probe that missed its deadline under load answers false too; only the probe's own warning shows the check
        // reached the tenant and refused its issuer, so the answer that came with that warning is the one asserted.
        Assert.False(await api.ReadinessUntilAsync(
            _ => api.ReadinessLines().Any(line => line.StartsWith("Warning ", StringComparison.Ordinal)
                && line.Contains("isn't the one this host validates", StringComparison.Ordinal)),
            "refused the other issuer"));
        using var client = api.CreateClient();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/api/health/ready")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/health")).StatusCode);
        // Never overwritten: a change is a reviewed migration.
        Assert.Equal("https://someone-else.test",
            await _database.ScalarAsync<string>("SELECT identity_issuer FROM support.support_tenants WHERE key = 'main'"));
    }
}
