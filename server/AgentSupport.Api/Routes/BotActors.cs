using System.Globalization;
using AgentSupport.Api.Auth;
using AgentSupport.Api.Http;
using AgentSupport.Client.Wire;
using AgentSupport.Core.Authorization;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Standalone;
using AgentSupport.Core.Tenants;

namespace AgentSupport.Api.Routes;

/// <summary>
/// Who a bot request acts for, and which server it may speak about, in one place for every bot route.
/// <list type="bullet">
/// <item><b>The server:</b> on a community tenant, every Discord fact the bot sends must name the community's own server;
/// anything else is the uniform not-found, so a bot request about server A can never act in community B (the gate let the
/// bot reach B by its key; this is what ties the request to it).</item>
/// <item><b>The actor:</b> on a community tenant the actor is the Discord member the facts name (<c>discord.userId</c>):
/// their account is found or made (<c>fn_support_account_for_discord</c>), their identity is the community's issuer's
/// subject for that account, and what the bot saw of them is recorded as their member facts, which the console's staff
/// rule reads (D-12). A body's <c>actorSub</c> is refused there: nothing the caller names becomes the actor. On the
/// integrated tenant the actor stays the platform's subject (<c>actorSub</c>), as before.</item>
/// </list>
/// </summary>
public sealed class BotActors(ISupportIdentityStore identities, SupportAccountStore accounts, SupportCommunityStore communities)
{
    /// <summary>The facts as the staff rule reads them, after checking they speak about this tenant's server.</summary>
    public static DiscordStaffFacts Facts(ServiceContext service, DiscordActorFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        RequireServer(service, facts.GuildId);
        return new DiscordStaffFacts(facts.GuildId, facts.IsAdministrator, facts.RoleIds.ToArray());
    }

    /// <summary>Not found unless <paramref name="guildId"/> is the community's own server (any server on the integrated tenant).</summary>
    public static void RequireServer(ServiceContext service, ulong guildId)
    {
        if (service.Tenant.Kind == SupportTenantKind.Community && service.Tenant.GuildId != guildId) throw ApiRefusalException.NotFound();
    }

    /// <summary>The acting identity (made when first seen); on a community, the member, with their facts recorded.</summary>
    public async Task<Guid> ActorAsync(ServiceContext service, string? actorSub, DiscordActorFacts discord, CancellationToken cancellationToken)
    {
        var facts = Facts(service, discord);
        if (service.Tenant.Kind != SupportTenantKind.Community)
            return await ServiceBodies.IdentityAsync(service, identities, actorSub ?? "", cancellationToken);
        if (!string.IsNullOrEmpty(actorSub)) throw new BadBodyException("A community's actor is the Discord member in 'discord.userId'; 'actorSub' is not taken.");
        if (discord.UserId is not { } user || !IsSnowflake(user)) throw new BadBodyException("'discord.userId' is required on a community.");
        return await MemberAsync(service, user, discord.DisplayName, facts, cancellationToken);
    }

    /// <summary>
    /// A community member the bot met (an actor, an assignee): their account (made when new), their identity in the
    /// community, and, when given, what the bot saw of them in the server.
    /// </summary>
    public async Task<Guid> MemberAsync(ServiceContext service, ulong userId, string? displayName, DiscordStaffFacts? facts, CancellationToken cancellationToken)
    {
        if (service.Tenant.Kind != SupportTenantKind.Community) throw ApiRefusalException.NotFound();
        var name = Name(displayName);
        var account = await accounts.AccountForDiscordAsync(userId, name, cancellationToken);
        if (facts is not null)
            await communities.SetFactsAsync(service.Tenant.Id, account, facts.IsAdministrator, facts.RoleIds.Take(250).ToArray(), cancellationToken);
        var issuer = service.Tenant.IdentityIssuer ?? throw new InvalidOperationException("A community tenant has its issuer from the moment it is made.");
        return await identities.EnsureAsync(service.Tenant.Id, issuer, account.ToString("D"), name, cancellationToken);
    }

    /// <summary>A display name as the schema takes it: trimmed, one line, at most 100 characters; null when empty.</summary>
    public static string? Name(string? displayName)
    {
        var name = displayName?.ReplaceLineEndings(" ").Trim();
        return string.IsNullOrEmpty(name) ? null : name.Length <= 100 ? name : name[..100];
    }

    public static bool IsSnowflake(ulong id) => id is > 0 and <= long.MaxValue;

    public static string Id(ulong id) => id.ToString(CultureInfo.InvariantCulture);
}
