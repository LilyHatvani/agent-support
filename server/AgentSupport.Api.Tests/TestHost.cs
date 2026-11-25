using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace AgentSupport.Api.Tests;

/// <summary>The service in memory with the given settings, and browsers that keep their own cookies.</summary>
internal sealed class TestHost : IAsyncDisposable
{
    private readonly WebApplicationFactory<Program> _factory;

    public TestHost(params (string Key, string Value)[] settings) : this(null, settings) { }

    public TestHost(Action<IServiceCollection>? services, params (string Key, string Value)[] settings)
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            foreach (var (key, value) in settings) b.UseSetting(key, value);
            if (services is not null) b.ConfigureTestServices(services);
        });
    }

    public IServiceProvider Services => _factory.Services;

    public WebApplicationFactory<Program> Factory => _factory;

    /// <summary>A browser on https (so the <c>__Host-</c> cookie is kept), not following redirects.</summary>
    public HttpClient Browser() => Browser(Array.Empty<(string, string)>());

    public HttpClient Browser(string forwardedFor) => Browser(("X-Forwarded-For", forwardedFor));

    /// <summary>A browser that sends the given headers on every request.</summary>
    public HttpClient Browser(params (string Name, string Value)[] headers)
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
            HandleCookies = true,
        });
        foreach (var (name, value) in headers) client.DefaultRequestHeaders.Add(name, value);
        return client;
    }

    public async Task<HttpClient> StaffGuestAsync()
    {
        var b = Browser();
        var r = await b.GetAsync("/demo", Ct);
        if (r.StatusCode != HttpStatusCode.Redirect) throw new InvalidOperationException($"/demo answered {r.StatusCode}");
        return b;
    }

    public async Task<HttpClient> MemberGuestAsync()
    {
        var b = Browser();
        var r = await b.GetAsync("/demo/member", Ct);
        if (r.StatusCode != HttpStatusCode.Redirect) throw new InvalidOperationException($"/demo/member answered {r.StatusCode}");
        return b;
    }

    public static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _factory.DisposeAsync();
}
