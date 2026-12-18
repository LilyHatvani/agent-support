using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace AgentSupport.Api.Tests.Bot;

/// <summary>
/// Discord's REST API as a test double, at the HTTP level: the bot's real <c>DiscordRest</c> talks to it. It keeps what a
/// server would: channels with their permission overwrites, private threads and their members, messages (with a nonce
/// sent with enforce_nonce answered by the first copy, as Discord does), the server's roles and members, and every
/// interaction answer. Attachments are served from <see cref="CdnBase"/>. Nothing here is Discord's code; it plays the
/// documented shapes the bot reads.
/// </summary>
public sealed class FakeDiscordApi : HttpMessageHandler
{
    public const string ApiBase = "https://discord.test/api/v10/";
    public const string CdnBase = "https://cdn.discord.test/";

    // Process-wide, as Discord's ids are unique: tests share one database, where a channel id binds once.
    private static long _next = 1_300_000_000_000_000_000;
    private readonly object _gate = new();

    public sealed record Channel(ulong Id, ulong GuildId, int Type, string Name, ulong? ParentId, JsonArray Overwrites)
    {
        public bool Archived { get; set; }
        public bool Locked { get; set; }
        public string CurrentName { get; set; } = Name;
        public HashSet<ulong> ThreadMembers { get; } = [];
    }

    public sealed record Message(ulong Id, ulong ChannelId, ulong AuthorId, string AuthorName, bool AuthorBot, string Content, JsonObject Body,
        IReadOnlyList<(string Name, byte[] Bytes)> Files, IReadOnlyList<ulong> AuthorRoles);

    public ConcurrentDictionary<ulong, Channel> Channels { get; } = new();
    public ConcurrentBag<ulong> DeletedChannels { get; } = [];
    public List<Message> Messages { get; } = [];
    public ConcurrentQueue<(ulong Id, JsonObject Body)> Responses { get; } = new();
    public ConcurrentQueue<JsonObject> Edits { get; } = new();

    /// <summary>The application the token belongs to (<c>GET oauth2/applications/@me</c>); null answers 503.</summary>
    public ulong? TokenApplication { get; set; }
    public ConcurrentDictionary<string, byte[]> Cdn { get; } = new();
    public JsonArray? RegisteredCommands { get; private set; }

    /// <summary>Per server: role id → permission bits (the server's own id is @everyone).</summary>
    public ConcurrentDictionary<ulong, Dictionary<ulong, ulong>> Roles { get; } = new();

    /// <summary>Roles that belong to a bot (an integration's managed role): role id → that bot's user id.</summary>
    public ConcurrentDictionary<ulong, ulong> BotRoles { get; } = new();

    /// <summary>Per server: member id → (name, roles).</summary>
    public ConcurrentDictionary<ulong, ConcurrentDictionary<ulong, (string Name, ulong[] Roles)>> Members { get; } = new();

    /// <summary>When set, every call is answered with it (a Discord outage, a refusal).</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Override { get; set; }

    public ulong NewId() => (ulong)Interlocked.Increment(ref _next);

    public Channel AddChannel(ulong guild, int type = 0, string name = "general", ulong? parent = null)
    {
        var c = new Channel(NewId(), guild, type, name, parent, []);
        Channels[c.Id] = c;
        return c;
    }

    /// <summary>A member posts in a channel (as a person, not through the bot): what the gateway would announce, and what the API lists.</summary>
    public Message Post(ulong channel, ulong author, string name, string content, ulong[]? roles = null, IReadOnlyList<(string Name, byte[] Bytes)>? files = null)
    {
        var id = NewId();
        var body = new JsonObject { ["content"] = content };
        var m = new Message(id, channel, author, name, false, content, body, files ?? [], roles ?? []);
        lock (_gate) Messages.Add(m);
        foreach (var f in m.Files) Cdn[$"{CdnBase}{id}/{f.Name}"] = f.Bytes;
        return m;
    }

