using System.Globalization;
using AgentSupport.Api.Auth;
using AgentSupport.Api.Http;
using AgentSupport.Api.Routes;
using AgentSupport.Api.Storage;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Standalone;
using AgentSupport.Core.Tenants;

namespace AgentSupport.Api.Standalone;

/// <summary>
/// The instance and its communities, for a signed-in person (this instance's own session, never a trusted issuer's
/// token): the instance's owner lists and makes communities; a community's owners rename it, give and take staff roles and
/// set the server's staff roles; anyone signed in reads a community's name and what they may do in it. Tickets themselves
/// are the engine's routes under <c>/api/helpdesk</c>.
/// </summary>
public static class CommunityRoutes
{
    public static void MapCommunityRoutes(this WebApplication app)
    {
        var instance = app.MapGroup("/api/instance").AddEndpointFilter(StandaloneSignIn.RequireSessionAsync).AddEndpointFilter(ApiResults.RefusalFilter);
        instance.MapGet("/communities", ListAll);
        instance.MapPost("/communities", Create);

        var community = app.MapGroup("/api/communities/{key}").AddEndpointFilter(StandaloneSignIn.RequireSessionAsync).AddEndpointFilter(ApiResults.RefusalFilter);
        community.MapGet("", Get);
        community.MapPatch("", Rename);
        community.MapGet("/staff", Staff);
        community.MapPost("/staff", GiveRole);
        community.MapDelete("/staff/{accountId:guid}", TakeRole);
        community.MapGet("/discord", Discord);
        community.MapPut("/discord", SetDiscord);
    }

    private static async Task<IResult> ListAll(HttpContext http, SupportAccountStore accounts, SupportCommunityStore communities)
    {
        if (!await IsInstanceOwnerAsync(http, accounts)) return NotOwner();
        var all = await communities.ListAsync(http.RequestAborted);
        return ApiResults.Ok<IReadOnlyList<CommunityListItem>>(all.Select(c => new CommunityListItem(c.Key, c.Name, Snowflake(c.GuildId), c.State)).ToArray());
    }

