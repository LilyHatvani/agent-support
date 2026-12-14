using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;
using AgentKit.McpOAuth;
using AgentSupport.Api.Hosting;
using AgentSupport.Api.Standalone;
using AgentSupport.Core.Agents;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Standalone;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenIddict.Abstractions;

namespace AgentSupport.Api.Mcp;

/// <summary>
/// The MCP door (docs/ROADMAP.md AS5, docs/specs/mcp.md): the OAuth server MCP clients sign in with
/// (<c>AgentKit.McpOAuth</c>, consumed, never copied), its consent page approved by a signed-in manager of the community,
/// and the MCP endpoint at <c>/mcp</c>, whose every call runs as the connection the gate resolved for that very request:
/// its community and its level, read fresh. On only when <c>Support__PublicUrl</c> and <c>DATABASE_URL</c> are set.
/// </summary>
public static class McpDoor
{
    /// <summary>The one scope every grant names.</summary>
    public const string Scope = "support";

    /// <summary>Where the package's own tables live: support_runtime may change them, unlike the engine's schema.</summary>
    public const string OAuthSchema = "support_oauth";

    public const string ConnectionIdClaim = "agentsupport:connection_id";
    public const string TenantIdClaim = "agentsupport:tenant_id";
    public const string TenantKeyClaim = "agentsupport:tenant_key";
    public const string IdentityIdClaim = "agentsupport:identity_id";
    public const string LevelClaim = "agentsupport:level";
    public const string ReadsNotesClaim = "agentsupport:reads_notes";
    public const string AgentNameClaim = "agentsupport:agent_name";
    public const string LabelClaim = "agentsupport:label";

