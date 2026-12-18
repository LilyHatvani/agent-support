using System.Globalization;
using AgentSupport.Api.Auth;
using AgentSupport.Api.Http;
using AgentSupport.Api.Standalone;
using AgentSupport.Client.Wire;
using AgentSupport.Core.Authorization;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Standalone;
using AgentSupport.Core.Tenants;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using ILoggerFactory = AgentSupport.Core.Logging.ILoggerFactory;
using LogLevel = AgentSupport.Core.Logging.LogLevel;

namespace AgentSupport.Api.Routes;

/// <summary>
/// The standalone Ticket Bot's own routes (docs/ROADMAP.md AS4), beside the relay and commands it shares with every bot
/// (<see cref="BotRoutes"/>): which community a server is and making one, the catch-up read, member facts seen outside a
/// command, the bot's status report, and a ticket's transcript for the log channel.
/// </summary>
public static class CommunityBotRoutes
{
    /// <summary>The most member facts in one report.</summary>
    public const int MaxFactsPerReport = 1000;

    public static IEndpointRouteBuilder MapCommunityBotRoutes(this IEndpointRouteBuilder app)
    {
        // No tenant in the path: the server's own id finds its community.
        var guild = app.MapGroup(HelpdeskServicePaths.ServicePrefix + "/discord/guilds/{guildId}").AddEndpointFilter(ApiResults.RefusalFilter);
        guild.MapPost("/resolve", Resolve).ForService(ServiceRoute.DiscordGuildResolve);
        guild.MapPost("/community", Register).ForService(ServiceRoute.DiscordGuildCommunity);

        var t = app.MapGroup(HelpdeskServicePaths.ServicePrefix + "/tenants/{tenantKey}/discord").AddEndpointFilter(ApiResults.RefusalFilter);
        t.MapGet("/catchup", Catchup).ForService(ServiceRoute.DiscordCatchup);
        t.MapPost("/members/facts", MemberFacts).ForService(ServiceRoute.DiscordMemberFacts);
        t.MapGet("/members/facts", FactHolders).ForService(ServiceRoute.DiscordFactHolders);
        t.MapPost("/status", Status).ForService(ServiceRoute.DiscordStatus);
        t.MapGet("/tickets/{number:long}/transcript", Transcript).ForService(ServiceRoute.DiscordTranscript);
        return app;
    }

    // ---- server-level ----

    /// <summary>
    /// Which community the server is, for this instance's own bot only (another application id: not found). Its Discord
    /// deliveries become this application's when they belong to none yet; when another application already owns them, the
    /// answer says so (the bot claims nothing for it, and the console shows the mismatch).
    /// </summary>
    private static async Task<IResult> Resolve(
        HttpContext http, string guildId, SupportCommunityStore communities, ISupportTransportStore transport, SupportDiscordBotStore botStore,
        BotApplicationSetting bot, StandaloneSettings settings, ILoggerFactory loggerFactory)
    {
        _ = http.ServiceCaller();
        var request = await ServiceBodies.ReadAsync<DiscordGuildResolveRequest>(http.Request);
        if (bot.Id is not { } app || request.ApplicationId != app || !TrySnowflake(guildId, out var guild)) return ApiResults.NotFound();
        if (await communities.GetByGuildAsync(guild, http.RequestAborted) is not { } community) return ApiResults.NotFound();
        var owned = await botStore.EnsureDeliveryOwnerAsync(community.TenantId, app, http.RequestAborted);
        if (!owned)
            loggerFactory.Create("AgentSupport.Bot").Log(LogLevel.Warning,
                $"Community {community.Key}'s Discord deliveries belong to another application than HELPDESK_BOT_APPLICATION_ID; its relay is idle.");
        var stored = await transport.GetSettingsAsync(community.TenantId, app, guild, http.RequestAborted);
        return ApiResults.Ok(Resolution(community, settings, owned) with { Settings = stored is null ? null : BotRoutes.Settings(stored) });
    }

    /// <summary>
    /// Makes the server a community, from Discord: only when the Discord member asking owns this instance (the same rule the
    /// console's "add a community" keeps, in <c>fn_support_create_community</c>). Already a community: answered as it is.
    /// </summary>
    private static async Task<IResult> Register(
        HttpContext http, string guildId, SupportCommunityStore communities, SupportDiscordBotStore botStore, SupportAccountStore accounts,
        BotApplicationSetting bot, StandaloneSettings settings)
    {
        _ = http.ServiceCaller();
        var request = await ServiceBodies.ReadAsync<DiscordGuildCommunityRequest>(http.Request);
        var ct = http.RequestAborted;
        if (bot.Id is not { } app || request.ApplicationId != app || !TrySnowflake(guildId, out var guild) || request.Discord.GuildId != guild)
            return ApiResults.NotFound();
        if (await communities.GetByGuildAsync(guild, ct) is { } existing)
        {
            var owned = await botStore.EnsureDeliveryOwnerAsync(existing.TenantId, app, ct);
            return ApiResults.Ok(new DiscordGuildCommunityResponse(false, Resolution(existing, settings, owned)));
        }
        if (request.Discord.UserId is not { } user || !BotActors.IsSnowflake(user)) throw new BadBodyException("'discord.userId' is required.");
        // A lookup that never makes an account: a stranger asking gets the refusal, not an account.
        var account = await botStore.DiscordAccountAsync(user, ct);
        if (account is null || (await accounts.InstanceAsync(ct)).OwnerAccountId != account)
            return ApiResults.Error(StatusCodes.Status403Forbidden, StandaloneCodes.NotInstanceOwner,
                "Only the owner of this desk can add a server. They can run this command, or add the server in the console.");

        var name = BotActors.Name(request.Name) ?? $"Server {BotActors.Id(guild)}";
        Guid tenant;
        try
        {
            tenant = await communities.CreateAsync(account.Value, KeyFor(name), guild, name, ct);
        }
        catch (SupportRefusalException taken) when (taken.DatabaseCode is "community_key_taken" or "community_key_invalid")
        {
            tenant = await communities.CreateAsync(account.Value, "g" + BotActors.Id(guild), guild, name, ct);
        }
        await botStore.EnsureDeliveryOwnerAsync(tenant, app, ct);
        var made = await communities.GetAsync(tenant, ct) ?? throw new InvalidOperationException("The community just made isn't there.");
        return ApiResults.Ok(new DiscordGuildCommunityResponse(true, Resolution(made, settings, true)), StatusCodes.Status201Created);
    }

