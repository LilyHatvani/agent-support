using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentSupport.Api.Tests.Standalone;
using AgentSupport.Client;
using AgentSupport.Core.Tests.Database;
using AgentSupport.Discord;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace AgentSupport.Api.Tests.Bot;

/// <summary>
/// The Ticket Bot end to end with only Discord faked: the real service (a standalone instance over a scratch database, its
/// bot routes behind the real gate and secret), the bot's real code over the real service client, its real REST client
/// against <see cref="FakeDiscordApi"/>, and the gateway's events fed as the port's records (a fake gateway).
/// </summary>
public sealed class BotHarness : IAsyncDisposable
{
    public const ulong BotUser = 990_000_000_000_000_777;

    public StandaloneHost Host { get; }
    public FakeDiscordApi Discord { get; } = new();
    public TicketBot Bot { get; }
    public RecordingLog Log { get; } = new();
    public HttpSupportServiceClient Support { get; }

    /// <summary>Set to make the service answer the bot 503 (a deploy, a restart) for requests whose path contains it.</summary>
    public OutageHandler ServiceOutage { get; } = new();

    public sealed class OutageHandler : DelegatingHandler
    {
        public string? FailPathsContaining { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            FailPathsContaining is { } part && request.RequestUri!.AbsolutePath.Contains(part, StringComparison.Ordinal)
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))
                : base.SendAsync(request, cancellationToken);
    }

    private long _interaction = 1_200_000_000_000_000_000;

    public BotHarness(SupportDatabaseFixture db)
    {
        Host = new StandaloneHost(db);
        var service = Host.CreateDefaultClient(new Uri("https://localhost/api/internal/helpdesk/"), ServiceOutage);
        Support = HttpSupportServiceClient.ForCommunityBot(service, StandaloneHost.BotSecret);
        var rest = new DiscordRest(new HttpClient(Discord) { BaseAddress = new Uri(FakeDiscordApi.ApiBase) }, new HttpClient(Discord), "bot-token");
        Bot = new TicketBot(rest, Support, new TicketBotOptions
        {
            ApplicationId = StandaloneHost.BotApplication,
            BotUserId = BotUser,
            CloseDelay = TimeSpan.Zero,
        }, Log);
    }

    public async ValueTask DisposeAsync() => await Host.DisposeAsync();

    public static string Id(ulong id) => id.ToString(CultureInfo.InvariantCulture);

    public static ulong Snowflake() => 810_000_000_000_000_000 + (ulong)SupportDatabaseFixture.Unique();

    /// <summary>A server with its @everyone role, an Administrator role, a support role, and a member list the fake answers.</summary>
    public (ulong Guild, ulong AdminRole, ulong SupportRole) Server(ulong owner)
    {
        var guild = Snowflake();
        var admin = Snowflake();
        var support = Snowflake();
        // As on Discord: the bot's own managed role holds what it was invited with, Manage Threads included.
        var botRole = Snowflake();
        Discord.Roles[guild] = new Dictionary<ulong, ulong>
        {
            [guild] = DiscordPermissions.ViewChannel, [admin] = DiscordPermissions.Administrator, [support] = 0, [botRole] = DiscordPermissions.Invite,
        };
        Discord.BotRoles[botRole] = BotUser;
        Discord.Members[guild] = new();
        Discord.Members[guild][owner] = ("Owner", [admin]);
        return (guild, admin, support);
    }

    public BotMember Member(ulong guild, ulong user, string name, bool admin = false, params ulong[] roles)
    {
        Discord.Members.GetOrAdd(guild, _ => new())[user] = (name, roles);
        return new BotMember(user, name, admin, roles);
    }

    public BotInteraction Command(ulong guild, ulong channel, BotMember member, string command, string? sub, string? group = null,
        Dictionary<string, BotOption>? options = null) =>
        new((ulong)Interlocked.Increment(ref _interaction), "token-" + Guid.NewGuid().ToString("N"), BotInteractionKind.Command, guild, channel, member,
            command, group, sub, options ?? []);

    public BotInteraction Component(ulong guild, ulong channel, BotMember member, string customId, params string[] values) =>
        new((ulong)Interlocked.Increment(ref _interaction), "token-" + Guid.NewGuid().ToString("N"), BotInteractionKind.Component, guild, channel, member,
            CustomId: customId, Values: values);

    public BotInteraction Modal(ulong guild, ulong channel, BotMember member, string customId, string subject, string? message = null) =>
        new((ulong)Interlocked.Increment(ref _interaction), "token-" + Guid.NewGuid().ToString("N"), BotInteractionKind.ModalSubmit, guild, channel, member,
            CustomId: customId, Fields: new Dictionary<string, string> { ["subject"] = subject, ["message"] = message ?? "" });

    /// <summary>The bot's last answer to an interaction (an edited "thinking" message).</summary>
    public string LastAnswer() => Discord.Edits.Last()["content"]!.GetValue<string>();

    /// <summary>The bot's immediate response to interaction <paramref name="id"/>.</summary>
    public JsonObject ResponseTo(ulong id) => Discord.Responses.Last(r => r.Id == id).Body;

    /// <summary>The instance's owner, set up, signed in on the web, with this Discord id.</summary>
    public async Task<HttpClient> OwnerAsync(ulong discordId)
    {
        Host.SetupToken = "setup-" + Guid.NewGuid().ToString("N") + "-0123456789";
        var (browser, callback) = await Host.SetupAsync(Id(discordId), "Owner");
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        return browser;
    }

    public static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    public sealed class RecordingLog : IBotLog
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();
        public void Info(string message) => Lines.Enqueue("info " + message);
        public void Warning(string message, Exception? exception = null) => Lines.Enqueue("warn " + message + (exception is null ? "" : " :: " + exception.Message));
        public void Error(string message, Exception? exception = null) => Lines.Enqueue("error " + message + (exception is null ? "" : " :: " + exception.Message));
    }
}