    public static IServiceCollection AddMcpDoor(this IServiceCollection services, IConfiguration config)
    {
        var url = config[SupportDatabaseConnection.UrlVariable];
        var databaseConfigured = !string.IsNullOrWhiteSpace(url);
        // The runtime login, its search path on the package's schema. Without a database the store points nowhere and
        // the server stays off (no PublicUrl), so nothing ever opens it.
        var connection = databaseConfigured
            ? new NpgsqlConnectionStringBuilder(new SupportDatabaseConnection(config).ConnectionString)
            {
                SearchPath = OAuthSchema,
                ApplicationName = SupportDatabaseConnection.ApplicationName,
                MaxPoolSize = 5,
            }.ConnectionString
            : SupportDatabaseConnection.Unconfigured;
        var publicUrl = databaseConfigured && config[StandaloneSettings.PublicUrlKey] is { Length: > 0 } u ? u.TrimEnd('/') : null;
        var perClient = config.GetValue("Support:OAuth:AuthorizeRateLimitPerMinute", 30);

        services.AddMcpOAuth(o =>
        {
            o.PublicUrl = publicUrl;
            o.ConnectionString = connection;
            o.Scope = Scope;
            o.ResourceName = "Agent Support";
            o.ConsentDescription =
                "It will work on the community you pick at Propose: it reads tickets as staff do, drafts replies and suggests; a person sends and changes. You can raise or lower that, or revoke it, any time from the community's Settings.";
            o.Clients.Add(McpOAuthClient.ClaudeAi);
            o.Clients.Add(McpOAuthClient.ClaudeCode);
            o.MetadataDocumentHosts.Add("claude.ai");
            o.MetadataDocumentHosts.Add("chatgpt.com");
            o.AuthorizeRateLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                RateLimitPartition.GetFixedWindowLimiter("client:" + (ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown"), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = perClient,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                }));
        });
        services.AddAuthorization();
        services.AddHttpContextAccessor();
        services.AddSingleton<IMcpConnectionStore, DeskConnectionStore>();
        services.AddSingleton<IMcpConsentOwner, DeskConsentOwner>();
        services.AddSingleton<AgentDesk>();
        services.AddSingleton<AgentReplyWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<AgentReplyWorker>());
        services.AddMcpServer(options =>
            {
                options.ServerInfo = new ModelContextProtocol.Protocol.Implementation { Name = "Agent Support", Version = BuildVersion() };
                options.ServerInstructions = DeskTools.Instructions;
            })
            // Stateless: any replica serves any request, and who is calling comes from the bearer on every request.
            .WithHttpTransport(t => t.Stateless = true)
            .WithTools<DeskTools>();
        return services;
    }

    private static string BuildVersion() =>
        typeof(McpDoor).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "0.1.0-dev";

    /// <summary>The door's middleware, before the engine's gates: issuer pinning, OpenIddict's endpoints, the /mcp gate.</summary>
    public static WebApplication UseMcpDoor(this WebApplication app)
    {
        app.UseMcpOAuth();
        app.UseAuthentication();
        app.UseRefusalReasons();
        app.UseMcpOAuthGate();
        app.UseAuthorization();
        return app;
    }

    public static WebApplication MapMcpDoor(this WebApplication app)
    {
        app.MapMcpOAuth();
        app.MapMcp("/mcp");
        return app;
    }

    /// <summary>
    /// The package's tables (its own script, run on every start: every statement IF NOT EXISTS), in their own schema, and
    /// the runtime's rights on them. Under a lock, so two replicas starting at once don't race the CREATEs.
    /// </summary>
    public static async Task EnsureSchemaAsync(string ownerConnectionString, CancellationToken cancellationToken = default)
    {
        await using var c = new NpgsqlConnection(ownerConnectionString);
        await c.OpenAsync(cancellationToken);
        await using var tx = await c.BeginTransactionAsync(cancellationToken);
        await Exec(c, tx, "SELECT pg_advisory_xact_lock(hashtext('support_oauth_schema'))", cancellationToken);
        await Exec(c, tx, $"CREATE SCHEMA IF NOT EXISTS {OAuthSchema}", cancellationToken);
        await Exec(c, tx, $"SET LOCAL search_path TO {OAuthSchema}", cancellationToken);
        await Exec(c, tx, McpOAuthSchema.ReadScript(), cancellationToken);
        await Exec(c, tx, $"GRANT USAGE ON SCHEMA {OAuthSchema} TO {SupportDatabaseConnection.RuntimeRole}", cancellationToken);
        foreach (var table in McpOAuthSchema.Tables)
            await Exec(c, tx, $"GRANT SELECT, INSERT, UPDATE, DELETE ON {OAuthSchema}.{table} TO {SupportDatabaseConnection.RuntimeRole}", cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }

    private static async Task Exec(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, c, tx) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The caller of an MCP request, from the principal the gate set; null when there is none.</summary>
    public static AgentCaller? Caller(ClaimsPrincipal? user) =>
        user?.FindFirst(ConnectionIdClaim)?.Value is { } c && Guid.TryParse(c, out var connectionId)
        && user.FindFirst(TenantIdClaim)?.Value is { } t && Guid.TryParse(t, out var tenantId)
        && user.FindFirst(IdentityIdClaim)?.Value is { } i && Guid.TryParse(i, out var identityId)
        && user.FindFirst(LevelClaim)?.Value is { } level && AgentLevels.IsLevel(level)
            ? new AgentCaller(connectionId, tenantId, user.FindFirst(TenantKeyClaim)?.Value ?? "", identityId, level,
                user.FindFirst(ReadsNotesClaim)?.Value == "true", user.FindFirst(AgentNameClaim)?.Value ?? "AI agent",
                user.FindFirst(LabelClaim)?.Value ?? "")
            : null;

    /// <summary>
    /// When /mcp refuses a bearer (401), say why in the challenge, so an agent can tell "the community revoked this
    /// connection" from "the token expired, refresh it". The gate decides; this only looks the token up afterwards.
    /// </summary>
    private static void UseRefusalReasons(this WebApplication app) => app.Use(async (ctx, next) =>
    {
        var header = ctx.Request.Headers.Authorization.ToString();
        if (ctx.Request.Path.StartsWithSegments("/mcp") && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var token = header["Bearer ".Length..].Trim();
            ctx.Response.OnStarting(async () =>
            {
                if (ctx.Response.StatusCode != StatusCodes.Status401Unauthorized) return;
                var why = await WhyAsync(ctx.RequestServices, token, ctx.RequestAborted);
                var challenge = ctx.Response.Headers.WWWAuthenticate.ToString();
                if (challenge.Length == 0 || challenge.Contains("error_description", StringComparison.Ordinal)) return;
                ctx.Response.Headers.WWWAuthenticate = challenge + $", error_description=\"{why}\"";
            });
        }
        await next();
    });

    private static async Task<string> WhyAsync(IServiceProvider services, string reference, CancellationToken ct)
    {
        const string unknown = "This access token isn't valid here. Connect again.";
        try
        {
            var tokens = services.GetRequiredService<IOpenIddictTokenManager>();
            var token = await tokens.FindByReferenceIdAsync(reference, ct);
            if (token is null) return unknown;
            if (await tokens.GetAuthorizationIdAsync(token, ct) is { } authorizationId)
            {
                switch (await services.GetRequiredService<SupportAgentStore>().RefusalAsync(authorizationId, ct))
                {
                    case "connection_revoked": return "connection revoked: the community revoked this connection. A manager connects it again.";
                    case "community_not_active": return "The community isn't active on this desk.";
                    case "connector_left": return "The person who connected this agent no longer manages the community. A manager connects it again.";
                }
            }
            if (await tokens.GetExpirationDateAsync(token, ct) is { } expires && expires <= DateTimeOffset.UtcNow)
                return "The access token expired. Refresh it with the refresh token.";
            if (await tokens.HasStatusAsync(token, OpenIddictConstants.Statuses.Revoked, ct))
                return "This access token was revoked. Connect again.";
            return unknown;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return unknown; // the reason is a courtesy: it never turns a 401 into a 500
        }
    }
}

/// <summary>
/// The community's connections behind OAuth grants: the consent page's choices (which community, a label), creating the
/// connection at Propose as its own identity, and resolving it on every /mcp call. Only a signed-in person who manages
/// the community mints one; no agent path writes here.
/// </summary>
public sealed class DeskConnectionStore(SupportAgentStore agents, SupportSessions sessions, SupportAccountStore accounts,
    SupportCommunityStore communities, IHttpContextAccessor http) : IMcpConnectionStore
{
    private static string H(string? s) => WebUtility.HtmlEncode(s ?? "");

    private static string DefaultLabel(McpConsentRequest request) => $"{request.ClientName} · {request.Now:yyyy-MM-dd}";

    /// <summary>The communities this account may connect an agent to: all of them for the instance's owner, else those it owns.</summary>
    internal static async Task<IReadOnlyList<CommunitySummary>> ManagedAsync(SupportAccountStore accounts, SupportCommunityStore communities,
        Guid accountId, CancellationToken ct)
    {
        if ((await accounts.InstanceAsync(ct)).OwnerAccountId == accountId) return await communities.ListAsync(ct);
        return [.. (await communities.ListForAccountAsync(accountId, ct)).Where(m => m.Role == "owner").Select(m => m.Community)];
    }

    public async ValueTask<string> RenderChoicesAsync(McpConsentRequest request, IFormCollection? form, CancellationToken ct)
    {
        var session = await sessions.AuthenticateAsync(http.HttpContext!, ct);
        var mine = session is null ? [] : await ManagedAsync(accounts, communities, session.AccountId, ct);
        if (mine.Count == 0) return "<p>You don't manage a community on this desk, so there's nothing to connect it to. A community's owner connects its AI.</p>";
        var picked = form?["community"].ToString();
        var options = string.Concat(mine.Select((c, i) =>
        {
            var on = picked is { Length: > 0 } ? picked == c.Key : i == 0;
            return $"<label class=\"check\"><input type=\"radio\" name=\"community\" value=\"{H(c.Key)}\"{(on ? " checked" : "")}> {H(c.Name)}</label>";
        }));
        var label = form is not null && form.ContainsKey("label") ? form["label"].ToString() : DefaultLabel(request);
        return $"""
            <fieldset><legend>Community</legend>{options}</fieldset>
            <label for="label">Label</label>
            <input id="label" name="label" maxlength="100" value="{H(label)}">
            <p class="muted">It starts at <strong>Propose</strong>: {H(AgentLevels.Means(AgentLevels.Propose))}</p>
            <p class="muted">Every message it writes carries an AI label, and people opening a ticket are told an AI the community chose may read it.</p>
            """;
    }

    public async ValueTask CreateAsync(McpConsentRequest request, McpOAuthGrant grant, string ownerId, IFormCollection form, CancellationToken ct)
    {
        if (!Guid.TryParse(ownerId, out var accountId) || form["community"].ToString() is not { Length: > 0 } key)
            throw new McpConsentRejectedException("Pick the community this connection is for.");
        var label = form["label"].ToString().Trim();
        if (label.Length > 100) throw new McpConsentRejectedException("Keep the label to 100 characters.");
        var community = (await ManagedAsync(accounts, communities, accountId, ct)).FirstOrDefault(c => c.Key == key)
                        ?? throw new McpConsentRejectedException("You can only connect a community you manage.");
        try
        {
            await agents.CreateConnectionAsync(community.TenantId, grant.ConnectionId, accountId, label.Length > 0 ? label : DefaultLabel(request),
                request.ClientName, grant.ClientId, grant.AuthorizationId, ct);
        }
        catch (SupportRefusalException refusal)
        {
            throw new McpConsentRejectedException(refusal.DatabaseCode == "tenant_not_active"
                ? "That community isn't active yet." : "You can only connect a community you manage.", refusal);
        }
    }

    public async ValueTask<ClaimsPrincipal?> ResolveAsync(McpOAuthGrant grant, CancellationToken ct)
    {
        var caller = await agents.ResolveAsync(grant.ConnectionId, grant.AuthorizationId, ct);
        return caller is null
            ? null
            : new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(McpDoor.ConnectionIdClaim, caller.ConnectionId.ToString()),
                new Claim(McpDoor.TenantIdClaim, caller.TenantId.ToString()),
                new Claim(McpDoor.TenantKeyClaim, caller.TenantKey),
                new Claim(McpDoor.IdentityIdClaim, caller.IdentityId.ToString()),
                new Claim(McpDoor.LevelClaim, caller.Level),
                new Claim(McpDoor.ReadsNotesClaim, caller.ReadsNotes ? "true" : "false"),
                new Claim(McpDoor.AgentNameClaim, caller.AgentName),
                new Claim(McpDoor.LabelClaim, caller.Label),
            ], "agentsupport-connection"));
    }
}

/// <summary>
/// Who may approve a connection on the consent page: a person signed in to this desk (the console's session), else a
/// redirect to sign-in that comes back here. Allow still needs the page's own unlock proof (the package's rule), so the
/// cookie alone never grants. Which communities they may connect is the connection store's choice list.
/// </summary>
public sealed class DeskConsentOwner(SupportSessions sessions) : IMcpConsentOwner
{
    public async ValueTask<McpOwnerCheck> CheckAsync(McpConsentRequest request, HttpContext context, IFormCollection? form, CancellationToken ct) =>
        await sessions.AuthenticateAsync(context, ct) is { } session
            ? McpOwnerCheck.Owner(session.AccountId.ToString())
            : McpOwnerCheck.SignIn("/sign-in?returnTo=" + Uri.EscapeDataString(LocalPart(request.ReturnUrl)));

    private static string LocalPart(string returnUrl) =>
        Uri.TryCreate(returnUrl, UriKind.Absolute, out var u) ? u.PathAndQuery : returnUrl;
}
