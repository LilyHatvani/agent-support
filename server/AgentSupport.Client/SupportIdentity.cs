namespace AgentSupport.Client;

/// <summary>
/// Who an integrated tenant's people are: the trusted issuer whose sign-in tokens the service accepts
/// (<c>support_tenants.identity_issuer</c>, the token's <c>iss</c>), and the integrated tenant's key, the <c>{t}</c> a
/// platform caller's routes carry. Both are configuration, never constants: the service, the platform that mints the
/// tokens and any importer read the same two variables, so a mismatch can't orphan a person's tickets from them.
/// </summary>
public static class SupportIdentity
{
    /// <summary>The trusted issuer (an absolute URL). Unset: no sign-in token is accepted from anyone.</summary>
    public const string IssuerVariable = "SUPPORT_TOKEN_ISSUER";

    /// <summary>The integrated tenant's key. Unset: the instance has no integrated tenant.</summary>
    public const string TenantKeyVariable = "SUPPORT_INTEGRATED_TENANT_KEY";

    /// <summary>The trusted issuer in force: <see cref="IssuerVariable"/> trimmed, or null when it isn't set.</summary>
    /// <param name="read">Reads one configuration value (an environment variable).</param>
    public static string? ResolveIssuer(Func<string, string?> read) => Read(read, IssuerVariable);

    /// <summary>The integrated tenant's key: <see cref="TenantKeyVariable"/> trimmed, or null when it isn't set.</summary>
    public static string? ResolveTenantKey(Func<string, string?> read) => Read(read, TenantKeyVariable);

    private static string? Read(Func<string, string?> read, string name)
    {
        ArgumentNullException.ThrowIfNull(read);
        var configured = read(name)?.Trim();
        return string.IsNullOrEmpty(configured) ? null : configured;
    }
}
