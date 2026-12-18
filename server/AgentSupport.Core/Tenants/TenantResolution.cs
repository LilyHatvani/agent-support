using AgentSupport.Core.Persistence;

namespace AgentSupport.Core.Tenants;

/// <summary>Which tenant a request acts in, or the uniform not-found (404, never 403, no existence oracle).</summary>
public abstract record TenantResolution
{
    private TenantResolution() { }

    public sealed record Resolved(SupportTenant Tenant) : TenantResolution;

    /// <summary>No tenant for this caller under this key. Answered exactly like a missing ticket.</summary>
    public sealed record NotFound : TenantResolution
    {
        public static NotFound Instance { get; } = new();
    }
}

/// <summary>
/// The tenant rule of. <b>The tenant comes from the issuer, never from the request:</b> an identity whose token
/// issuer equals a tenant's <c>identity_issuer</c> may act only in that tenant, and the route's <c>{tenantKey}</c> must
/// be that tenant's key, else not-found. No client field (tenant id, user id, role, <c>isStaff</c>) is an input here.
/// </summary>
public static class TenantResolver
{
    /// <summary>
    /// A person's tenant: <paramref name="tenantOfIssuer"/> is the tenant the store found for the token's issuer
    /// (<c>ISupportTenantStore.GetByIssuerAsync</c>), or null when none is bound to it.
    /// </summary>
    public static TenantResolution ForPerson(string tokenIssuer, string routeTenantKey, SupportTenant? tenantOfIssuer)
    {
        if (string.IsNullOrEmpty(tokenIssuer) || string.IsNullOrEmpty(routeTenantKey) || tenantOfIssuer is null)
            return TenantResolution.NotFound.Instance;

        // The store matched on the issuer; hold it to that here too, so a store that answered loosely (a NULL issuer,
        // a case-folded match) can never hand a person a tenant their issuer isn't bound to.
        if (tenantOfIssuer.IdentityIssuer is null
            || !string.Equals(tenantOfIssuer.IdentityIssuer, tokenIssuer, StringComparison.Ordinal))
            return TenantResolution.NotFound.Instance;

        return string.Equals(tenantOfIssuer.Key, routeTenantKey, StringComparison.Ordinal)
            ? new TenantResolution.Resolved(tenantOfIssuer)
            : TenantResolution.NotFound.Instance;
    }

    /// <summary>
    /// A platform service caller's tenant: <paramref name="tenantOfKey"/> is the tenant the store found under the
    /// route's key. The platform's callers act for it, so they reach the integrated tenant and nothing else: any
    /// other key answers not-found, as it does for a platform person.
    /// </summary>
    public static TenantResolution ForServiceCaller(string routeTenantKey, SupportTenant? tenantOfKey)
    {
        if (string.IsNullOrEmpty(routeTenantKey) || tenantOfKey is null)
            return TenantResolution.NotFound.Instance;

        return tenantOfKey.Kind == SupportTenantKind.Integrated
               && string.Equals(tenantOfKey.Key, routeTenantKey, StringComparison.Ordinal)
            ? new TenantResolution.Resolved(tenantOfKey)
            : TenantResolution.NotFound.Instance;
    }

    /// <summary>
    /// <see cref="ForServiceCaller(string, SupportTenant?)"/> for a named caller: the bot (<see cref="Authorization.ServiceCallers.ReachesCommunities"/>)
    /// also reaches a community tenant by its key, since it is that community's own bot; every other caller reaches the
    /// integrated tenant alone. Which server a bot request may speak for is each route's check (the request's server must
    /// be the community's).
    /// </summary>
    public static TenantResolution ForServiceCaller(string callerId, string routeTenantKey, SupportTenant? tenantOfKey)
    {
        if (string.IsNullOrEmpty(routeTenantKey) || tenantOfKey is null || !string.Equals(tenantOfKey.Key, routeTenantKey, StringComparison.Ordinal))
            return TenantResolution.NotFound.Instance;
        return tenantOfKey.Kind == SupportTenantKind.Integrated
               || (tenantOfKey.Kind == SupportTenantKind.Community && Authorization.ServiceCallers.ReachesCommunities(callerId))
            ? new TenantResolution.Resolved(tenantOfKey)
            : TenantResolution.NotFound.Instance;
    }

    /// <summary><see cref="ForServiceCaller(string, string, SupportTenant?)"/> over the store.</summary>
    public static async Task<TenantResolution> ForServiceCallerAsync(
        ISupportTenantStore tenants, string callerId, string routeTenantKey, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tenants);
        if (string.IsNullOrEmpty(routeTenantKey)) return TenantResolution.NotFound.Instance;
        var tenant = await tenants.GetByKeyAsync(routeTenantKey, cancellationToken);
        return ForServiceCaller(callerId, routeTenantKey, tenant);
    }

    /// <summary><see cref="ForPerson(string, string, SupportTenant?)"/> over the store.</summary>
    public static async Task<TenantResolution> ForPersonAsync(
        ISupportTenantStore tenants, string tokenIssuer, string routeTenantKey, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tenants);
        if (string.IsNullOrEmpty(tokenIssuer)) return TenantResolution.NotFound.Instance;
        var tenant = await tenants.GetByIssuerAsync(tokenIssuer, cancellationToken);
        return ForPerson(tokenIssuer, routeTenantKey, tenant);
    }

    /// <summary><see cref="ForServiceCaller(string, SupportTenant?)"/> over the store.</summary>
    public static async Task<TenantResolution> ForServiceCallerAsync(
        ISupportTenantStore tenants, string routeTenantKey, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tenants);
        if (string.IsNullOrEmpty(routeTenantKey)) return TenantResolution.NotFound.Instance;
        var tenant = await tenants.GetByKeyAsync(routeTenantKey, cancellationToken);
        return ForServiceCaller(routeTenantKey, tenant);
    }
}