    private static async Task<IResult> Create(HttpContext http, SupportAccountStore accounts, SupportCommunityStore communities)
    {
        if (!await IsInstanceOwnerAsync(http, accounts)) return NotOwner();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "key", "guildId", "name");
        var key = body.RequiredString("key", 32).Trim();
        var name = body.RequiredString("name", 100).Trim();
        var guild = ParseSnowflake(body.RequiredString("guildId", 20), "guildId");
        var id = await communities.CreateAsync(StandaloneSignIn.Current(http).AccountId, key, guild, name, http.RequestAborted);
        var made = await communities.GetAsync(id, http.RequestAborted) ?? throw new InvalidOperationException("The community just made isn't there.");
        return ApiResults.Ok(new CommunityListItem(made.Key, made.Name, Snowflake(made.GuildId), made.State), StatusCodes.Status201Created);
    }

    private static async Task<IResult> Get(
        HttpContext http, string key, ISupportTenantStore tenants, SupportCommunityStore communities, TenantCapabilities capabilities, ISupportObjectStore bucket)
    {
        if (await CommunityAsync(key, tenants, communities, http.RequestAborted) is not { } c) return ApiResults.NotFound();
        var session = StandaloneSignIn.Current(http);
        var caps = await capabilities.CommunityAsync(c.Tenant, session.AccountId.ToString("D"), http.RequestAborted);
        var member = await communities.MemberAsync(c.Tenant.Id, session.AccountId, http.RequestAborted);
        return ApiResults.Ok(new CommunityBody(
            c.Summary.Key, c.Summary.Name, Snowflake(c.Summary.GuildId), c.Summary.State,
            new CommunityMe(member?.Role, caps.Grants(AgentSupport.Core.Authorization.SupportCapabilities.TicketView),
                caps.Grants(AgentSupport.Core.Authorization.SupportCapabilities.TicketAct), caps.Grants(CommunityCapabilities.Manage)),
            bucket.IsConfigured
                ? new UploadsState(true, null, c.Tenant.AttachmentCeilingBytes)
                : new UploadsState(false, "This desk has no file storage set up, so files can't be attached. Tickets work without them.", 0)));
    }

    private static async Task<IResult> Rename(HttpContext http, string key, ISupportTenantStore tenants, SupportCommunityStore communities)
    {
        if (await CommunityAsync(key, tenants, communities, http.RequestAborted) is not { } c) return ApiResults.NotFound();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "name");
        await communities.RenameAsync(c.Tenant.Id, StandaloneSignIn.Current(http).AccountId, body.RequiredString("name", 100).Trim(), http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> Staff(
        HttpContext http, string key, ISupportTenantStore tenants, SupportCommunityStore communities, TenantCapabilities capabilities,
        SupportAccountStore accounts)
    {
        if (await ManagedAsync(http, key, tenants, communities, capabilities) is not { } c) return ApiResults.NotFound();
        var holders = await communities.RoleHoldersAsync(c.Tenant.Id, http.RequestAborted);
        var list = new List<StaffItem>();
        foreach (var m in holders)
        {
            var discord = (await accounts.AccountAsync(m.AccountId, http.RequestAborted))?.Logins.FirstOrDefault(l => l.Provider == "discord");
            list.Add(new StaffItem(m.AccountId, m.DisplayName, m.Role!, discord?.ProviderAccountId));
        }
        return ApiResults.Ok<IReadOnlyList<StaffItem>>(list);
    }

    /// <summary>
    /// <c>{ "discordUserId" | "accountId", "role" }</c>: gives a person a role. A Discord user id that nobody has signed in
    /// with yet gets its account now, so the role is waiting when they first sign in with Discord.
    /// </summary>
    private static async Task<IResult> GiveRole(
        HttpContext http, string key, ISupportTenantStore tenants, SupportCommunityStore communities, SupportAccountStore accounts)
    {
        if (await CommunityAsync(key, tenants, communities, http.RequestAborted) is not { } c) return ApiResults.NotFound();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "discordUserId", "accountId", "role");
        var role = body.RequiredString("role", 16);
        if (!CommunityRoles.IsRole(role)) throw new BadBodyException("'role' is owner or staff.");
        var actor = StandaloneSignIn.Current(http).AccountId;
        // Only a manager may: checked before an account is made for a Discord id, so nobody else can make one.
        if (!await CanManageAsync(c.Tenant, actor, communities, accounts, http.RequestAborted)) return ApiResults.NotFound();
        Guid account;
        if (body.String("discordUserId", 20) is { Length: > 0 } discord)
            account = await accounts.AccountForDiscordAsync(ParseSnowflake(discord, "discordUserId"), null, http.RequestAborted);
        else if (body.Guid("accountId") is { } given)
            account = given;
        else
            throw new BadBodyException("Name the person: 'discordUserId' or 'accountId'.");
        await communities.SetRoleAsync(c.Tenant.Id, actor, account, role, http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> TakeRole(HttpContext http, string key, Guid accountId, ISupportTenantStore tenants, SupportCommunityStore communities)
    {
        if (await CommunityAsync(key, tenants, communities, http.RequestAborted) is not { } c) return ApiResults.NotFound();
        await communities.SetRoleAsync(c.Tenant.Id, StandaloneSignIn.Current(http).AccountId, accountId, null, http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> Discord(
        HttpContext http, string key, ISupportTenantStore tenants, SupportCommunityStore communities, TenantCapabilities capabilities,
        ISupportTransportStore transport, BotApplicationSetting bot, SupportDiscordBotStore botStore)
    {
        if (await ManagedAsync(http, key, tenants, communities, capabilities) is not { } c) return ApiResults.NotFound();
        if (bot.Id is not { } app) return ApiResults.Ok(new DiscordBody(false, null, null));
        return ApiResults.Ok(await DiscordStateAsync(c.Tenant, c.Summary.GuildId, app, transport, botStore, http.RequestAborted));
    }

    /// <summary>
    /// The community's Discord settings and what its bot last reported: the console's settings page and its JSON read the
    /// same thing. A problem the bot reported, a bot never seen, or deliveries owned by another application are said here.
    /// </summary>
    internal static async Task<DiscordBody> DiscordStateAsync(
        SupportTenant tenant, ulong guildId, ulong app, ISupportTransportStore transport, SupportDiscordBotStore botStore, CancellationToken ct)
    {
        var settings = await transport.GetSettingsAsync(tenant.Id, app, guildId, ct);
        var status = await botStore.StatusAsync(tenant.Id, app, guildId, ct);
        var owner = await botStore.DeliveryOwnerAsync(tenant.Id, ct);
        return new DiscordBody(true, SnowflakeOrNull(settings?.SupportRoleId), SnowflakeOrNull(settings?.AdminRoleId))
        {
            TicketChannelCategoryId = SnowflakeOrNull(settings?.TicketChannelCategoryId),
            LogChannelId = SnowflakeOrNull(settings?.LogChannelId),
            MaxOpenPerRequester = settings?.MaxOpenPerRequester ?? 3,
            WelcomeMessage = settings?.WelcomeMessage,
            TicketMode = settings?.TicketMode ?? DiscordTicketModes.Channel,
            BotSeenAt = status?.SeenAt,
            Problems = status?.Problems.Select(p => new DiscordProblemItem(p.Code, p.Detail)).ToArray() ?? [],
            DeliveriesOwnedElsewhere = owner is { } o && o != app,
        };
    }

    /// <summary>
    /// The server's Discord settings, the same ones the bot's <c>/ticket-setup config</c> writes: <c>supportRoleId</c>,
    /// <c>adminRoleId</c>, <c>ticketChannelCategoryId</c>, <c>logChannelId</c> (omitted keeps, <c>""</c> clears),
    /// <c>maxOpenPerRequester</c> (0 is no cap), <c>welcomeMessage</c> (<c>""</c> clears), <c>ticketMode</c>
    /// (<c>channel</c> or <c>thread</c>).
    /// </summary>
    private static async Task<IResult> SetDiscord(
        HttpContext http, string key, ISupportTenantStore tenants, SupportCommunityStore communities, TenantCapabilities capabilities,
        ISupportTransportStore transport, BotApplicationSetting bot, SupportDiscordBotStore botStore)
    {
        if (await ManagedAsync(http, key, tenants, communities, capabilities) is not { } c) return ApiResults.NotFound();
        if (bot.Id is not { } app)
            return ApiResults.Error(StatusCodes.Status409Conflict, StandaloneCodes.BotNotConfigured,
                "Set up the community's bot first (HELPDESK_BOT_APPLICATION_ID): its roles are the bot's server settings.");
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false,
            "supportRoleId", "adminRoleId", "ticketChannelCategoryId", "logChannelId", "maxOpenPerRequester", "welcomeMessage", "ticketMode");
        var ct = http.RequestAborted;
        // Parsed in full before anything is written, so a bad value changes nothing.
        var support = RoleChange(body, "supportRoleId");
        var admin = RoleChange(body, "adminRoleId");
        var category = RoleChange(body, "ticketChannelCategoryId");
        var log = RoleChange(body, "logChannelId");
        int? maxOpen = null;
        if (body.Has("maxOpenPerRequester"))
        {
            var text = body.IsNull("maxOpenPerRequester") ? "" : body.String("maxOpenPerRequester", 4)?.Trim() ?? "";
            maxOpen = int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 0 and <= 100
                ? n
                : throw new BadBodyException("'maxOpenPerRequester' is a number from 0 (no cap) to 100.");
        }
        var welcome = body.Has("welcomeMessage") ? (body.IsNull("welcomeMessage") ? "" : body.String("welcomeMessage", 2000) ?? "") : null;
        var mode = body.Has("ticketMode") ? body.String("ticketMode", 16) : null;
        if (support == c.Summary.GuildId || admin == c.Summary.GuildId) throw new BadBodyException("@everyone can't be a staff role.");
        if (mode is not null && !DiscordTicketModes.IsMode(mode)) throw new BadBodyException("'ticketMode' is channel or thread.");

        var actor = StandaloneSignIn.Current(http).AccountId;
        if (support is not null || admin is not null)
            await communities.SetStaffRolesAsync(c.Tenant.Id, actor, app, support, admin, ct);
        if (category is not null || log is not null || maxOpen is not null || welcome is not null)
            await transport.UpsertSettingsAsync(c.Tenant.Id, app, c.Summary.GuildId, new SupportDiscordSettingsChange
            {
                TicketChannelCategoryId = category,
                LogChannelId = log,
                MaxOpenPerRequester = maxOpen,
                WelcomeMessage = welcome,
            }, ct);
        if (mode is not null) await botStore.SetTicketModeAsync(c.Tenant.Id, app, c.Summary.GuildId, mode, ct);
        return Results.NoContent();
    }

    // ---- helpers ----

    private sealed record Community(SupportTenant Tenant, CommunitySummary Summary);

    private static async Task<Community?> CommunityAsync(string key, ISupportTenantStore tenants, SupportCommunityStore communities, CancellationToken ct)
    {
        if (key.Length is 0 or > 32) return null;
        if (await tenants.GetByKeyAsync(key, ct) is not { Kind: SupportTenantKind.Community } tenant) return null;
        return await communities.GetAsync(tenant.Id, ct) is { } summary ? new Community(tenant, summary) : null;
    }

    /// <summary>The community, when this person manages it; otherwise null, which answers "not found" like a missing one.</summary>
    private static async Task<Community?> ManagedAsync(
        HttpContext http, string key, ISupportTenantStore tenants, SupportCommunityStore communities, TenantCapabilities capabilities)
    {
        if (await CommunityAsync(key, tenants, communities, http.RequestAborted) is not { } c) return null;
        var caps = await capabilities.CommunityAsync(c.Tenant, StandaloneSignIn.Current(http).AccountId.ToString("D"), http.RequestAborted);
        return caps.Grants(CommunityCapabilities.Manage) ? c : null;
    }

    private static async Task<bool> CanManageAsync(SupportTenant tenant, Guid account, SupportCommunityStore communities, SupportAccountStore accounts, CancellationToken ct) =>
        (await accounts.InstanceAsync(ct)).OwnerAccountId == account
        || (await communities.MemberAsync(tenant.Id, account, ct))?.Role == CommunityRoles.Owner;

    private static async Task<bool> IsInstanceOwnerAsync(HttpContext http, SupportAccountStore accounts) =>
        (await accounts.InstanceAsync(http.RequestAborted)).OwnerAccountId == StandaloneSignIn.Current(http).AccountId;

    private static IResult NotOwner() =>
        ApiResults.Error(StatusCodes.Status403Forbidden, StandaloneCodes.NotInstanceOwner, "Only the instance's owner manages its communities.");

    private static ulong ParseSnowflake(string value, string field) =>
        ulong.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id is > 0 and <= long.MaxValue
            ? id
            : throw new BadBodyException($"'{field}' is a Discord id: digits only.");

    private static ulong? RoleChange(JsonBody body, string field)
    {
        if (!body.Has(field)) return null;
        var value = body.IsNull(field) ? "" : body.String(field, 20) ?? "";
        return value.Length == 0 ? 0 : ParseSnowflake(value, field);
    }

    private static string Snowflake(ulong id) => id.ToString(CultureInfo.InvariantCulture);

    private static string? SnowflakeOrNull(ulong? id) => id is { } v ? Snowflake(v) : null;

    public sealed record CommunityListItem(string Key, string Name, string GuildId, string State);

    public sealed record CommunityMe(string? Role, bool CanView, bool CanAct, bool CanManage);

    public sealed record UploadsState(bool Enabled, string? Reason, long MaxBytes);

    public sealed record CommunityBody(string Key, string Name, string GuildId, string State, CommunityMe Me, UploadsState Uploads);

    public sealed record StaffItem(Guid AccountId, string? DisplayName, string Role, string? DiscordUserId);

    public sealed record DiscordBody(bool BotConfigured, string? SupportRoleId, string? AdminRoleId)
    {
        public string? TicketChannelCategoryId { get; init; }
        public string? LogChannelId { get; init; }
        public int MaxOpenPerRequester { get; init; } = 3;
        public string? WelcomeMessage { get; init; }
        public string TicketMode { get; init; } = DiscordTicketModes.Channel;

        /// <summary>When the bot last said it serves this server; null when it never has.</summary>
        public DateTimeOffset? BotSeenAt { get; init; }

        public IReadOnlyList<DiscordProblemItem> Problems { get; init; } = [];

        /// <summary>The community's Discord deliveries belong to another application than the configured bot's.</summary>
        public bool DeliveriesOwnedElsewhere { get; init; }
    }

    public sealed record DiscordProblemItem(string Code, string? Detail);
}