    public IReadOnlyList<Message> In(ulong channel)
    {
        lock (_gate) return Messages.Where(m => m.ChannelId == channel).OrderBy(m => m.Id).ToArray();
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Override?.Invoke(request) is { } overridden) return overridden;
        var url = request.RequestUri!.ToString();
        if (url.StartsWith(CdnBase, StringComparison.Ordinal))
        {
            if (request.Headers.Authorization is not null) return Error(HttpStatusCode.BadRequest, 0, "the CDN never takes a token");
            return Cdn.TryGetValue(url, out var bytes) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) } : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
        if (request.Headers.Authorization?.Scheme != "Bot") return Error(HttpStatusCode.Unauthorized, 0, "401: Unauthorized");
        var path = request.RequestUri.AbsolutePath["/api/v10/".Length..];
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
        var seg = path.Split('/');
        var method = request.Method.Method;
        var (json, files) = await BodyAsync(request, cancellationToken);

        switch (method, seg.Length > 0 ? seg[0] : "")
        {
            case ("GET", "oauth2") when seg is [_, "applications", "@me"]:
                return TokenApplication is { } app
                    ? Ok(new JsonObject { ["id"] = Id(app) })
                    : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            case ("PUT", "applications"):
                RegisteredCommands = json as JsonArray;
                return Ok(json ?? new JsonArray());
            case ("POST", "interactions"):
                Responses.Enqueue((ulong.Parse(seg[1], CultureInfo.InvariantCulture), (JsonObject)json!));
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            case ("PATCH", "webhooks"):
                Edits.Enqueue((JsonObject)json!);
                return Ok(new JsonObject { ["id"] = Id(NewId()) });
            case ("POST", "guilds") when seg is [_, var g, "channels"]:
            {
                var body = (JsonObject)json!;
                var guild = ulong.Parse(g, CultureInfo.InvariantCulture);
                ulong? parent = body["parent_id"]?.GetValue<string>() is { } p ? ulong.Parse(p, CultureInfo.InvariantCulture) : null;
                var c = new Channel(NewId(), guild, body["type"]?.GetValue<int>() ?? 0, body["name"]!.GetValue<string>(), parent,
                    (JsonArray)(body["permission_overwrites"]?.DeepClone() ?? new JsonArray()));
                Channels[c.Id] = c;
                return Ok(ChannelJson(c));
            }
            case ("GET", "guilds") when seg is [_, var g, "roles"]:
                return Ok(new JsonArray((Roles.GetValueOrDefault(ulong.Parse(g, CultureInfo.InvariantCulture)) ?? []).Select(r => (JsonNode)new JsonObject
                {
                    ["id"] = Id(r.Key), ["permissions"] = r.Value.ToString(CultureInfo.InvariantCulture),
                    ["tags"] = BotRoles.TryGetValue(r.Key, out var bot) ? new JsonObject { ["bot_id"] = Id(bot) } : null,
                }).ToArray()));
            case ("GET", "guilds") when seg is [_, var g, "members", var u]:
            {
                var members = Members.GetValueOrDefault(ulong.Parse(g, CultureInfo.InvariantCulture));
                return members is not null && members.TryGetValue(ulong.Parse(u, CultureInfo.InvariantCulture), out var m)
                    ? Ok(MemberJson(ulong.Parse(u, CultureInfo.InvariantCulture), m))
                    : Error(HttpStatusCode.NotFound, 10007, "Unknown Member");
            }
            case ("GET", "guilds") when seg is [_, var g, "members"]:
            {
                var after = ulong.Parse(query["after"] ?? "0", CultureInfo.InvariantCulture);
                var members = Members.GetValueOrDefault(ulong.Parse(g, CultureInfo.InvariantCulture)) ?? new();
                return Ok(new JsonArray(members.Where(m => m.Key > after).OrderBy(m => m.Key).Take(1000)
                    .Select(m => (JsonNode)MemberJson(m.Key, m.Value)).ToArray()));
            }
            case (_, "channels"):
                return ChannelRoute(method, seg, query, json, files);
        }
        return Error(HttpStatusCode.NotFound, 0, $"The fake doesn't know {method} {path}");
    }

    private HttpResponseMessage ChannelRoute(string method, string[] seg, System.Collections.Specialized.NameValueCollection query, JsonNode? json,
        IReadOnlyList<(string Name, byte[] Bytes)> files)
    {
        var id = ulong.Parse(seg[1], CultureInfo.InvariantCulture);
        if (!Channels.TryGetValue(id, out var channel)) return Error(HttpStatusCode.NotFound, 10003, "Unknown Channel");
        switch (method, seg.Length)
        {
            case ("GET", 2):
                return Ok(ChannelJson(channel));
            case ("DELETE", 2):
                Channels.TryRemove(id, out _);
                DeletedChannels.Add(id);
                return Ok(ChannelJson(channel));
            case ("PATCH", 2):
            {
                var body = (JsonObject)json!;
                if (body["archived"] is { } a) channel.Archived = a.GetValue<bool>();
                if (body["locked"] is { } l) channel.Locked = l.GetValue<bool>();
                if (body["name"] is { } n) channel.CurrentName = n.GetValue<string>();
                return Ok(ChannelJson(channel));
            }
        }
        switch (method, seg[2])
        {
            case ("POST", "messages"):
            {
                var body = (JsonObject)json!;
                if (channel.Archived) return Error(HttpStatusCode.BadRequest, 50083, "Thread is archived");
                lock (_gate)
                {
                    if (body["enforce_nonce"]?.GetValue<bool>() == true && body["nonce"]?.GetValue<string>() is { } nonce
                        && Messages.FirstOrDefault(m => m.ChannelId == id && m.Body["nonce"]?.GetValue<string>() == nonce) is { } earlier)
                        return Ok(new JsonObject { ["id"] = Id(earlier.Id), ["channel_id"] = Id(id) });
                    var m = new Message(NewId(), id, 999, "bot", true, body["content"]?.GetValue<string>() ?? "", body, files, []);
                    Messages.Add(m);
                    return Ok(new JsonObject { ["id"] = Id(m.Id), ["channel_id"] = Id(id) });
                }
            }
            case ("GET", "messages"):
            {
                var after = ulong.Parse(query["after"] ?? "0", CultureInfo.InvariantCulture);
                // Newest first, as Discord answers.
                var page = In(id).Where(m => m.Id > after).Take(100).OrderByDescending(m => m.Id);
                return Ok(new JsonArray(page.Select(m => (JsonNode)new JsonObject
                {
                    ["id"] = Id(m.Id), ["channel_id"] = Id(id), ["content"] = m.Content,
                    ["author"] = new JsonObject { ["id"] = Id(m.AuthorId), ["username"] = m.AuthorName, ["bot"] = m.AuthorBot },
                    ["attachments"] = new JsonArray(m.Files.Select((f, i) => (JsonNode)new JsonObject
                    {
                        ["id"] = Id(m.Id + (ulong)i + 1), ["filename"] = f.Name, ["size"] = f.Bytes.Length, ["content_type"] = "text/plain",
                        ["url"] = $"{CdnBase}{m.Id}/{f.Name}",
                    }).ToArray()),
                }).ToArray()));
            }
            case ("POST", "threads"):
            {
                var body = (JsonObject)json!;
                var t = new Channel(NewId(), channel.GuildId, body["type"]!.GetValue<int>(), body["name"]!.GetValue<string>(), id, []);
                Channels[t.Id] = t;
                return Ok(ChannelJson(t));
            }
            case ("PUT", "permissions"):
            {
                var target = seg[3];
                var body = (JsonObject)json!;
                lock (_gate)
                {
                    foreach (var o in channel.Overwrites.Where(o => o!["id"]!.GetValue<string>() == target).ToArray()) channel.Overwrites.Remove(o);
                    channel.Overwrites.Add(new JsonObject { ["id"] = target, ["type"] = body["type"]!.GetValue<int>(),
                        ["allow"] = body["allow"]!.GetValue<string>(), ["deny"] = body["deny"]!.GetValue<string>() });
                }
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            case ("DELETE", "permissions"):
                lock (_gate)
                    foreach (var o in channel.Overwrites.Where(o => o!["id"]!.GetValue<string>() == seg[3]).ToArray()) channel.Overwrites.Remove(o);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            case ("PUT", "thread-members"):
                channel.ThreadMembers.Add(ulong.Parse(seg[3], CultureInfo.InvariantCulture));
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            case ("DELETE", "thread-members"):
                channel.ThreadMembers.Remove(ulong.Parse(seg[3], CultureInfo.InvariantCulture));
                return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        return Error(HttpStatusCode.NotFound, 0, "The fake doesn't know this channel route");
    }

    private static async Task<(JsonNode? Json, IReadOnlyList<(string Name, byte[] Bytes)> Files)> BodyAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Content is null) return (null, []);
        if (request.Content is MultipartFormDataContent form)
        {
            JsonNode? json = null;
            var files = new List<(string, byte[])>();
            foreach (var part in form)
            {
                var name = part.Headers.ContentDisposition?.Name?.Trim('"');
                if (name == "payload_json") json = JsonNode.Parse(await part.ReadAsStringAsync(ct));
                else files.Add((part.Headers.ContentDisposition?.FileName?.Trim('"') ?? "file", await part.ReadAsByteArrayAsync(ct)));
            }
            return (json, files);
        }
        var text = await request.Content.ReadAsStringAsync(ct);
        return (text.Length == 0 ? null : JsonNode.Parse(text), []);
    }

    private static JsonObject ChannelJson(Channel c) => new()
    {
        ["id"] = Id(c.Id), ["type"] = c.Type, ["guild_id"] = Id(c.GuildId), ["name"] = c.CurrentName,
        ["parent_id"] = c.ParentId is { } p ? Id(p) : null,
        ["permission_overwrites"] = c.Overwrites.DeepClone(),
    };

    private static JsonObject MemberJson(ulong id, (string Name, ulong[] Roles) m) => new()
    {
        ["user"] = new JsonObject { ["id"] = Id(id), ["username"] = m.Name },
        ["roles"] = new JsonArray(m.Roles.Select(r => (JsonNode)Id(r)).ToArray()),
    };

    private static string Id(ulong id) => id.ToString(CultureInfo.InvariantCulture);

    private static HttpResponseMessage Ok(JsonNode body) => new(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Error(HttpStatusCode status, int code, string message) => new(status)
    {
        Content = new StringContent(new JsonObject { ["code"] = code, ["message"] = message }.ToJsonString(), Encoding.UTF8, "application/json"),
    };
}
