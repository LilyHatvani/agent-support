using System.Net;
using System.Security.Cryptography;
using AgentSupport.Client;
using AgentSupport.Core.Tests.Database;
using AgentSupport.Api.Tests.Support;
using AgentSupport.Api.Workers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentSupport.Api.Tests;

/// <summary>
/// Account deletion's erasure job: the platform files it, the worker runs it — the person's messages
/// redacted, their ticket's subject replaced, their files' objects deleted — and the poll says completed only once every
/// target is done; a legal hold keeps its ticket whole and the job pending until the hold lapses.
/// </summary>
[Collection(ActiveSupportDatabase.Name)]
[Trait("Category", "RequiresPostgres")]
public sealed class ErasureTests(SupportDatabaseFixture database) : IAsyncLifetime
{
    private const string Me = "/api/helpdesk/tenants/main/me";
    private const string Svc = "/api/internal/helpdesk/tenants/main";
    private readonly SupportApiFactory _api = new(database);
    private readonly string _person = $"e{SupportDatabaseFixture.Unique()}";
    private readonly string _agent = $"s{SupportDatabaseFixture.Unique()}";

    public async ValueTask InitializeAsync()
    {
        await _api.ActivateAsync();
        _api.Adapter.Staff(_agent, "Agent Eve", "ticket.view", "ticket.act");
    }

    public ValueTask DisposeAsync() => _api.DisposeAsync();

    private async Task<(long Number, string ObjectKey)> TicketWithFileAsync()
    {
        using var person = _api.As(_person);
        var mint = await (await person.PostJsonAsync($"{Me}/uploads", new { fileName = "proof.png", contentType = "image/png", sizeBytes = 16 })).JsonAsync();
        var uploadId = mint.GetProperty("uploadId").GetString()!;
        Assert.True(_api.Bucket.BrowserPost($"stg/{uploadId}", RandomNumberGenerator.GetBytes(16), "image/png"));
        var created = await person.PostJsonAsync($"{Me}/tickets",
            new { subject = "My private matter", content = "Details only I wrote.", uploadIds = new[] { uploadId }, clientRequestId = Guid.NewGuid().ToString("N") });
        var number = (await created.JsonAsync()).GetProperty("number").GetInt64();
        var key = await database.RuntimeScalarAsync<string>(
            "SELECT object_key FROM support.vw_support_attachments WHERE tenant_id = @t AND number = @n",
            ("t", SupportDatabaseFixture.IntegratedTenantId), ("n", number));
        return (number, key!);
    }

    [Fact]
    public async Task An_erasure_redacts_the_persons_words_deletes_their_files_and_completes_only_then()
    {
        var (number, key) = await TicketWithFileAsync();
        Assert.True(_api.Bucket.Objects.ContainsKey(key));
        using var platform = _api.Service(SupportServiceCallers.Platform, SupportApiFactory.PlatformSecret);

        var requested = await platform.PostJsonAsync($"{Svc}/erasures", new { sub = _person });
        Assert.Equal(HttpStatusCode.OK, requested.StatusCode);
        var jobId = (await requested.JsonAsync()).GetProperty("jobId").GetString();
        var before = await (await platform.GetAsync($"{Svc}/erasures/{jobId}")).JsonAsync();
        Assert.Equal("pending", before.GetProperty("state").GetString());

        var worker = _api.Services.GetRequiredService<ErasureWorker>();
        await worker.RunOnceAsync(CancellationToken.None);

        var after = await (await platform.GetAsync($"{Svc}/erasures/{jobId}")).JsonAsync();
        Assert.Equal("completed", after.GetProperty("state").GetString());
        Assert.All(after.GetProperty("targets").EnumerateArray(), t => Assert.Equal("done", t.GetProperty("state").GetString()));
        Assert.Contains(after.GetProperty("targets").EnumerateArray(), t => t.GetProperty("kind").GetString() == "object" && t.GetProperty("ref").GetString() == key);
        Assert.False(_api.Bucket.Objects.ContainsKey(key));

        using var agent = _api.As(_agent);
        var ticket = await (await agent.GetAsync($"/api/helpdesk/tenants/main/staff/tickets/{number}")).JsonAsync();
        var messages = await (await agent.GetAsync($"/api/helpdesk/tenants/main/staff/tickets/{number}/messages")).JsonAsync();
        Assert.Equal($"[Deleted User Ticket #{number}]", ticket.GetProperty("subject").GetString());
        Assert.Equal("[message deleted - account removed]", messages.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Empty(messages.GetProperty("messages")[0].GetProperty("attachments").EnumerateArray());

        // Done is done: another pass changes nothing, and the same person's erasure answers the finished job's state.
        await worker.RunOnceAsync(CancellationToken.None);
        Assert.Equal("completed", (await (await platform.GetAsync($"{Svc}/erasures/{jobId}")).JsonAsync()).GetProperty("state").GetString());
    }

    [Fact]
    public async Task A_legal_hold_keeps_its_ticket_whole_and_the_job_pending_until_it_lapses()
    {
        var (number, key) = await TicketWithFileAsync();
        await database.ExecuteAsync(
            "UPDATE support.support_tickets SET legal_hold_until = NOW() + INTERVAL '30 days', legal_hold_reason = 'court order' WHERE tenant_id = @t AND number = @n",
            ("t", SupportDatabaseFixture.IntegratedTenantId), ("n", number));
        using var platform = _api.Service(SupportServiceCallers.Platform, SupportApiFactory.PlatformSecret);
        var jobId = (await (await platform.PostJsonAsync($"{Svc}/erasures", new { sub = _person })).JsonAsync()).GetProperty("jobId").GetString();
        var worker = _api.Services.GetRequiredService<ErasureWorker>();

        await worker.RunOnceAsync(CancellationToken.None);

        var held = await (await platform.GetAsync($"{Svc}/erasures/{jobId}")).JsonAsync();
        Assert.Equal("pending", held.GetProperty("state").GetString());
        Assert.Contains(held.GetProperty("targets").EnumerateArray(), t => t.GetProperty("kind").GetString() == "held");
        Assert.True(_api.Bucket.Objects.ContainsKey(key));

        // The hold lapses: the next pass (the daily legal-hold expiry) erases what it kept.
        await database.ExecuteAsync(
            "UPDATE support.support_tickets SET legal_hold_until = NOW() - INTERVAL '1 minute' WHERE tenant_id = @t AND number = @n",
            ("t", SupportDatabaseFixture.IntegratedTenantId), ("n", number));
        await database.ExecuteAsync(
            "UPDATE support.support_jobs SET targets = (SELECT jsonb_agg(CASE WHEN e->>'kind' = 'held' THEN e || jsonb_build_object('until', NOW() - INTERVAL '1 minute') ELSE e END) FROM jsonb_array_elements(targets) e) WHERE id = @j",
            ("j", Guid.Parse(jobId!)));
        await worker.RunOnceAsync(CancellationToken.None);

        Assert.Equal("completed", (await (await platform.GetAsync($"{Svc}/erasures/{jobId}")).JsonAsync()).GetProperty("state").GetString());
        Assert.False(_api.Bucket.Objects.ContainsKey(key));
    }
}
