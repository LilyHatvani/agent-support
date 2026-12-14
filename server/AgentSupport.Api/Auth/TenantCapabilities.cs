using AgentSupport.Api.Routes;
using AgentSupport.Core.Authorization;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Standalone;
using AgentSupport.Core.Tenants;

namespace AgentSupport.Api.Auth;

/// <summary>
/// A staff member's capabilities in one tenant, from that tenant's source: the adapter for the integrated tenant (its 30 s
/// read cache, keyed by subject, belongs to that one tenant), the community's own members for a community tenant, read
/// fresh per (tenant, account) on every call, so an answer one community gave is never reused for another.
/// </summary>
public sealed class TenantCapabilities(
    StaffCapabilityResolver adapter,
    SupportCommunityStore communities,
    SupportAccountStore accounts,
    ISupportTransportStore transport,
    BotApplicationSetting bot)
{
    public async Task<CapabilityLookup> GetAsync(SupportTenant tenant, string subject, AccessKind access, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        if (tenant.CapabilitySource == SupportCapabilitySource.Adapter) return await adapter.GetAsync(subject, access, cancellationToken);
        return new CapabilityLookup.Fresh(await CommunityAsync(tenant, subject, cancellationToken));
    }

    /// <summary>A community tenant's answer for <paramref name="subject"/> (an account id); nothing for anything else.</summary>
    public async Task<CapabilitySnapshot> CommunityAsync(SupportTenant tenant, string subject, CancellationToken cancellationToken)
    {
        if (tenant.Kind != SupportTenantKind.Community || tenant.GuildId is not { } guild || !Guid.TryParseExact(subject, "D", out var account))
            return CommunityCapabilities.For(null, 0, null, isInstanceOwner: false);
        var member = await communities.MemberAsync(tenant.Id, account, cancellationToken);
        var owner = (await accounts.InstanceAsync(cancellationToken)).OwnerAccountId == account;
        var roles = await RolesAsync(tenant, cancellationToken);
        return CommunityCapabilities.For(member, guild, roles, owner);
    }

    /// <summary>The server's configured staff roles (the bot's settings for this server), when the bot's application is set.</summary>
    public async Task<DiscordStaffRoles?> RolesAsync(SupportTenant tenant, CancellationToken cancellationToken) =>
        bot.Id is { } app && tenant.GuildId is { } guild
            ? (await transport.GetSettingsAsync(tenant.Id, app, guild, cancellationToken))?.StaffRoles
            : null;
}
