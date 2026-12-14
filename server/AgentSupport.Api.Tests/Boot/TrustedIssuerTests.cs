using AgentSupport.Api.Auth;
using AgentSupport.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Xunit;

namespace AgentSupport.Api.Tests.Boot;

/// <summary>
/// The trusted issuer is configuration only: with none configured no sign-in token is accepted from anyone, and a
/// half-made configuration stops the host instead of guessing the missing half.
/// </summary>
public sealed class TrustedIssuerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task With_no_issuer_configured_every_token_is_refused()
    {
        await using var host = new WebApplicationFactory<Program>();
        var settings = host.Services.GetRequiredService<SupportTokenSettings>();
        Assert.False(settings.IsConfigured);
        Assert.Null(settings.Issuer);

        // A token's shape is never even read: there is no issuer it could be valid for.
        var check = await host.Services.GetRequiredService<SupportTokenValidator>()
            .ValidateAsync("Bearer eyJhbGciOiJFUzI1NiJ9.eyJpc3MiOiJodHRwczovL2FueW9uZS50ZXN0In0.c2ln", Ct);
        Assert.Null(check.Caller);
        Assert.Equal("no trusted issuer is configured", check.Failure);
    }

    [Theory]
    [InlineData("https://account.test", null)]
    [InlineData(null, "https://account.test/jwks")]
    [InlineData("not a url", "https://account.test/jwks")]
    [InlineData("https://account.test", "http://account.test/jwks")]
    [InlineData("https://account.test", "ftp://account.test/jwks")]
    public void A_half_made_or_unsafe_issuer_configuration_is_refused(string? issuer, string? jwks)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [SupportIdentity.IssuerVariable] = issuer,
            [SupportTokenSettings.JwksUrlVariable] = jwks,
        }).Build();

        Assert.Throws<InvalidOperationException>(() => SupportTokenSettings.From(configuration, Production()));
    }

    [Fact]
    public void Both_set_name_the_issuer_tokens_must_carry()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [SupportIdentity.IssuerVariable] = " https://account.test ",
            [SupportTokenSettings.JwksUrlVariable] = "https://account.test/jwks",
        }).Build();

        var settings = SupportTokenSettings.From(configuration, Production());

        Assert.True(settings.IsConfigured);
        Assert.Equal("https://account.test", settings.Issuer);
    }

    [Fact]
    public void Http_keys_are_read_only_from_the_loopback_interface_whatever_the_environment_says()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [SupportIdentity.IssuerVariable] = "http://localhost:5100",
            [SupportTokenSettings.JwksUrlVariable] = "http://localhost:5100/jwks",
        }).Build();
        Assert.True(SupportTokenSettings.From(configuration, Production()).IsConfigured);

        var development = new HostingEnvironment { EnvironmentName = Environments.Development };
        var remote = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [SupportIdentity.IssuerVariable] = "http://account.test",
            [SupportTokenSettings.JwksUrlVariable] = "http://account.test/jwks",
        }).Build();
        Assert.Throws<InvalidOperationException>(() => SupportTokenSettings.From(remote, development));
    }

    private static IHostEnvironment Production() => new HostingEnvironment { EnvironmentName = Environments.Production };
}
