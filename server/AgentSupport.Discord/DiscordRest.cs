using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentSupport.Discord;

/// <summary>
/// Discord answered: its status, its own JSON error code (0 when the body had none), and its words. An answer is a
/// verdict about the request (a refusal, an unknown channel); compare <see cref="DiscordNoAnswerException"/>.
/// </summary>
public sealed class DiscordRestException(int status, int code, string message) : Exception(message)
{
    public int Status { get; } = status;

    /// <summary>Discord's JSON error code: 10003 unknown channel, 10007 unknown member, 50001 missing access, 50013 missing permissions.</summary>
    public int Code { get; } = code;

    public bool UnknownChannel => Code == 10003 || (Status == 404 && Code == 0);
    public bool Refused => Code is 50001 or 50013 || Status == 403;
    public bool RateLimited => Status == 429;
}

/// <summary>Discord didn't answer: a timeout, a dropped connection, a 5xx, a body that isn't Discord's. Never a verdict.</summary>
public sealed class DiscordNoAnswerException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A file the bot uploads with a message.</summary>
public sealed record DiscordFile(string FileName, byte[] Content, string ContentType);

/// <summary>
/// Discord's REST API, raw: the bot's token on every call to the API base (<c>HELPDESK_DISCORD_API_URL</c>, Discord's own by
/// default), never on a file download. Every message the bot sends carries <c>allowed_mentions</c> set by its caller (the
/// bot never lets text it relays ping anyone). A 429 is waited out once in the call when Discord asks for five seconds or
/// less; otherwise it is the caller's to defer.
/// </summary>
public sealed class DiscordRest
{
    public const string DefaultApiBase = "https://discord.com/api/v10/";
    private const int MaxInlineWaitMs = 5000;

    private readonly HttpClient _api;
    private readonly HttpClient _files;

