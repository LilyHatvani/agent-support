using AgentSupport.Api.Tests.Support;
using AgentSupport.Core.Tests.Database;
using Xunit;

namespace AgentSupport.Api.Tests.Boot;

/// <summary>
/// An instance configured with an integrated tenant's key creates that tenant when it isn't there (0002 removed the
/// import's seed), so readiness doesn't wait forever on a tenant nothing makes.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class IntegratedTenantBootTests(SupportDatabaseFixture db) : IClassFixture<SupportDatabaseFixture>
{
    [Fact]
    public async Task Readiness_creates_the_configured_integrated_tenant_provisioning_with_the_trusted_issuer()
    {
        await db.ExecuteAsync("DELETE FROM support.support_tenants WHERE id = @id", ("id", SupportDatabaseFixture.IntegratedTenantId));
        await using var api = new SupportApiFactory(db);

        await api.ReadyAsync();

        Assert.Equal("provisioning", await db.ScalarAsync<string>(
            "SELECT state FROM support.support_tenants WHERE key = @k AND kind = 'integrated'", ("k", SupportDatabaseFixture.IntegratedTenantKey)));
        Assert.Equal(SupportDatabaseFixture.IntegratedIssuer, await db.ScalarAsync<string>(
            "SELECT identity_issuer FROM support.support_tenants WHERE key = @k", ("k", SupportDatabaseFixture.IntegratedTenantKey)));
    }
}
