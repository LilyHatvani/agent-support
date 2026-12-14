namespace AgentSupport.Core.Authorization;

/// <summary>Who is calling. Only what a validated credential established is in here, never a client-supplied field.</summary>
public abstract record SupportCaller
{
    private SupportCaller() { }

    /// <summary>
    /// A person with a validated <c>support</c> token: its issuer, the identity the service found or created for
    /// <c>(iss, sub)</c>, and its <c>iat</c> (a write needs it within <see cref="SupportAuthorizer.WriteFreshness"/>).
    /// </summary>
    public sealed record Person(string Issuer, string Subject, Guid IdentityId, DateTimeOffset IssuedAt) : SupportCaller;

    /// <summary>
    /// A platform service caller that passed the secret gate as <paramref name="CallerId"/>. It may assert a person
    /// (<paramref name="ActorSub"/>) on the integrated tenant only. <paramref name="DiscordFacts"/> is the one trusted
    /// service claim: the Discord facts <c>bot</c> observed for the actor, honoured only from that caller and only
    /// on its Discord routes.
    /// </summary>
    public sealed record Service(string CallerId, string? ActorSub = null, DiscordStaffFacts? DiscordFacts = null) : SupportCaller;
}

/// <summary>What the bot saw of a Discord member in one guild: the Administrator permission and their role ids.</summary>
public sealed record DiscordStaffFacts(ulong GuildId, bool IsAdministrator, IReadOnlyCollection<ulong> RoleIds);

/// <summary>A server's configured staff roles (<c>support_discord_settings.admin_role_id</c> / <c>support_role_id</c>).</summary>
public sealed record DiscordStaffRoles(ulong GuildId, ulong? AdminRoleId, ulong? SupportRoleId);

/// <summary>
/// On the Discord transport, staff are the server's Administrator permission or the support / admin role configured for
/// that server (D-12). On the integrated tenant the web inbox stays its adapter's; on a community tenant this same rule,
/// over the member facts the bot reported, IS the web desk's staff rule (<c>CommunityCapabilities</c>): so who may change
/// the staff roles, from the console or from Discord, is guarded and logged.
/// </summary>
public static class DiscordStaffRule
{
    /// <summary>
    /// Whether <paramref name="facts"/> make their member staff in the guild <paramref name="roles"/> configures. Facts
    /// from another guild than the settings' never count; with no settings for the guild, only Administrator does.
    /// </summary>
    public static bool IsStaff(DiscordStaffFacts facts, DiscordStaffRoles? roles)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (roles is not null && roles.GuildId != facts.GuildId) return false;
        if (facts.IsAdministrator) return true;
        if (roles is null) return false;
        return (roles.SupportRoleId is { } support && facts.RoleIds.Contains(support))
               || (roles.AdminRoleId is { } admin && facts.RoleIds.Contains(admin));
    }
}