    /// <param name="api">Its <see cref="HttpClient.BaseAddress"/> is the API base, ending in '/'.</param>
    /// <param name="files">A plain client for attachment downloads: no authorization header, ever.</param>
    public DiscordRest(HttpClient api, HttpClient files, string botToken)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentException.ThrowIfNullOrEmpty(botToken);
        _api = api;
        _files = files;
        _api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bot", botToken);
        if (_api.DefaultRequestHeaders.UserAgent.Count == 0)
            _api.DefaultRequestHeaders.UserAgent.ParseAdd("DiscordBot (https://github.com/LilyHatvani/agent-support, 1.0)");
    }

    public static string Id(ulong id) => id.ToString(CultureInfo.InvariantCulture);

    public static ulong ParseId(JsonNode? node) =>
        node?.GetValue<string>() is { } text && ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0;

    // ---- commands and interactions ----

    /// <summary>The id of the application the bot token belongs to (<c>GET oauth2/applications/@me</c>).</summary>
    public async Task<ulong> ApplicationIdAsync(CancellationToken ct) =>
        ParseId((await SendAsync(HttpMethod.Get, "oauth2/applications/@me", null, ct))?["id"]);

    public Task RegisterCommandsAsync(ulong applicationId, ulong? guildId, JsonArray commands, CancellationToken ct) =>
        SendAsync(HttpMethod.Put, guildId is { } g
            ? $"applications/{Id(applicationId)}/guilds/{Id(g)}/commands"
            : $"applications/{Id(applicationId)}/commands", commands, ct);

    public Task RespondAsync(ulong interactionId, string token, JsonObject response, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, $"interactions/{Id(interactionId)}/{Uri.EscapeDataString(token)}/callback", response, ct);

    public Task EditOriginalAsync(ulong applicationId, string token, JsonObject body, CancellationToken ct) =>
        SendAsync(HttpMethod.Patch, $"webhooks/{Id(applicationId)}/{Uri.EscapeDataString(token)}/messages/@original", body, ct);

    // ---- channels and threads ----

    public async Task<ulong> CreateChannelAsync(ulong guildId, JsonObject body, CancellationToken ct) =>
        ParseId((await SendAsync(HttpMethod.Post, $"guilds/{Id(guildId)}/channels", body, ct))?["id"]);

    /// <summary>A private thread under <paramref name="channelId"/>, which only its members (and Manage Threads) see.</summary>
    public async Task<ulong> CreatePrivateThreadAsync(ulong channelId, string name, CancellationToken ct) =>
        ParseId((await SendAsync(HttpMethod.Post, $"channels/{Id(channelId)}/threads", new JsonObject
        {
            ["name"] = name,
            ["type"] = DiscordChannelTypes.PrivateThread,
            ["invitable"] = false,
            ["auto_archive_duration"] = 10080,
        }, ct))?["id"]);

    public Task AddThreadMemberAsync(ulong threadId, ulong userId, CancellationToken ct) =>
        SendAsync(HttpMethod.Put, $"channels/{Id(threadId)}/thread-members/{Id(userId)}", null, ct);

    /// <summary>Takes a member out of a private thread; one who isn't in it (or a thread that's gone) is no error.</summary>
    public async Task RemoveThreadMemberAsync(ulong threadId, ulong userId, CancellationToken ct)
    {
        try
        {
            await SendAsync(HttpMethod.Delete, $"channels/{Id(threadId)}/thread-members/{Id(userId)}", null, ct);
        }
        catch (DiscordRestException gone) when (gone.Status == 404)
        {
        }
    }

    private static ulong Bits(JsonNode? node) =>
        ulong.TryParse(node?.GetValue<string>(), NumberStyles.None, CultureInfo.InvariantCulture, out var bits) ? bits : 0;

    public Task ModifyChannelAsync(ulong channelId, JsonObject body, CancellationToken ct) =>
        SendAsync(HttpMethod.Patch, $"channels/{Id(channelId)}", body, ct);

    /// <summary>Sets one permission overwrite on a channel (type 0 a role, 1 a member).</summary>
    public Task SetPermissionAsync(ulong channelId, ulong targetId, int type, ulong allow, ulong deny, CancellationToken ct) =>
        SendAsync(HttpMethod.Put, $"channels/{Id(channelId)}/permissions/{Id(targetId)}", new JsonObject
        {
            ["type"] = type,
            ["allow"] = allow.ToString(CultureInfo.InvariantCulture),
            ["deny"] = deny.ToString(CultureInfo.InvariantCulture),
        }, ct);

    /// <summary>Removes one permission overwrite from a channel.</summary>
    public Task DeletePermissionAsync(ulong channelId, ulong targetId, CancellationToken ct) =>
        SendAsync(HttpMethod.Delete, $"channels/{Id(channelId)}/permissions/{Id(targetId)}", null, ct);

    /// <summary>Deletes a channel or thread; one Discord says is unknown is already gone (no error).</summary>
    public async Task DeleteChannelAsync(ulong channelId, CancellationToken ct)
    {
        try
        {
            await SendAsync(HttpMethod.Delete, $"channels/{Id(channelId)}", null, ct);
        }
        catch (DiscordRestException gone) when (gone.UnknownChannel)
        {
        }
    }

    /// <summary>The channel, or null when Discord says it doesn't exist.</summary>
    public async Task<BotChannel?> GetChannelAsync(ulong channelId, CancellationToken ct)
    {
        try
        {
            var c = await SendAsync(HttpMethod.Get, $"channels/{Id(channelId)}", null, ct);
            return c is null ? null : new BotChannel(ParseId(c["id"]), c["type"]?.GetValue<int>() ?? -1,
                c["guild_id"] is { } g ? ParseId(g) : null, c["parent_id"] is { } p ? ParseId(p) : null, c["name"]?.GetValue<string>())
            {
                Overwrites = (c["permission_overwrites"] as JsonArray ?? []).OfType<JsonObject>().Select(o => (ParseId(o["id"]),
                    o["type"]?.GetValue<int>() ?? 0, Bits(o["allow"]), Bits(o["deny"]))).ToArray(),
            };
        }
        catch (DiscordRestException gone) when (gone.UnknownChannel)
        {
            return null;
        }
    }

    // ---- messages ----

    /// <summary>Posts a message (with files when given, multipart) and answers its id.</summary>
    public async Task<ulong> SendMessageAsync(ulong channelId, JsonObject body, IReadOnlyList<DiscordFile>? files, CancellationToken ct)
    {
        if (files is not { Count: > 0 })
            return ParseId((await SendAsync(HttpMethod.Post, $"channels/{Id(channelId)}/messages", body, ct))?["id"]);
        var attachments = new JsonArray();
        for (var i = 0; i < files.Count; i++) attachments.Add(new JsonObject { ["id"] = i, ["filename"] = files[i].FileName });
        body["attachments"] = attachments;
        var reply = await SendAsync(HttpMethod.Post, $"channels/{Id(channelId)}/messages", body, ct, files);
        return ParseId(reply?["id"]);
    }

    /// <summary>Up to 100 messages after <paramref name="afterId"/>, oldest first.</summary>
    public async Task<IReadOnlyList<JsonObject>> MessagesAfterAsync(ulong channelId, ulong afterId, CancellationToken ct)
    {
        var page = await SendAsync(HttpMethod.Get, $"channels/{Id(channelId)}/messages?after={Id(afterId)}&limit=100", null, ct) as JsonArray;
        return page is null
            ? []
            : page.OfType<JsonObject>().OrderBy(m => ParseId(m["id"])).ToArray();
    }

    // ---- the server ----

    /// <summary>The roles that belong to a bot (an integration's managed role, <c>tags.bot_id</c>): role id → that bot's user id.</summary>
    public async Task<IReadOnlyDictionary<ulong, ulong>> BotRolesAsync(ulong guildId, CancellationToken ct)
    {
        var roles = await SendAsync(HttpMethod.Get, $"guilds/{Id(guildId)}/roles", null, ct) as JsonArray;
        return (roles ?? []).OfType<JsonObject>().Where(r => r["tags"]?["bot_id"] is not null)
            .ToDictionary(r => ParseId(r["id"]), r => ParseId(r["tags"]!["bot_id"]));
    }

    /// <summary>Each role's id and permission bits.</summary>
    public async Task<IReadOnlyDictionary<ulong, ulong>> RolesAsync(ulong guildId, CancellationToken ct)
    {
        var roles = await SendAsync(HttpMethod.Get, $"guilds/{Id(guildId)}/roles", null, ct) as JsonArray;
        return (roles ?? []).OfType<JsonObject>().ToDictionary(r => ParseId(r["id"]),
            r => ulong.TryParse(r["permissions"]?.GetValue<string>(), NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : 0);
    }

    /// <summary>A member's role ids, or null when they aren't in the server (10007).</summary>
    public async Task<(IReadOnlyList<ulong> Roles, string Name)?> MemberAsync(ulong guildId, ulong userId, CancellationToken ct)
    {
        try
        {
            var m = await SendAsync(HttpMethod.Get, $"guilds/{Id(guildId)}/members/{Id(userId)}", null, ct);
            return m is JsonObject member ? (Roles(member), Name(member)) : null;
        }
        catch (DiscordRestException gone) when (gone.Code == 10007 || gone.Status == 404)
        {
            return null;
        }
    }

    /// <summary>Up to 1000 members after <paramref name="afterUserId"/> (needs the server members intent).</summary>
    public async Task<IReadOnlyList<(ulong UserId, IReadOnlyList<ulong> Roles, bool IsBot)>> MembersAsync(ulong guildId, ulong afterUserId, CancellationToken ct)
    {
        var page = await SendAsync(HttpMethod.Get, $"guilds/{Id(guildId)}/members?limit=1000&after={Id(afterUserId)}", null, ct) as JsonArray;
        return (page ?? []).OfType<JsonObject>()
            .Select(m => (ParseId(m["user"]?["id"]), Roles(m), m["user"]?["bot"]?.GetValue<bool>() == true))
            .ToArray();
    }

    public static IReadOnlyList<ulong> Roles(JsonObject member) =>
        (member["roles"] as JsonArray ?? []).Select(ParseId).Where(id => id > 0).ToArray();

    public static string Name(JsonObject member) =>
        member["nick"]?.GetValue<string>() is { Length: > 0 } nick ? nick
        : member["user"]?["global_name"]?.GetValue<string>() is { Length: > 0 } global ? global
        : member["user"]?["username"]?.GetValue<string>() ?? "";

    // ---- files ----

    /// <summary>A message attachment's bytes, from its CDN address, without the bot's token.</summary>
    public async Task<byte[]> DownloadAsync(string url, long maxBytes, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps && !uri.IsLoopback)
            throw new DiscordRestException(400, 0, "An attachment address that isn't https.");
        try
        {
            using var response = await _files.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode >= 500) throw new DiscordNoAnswerException($"The file host answered {(int)response.StatusCode}.");
            if (!response.IsSuccessStatusCode) throw new DiscordRestException((int)response.StatusCode, 0, "The file host refused the download.");
            if (response.Content.Headers.ContentLength > maxBytes) throw new DiscordRestException(413, 0, "The file is larger than this desk takes.");
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, ct)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > maxBytes) throw new DiscordRestException(413, 0, "The file is larger than this desk takes.");
            }
            return buffer.ToArray();
        }
        catch (HttpRequestException ex)
        {
            throw new DiscordNoAnswerException("The file host can't be reached.", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new DiscordNoAnswerException("The file host didn't answer in time.", ex);
        }
    }

    // ---- plumbing ----

    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct, IReadOnlyList<DiscordFile>? files = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, path) { Content = Content(body, files) };
            HttpResponseMessage response;
            try
            {
                response = await _api.SendAsync(request, ct);
            }
            catch (HttpRequestException ex)
            {
                throw new DiscordNoAnswerException($"Discord can't be reached ({method} {Route(path)}).", ex);
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new DiscordNoAnswerException($"Discord didn't answer in time ({method} {Route(path)}).", ex);
            }
            using (response)
            {
                var text = await response.Content.ReadAsStringAsync(ct);
                var status = (int)response.StatusCode;
                JsonNode? json = null;
                try
                {
                    json = text.Length == 0 ? null : JsonNode.Parse(text);
                }
                catch (JsonException)
                {
                    // Not Discord's JSON: an edge's page. Classified below.
                }
                if (response.IsSuccessStatusCode) return json;
                if (status == 429)
                {
                    var wait = json?["retry_after"]?.GetValue<double>() ?? 1;
                    if (attempt == 0 && wait * 1000 <= MaxInlineWaitMs)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(wait), ct);
                        continue;
                    }
                    throw new DiscordRestException(429, 0, $"Discord is rate limiting {method} {Route(path)}.");
                }
                if (status >= 500 || json is not JsonObject || status == 401)
                    throw new DiscordNoAnswerException($"Discord answered {status} without a verdict ({method} {Route(path)}).");
                var code = json["code"]?.GetValue<int>() ?? 0;
                if (code == 40333) throw new DiscordNoAnswerException($"Discord's edge refused {method} {Route(path)} (40333).");
                throw new DiscordRestException(status, code, json["message"]?.GetValue<string>() ?? $"Discord refused {method} {Route(path)}.");
            }
        }
    }

    private static HttpContent? Content(JsonNode? body, IReadOnlyList<DiscordFile>? files)
    {
        if (files is not { Count: > 0 })
            return body is null ? null : new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        var form = new MultipartFormDataContent();
        var json = new StringContent(body?.ToJsonString() ?? "{}", Encoding.UTF8, "application/json");
        form.Add(json, "payload_json");
        for (var i = 0; i < files.Count; i++)
        {
            var part = new ByteArrayContent(files[i].Content);
            part.Headers.ContentType = MediaTypeHeaderValue.TryParse(files[i].ContentType, out var type) ? type : new MediaTypeHeaderValue("application/octet-stream");
            form.Add(part, $"files[{i.ToString(CultureInfo.InvariantCulture)}]", files[i].FileName);
        }
        return form;
    }

    /// <summary>The path without an interaction's token (a credential).</summary>
    private static string Route(string path)
    {
        var p = path.Split('?')[0];
        return p.StartsWith("interactions/", StringComparison.Ordinal) || p.StartsWith("webhooks/", StringComparison.Ordinal)
            ? string.Join('/', p.Split('/').Take(2)) + "/…"
            : p;
    }
}