    /// <summary>A key from the server's name: lowercase ASCII letters and digits joined by '-', at most 32; "g" + the id when nothing is left.</summary>
    internal static string KeyFor(string name)
    {
        var key = new System.Text.StringBuilder();
        foreach (var c in name.ToLowerInvariant())
        {
            if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9')) key.Append(c);
            else if (key.Length > 0 && key[^1] != '-') key.Append('-');
            if (key.Length >= 32) break;
        }
        var text = key.ToString().Trim('-');
        return text.Length == 0 ? "server" : text;
    }

    private static DiscordGuildResolution Resolution(CommunitySummary community, StandaloneSettings settings, bool owned)
    {
        var portal = settings.PublicUri is { } root ? new Uri(root, $"/c/{Uri.EscapeDataString(community.Key)}/tickets").ToString() : null;
        return new DiscordGuildResolution(community.Key, community.Name, portal is null ? null : portal + "/{number}", portal, owned);
    }

    // ---- per community ----

    private static async Task<IResult> Catchup(HttpContext http, SupportDiscordBotStore botStore, BotApplicationSetting bot)
    {
        var service = http.Service();
        if (bot.Id is not { } app || !TrySnowflake(http.Request.Query["applicationId"].ToString(), out var asked) || asked != app)
            return ApiResults.NotFound();
        var channels = await botStore.CatchupAsync(service.Tenant.Id, app, http.RequestAborted);
        return ApiResults.Ok<IReadOnlyList<DiscordCatchupChannel>>(channels
            .Where(c => service.Tenant.Kind != SupportTenantKind.Community || c.GuildId == service.Tenant.GuildId)
            .Select(c => new DiscordCatchupChannel(c.Number, c.ChannelId, c.Status, c.LastDiscordMessageId, c.RequesterDiscordUserId)).ToArray());
    }

    /// <summary>
    /// Facts seen outside a command. Only for people the instance already knows (a login, or met by the bot in a command):
    /// a server's whole member list makes no accounts. A member who left keeps no standing (no Administrator, no roles).
    /// </summary>
    private static async Task<IResult> MemberFacts(HttpContext http, SupportDiscordBotStore botStore, SupportCommunityStore communities)
    {
        var service = http.Service();
        var request = await ServiceBodies.ReadAsync<DiscordMemberFactsRequest>(http.Request);
        if (service.Tenant.Kind != SupportTenantKind.Community) return ApiResults.NotFound();
        BotActors.RequireServer(service, request.GuildId);
        if (request.Members.Count > MaxFactsPerReport) throw new BadBodyException($"At most {MaxFactsPerReport} members per report.");
        var recorded = 0;
        foreach (var m in request.Members)
        {
            if (!BotActors.IsSnowflake(m.UserId) || m.RoleIds.Count > 250 || m.RoleIds.Any(r => !BotActors.IsSnowflake(r)))
                throw new BadBodyException("A member is a Discord id with at most 250 role ids.");
            if (await botStore.DiscordAccountAsync(m.UserId, http.RequestAborted) is not { } account) continue;
            await communities.SetFactsAsync(service.Tenant.Id, account, m.Present && m.IsAdministrator, m.Present ? m.RoleIds.ToArray() : [], http.RequestAborted);
            recorded++;
        }
        return ApiResults.Ok(new DiscordMemberFactsResponse(recorded));
    }

    private static async Task<IResult> FactHolders(HttpContext http, SupportDiscordBotStore botStore)
    {
        var service = http.Service();
        if (service.Tenant.Kind != SupportTenantKind.Community) return ApiResults.NotFound();
        return ApiResults.Ok(new DiscordFactHolders(await botStore.FactHoldersAsync(service.Tenant.Id, http.RequestAborted)));
    }

    private static async Task<IResult> Status(HttpContext http, SupportDiscordBotStore botStore, BotApplicationSetting bot)
    {
        var service = http.Service();
        var request = await ServiceBodies.ReadAsync<DiscordStatusRequest>(http.Request);
        if (bot.Id is not { } app || request.ApplicationId != app) return ApiResults.NotFound();
        BotActors.RequireServer(service, request.GuildId);
        if (request.Problems.Count > SupportDiscordBotStore.MaxProblems) throw new BadBodyException("At most 20 problems.");
        await botStore.ReportStatusAsync(service.Tenant.Id, app, request.GuildId,
            request.Problems.Select(p => new DiscordProblem(p.Code, p.Detail)).ToArray(), http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> Transcript(HttpContext http, long number, Transcripts transcripts)
    {
        var service = http.Service();
        return await transcripts.TextAsync(service.Tenant, number, http.RequestAborted) is { } text
            ? Transcripts.File(number, text)
            : ApiResults.NotFound();
    }

    private static bool TrySnowflake(string? text, out ulong id) =>
        ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id is > 0 and <= long.MaxValue;
}
