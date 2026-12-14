using Xunit;

namespace AgentSupport.Client.Tests;

/// <summary>The configured issuer and tenant key, and the relay nonce.</summary>
public sealed class SupportIdentityAndNonceTests
{
    [Fact]
    public void The_issuer_and_the_tenant_key_are_configuration_only_with_no_default()
    {
        Assert.Null(SupportIdentity.ResolveIssuer(_ => null));
        Assert.Null(SupportIdentity.ResolveIssuer(_ => "   "));
        Assert.Equal("http://localhost:5100", SupportIdentity.ResolveIssuer(name =>
            name == SupportIdentity.IssuerVariable ? " http://localhost:5100 " : "https://wrong.example"));
        Assert.Null(SupportIdentity.ResolveTenantKey(_ => null));
        Assert.Equal("main", SupportIdentity.ResolveTenantKey(name =>
            name == SupportIdentity.TenantKeyVariable ? " main " : "other"));
    }

    [Fact]
    public void A_deliverys_nonce_fits_discords_cap_and_is_stable()
    {
        var id = Guid.Parse("6f9619ff-8b86-d011-b42d-00cf4fc964ff");

        var nonce = SupportDeliveryNonce.For(id);

        Assert.Equal(SupportDeliveryNonce.Length, nonce.Length);
        Assert.True(nonce.Length <= 25);
        Assert.Equal(nonce, SupportDeliveryNonce.For(Guid.Parse(id.ToString())));
        Assert.Matches("^[A-Za-z0-9_-]{22}\\z", nonce);
        // RFC 4122 byte order: the id's hex, in order, is what's encoded.
        Assert.Equal(Convert.FromHexString("6f9619ff8b86d011b42d00cf4fc964ff"),
            Convert.FromBase64String(nonce.Replace('-', '+').Replace('_', '/') + "=="));
    }

    [Fact]
    public void Different_deliveries_never_share_a_nonce()
    {
        var nonces = Enumerable.Range(0, 2000).Select(_ => SupportDeliveryNonce.For(Guid.NewGuid())).ToHashSet();
        Assert.Equal(2000, nonces.Count);
    }
}
