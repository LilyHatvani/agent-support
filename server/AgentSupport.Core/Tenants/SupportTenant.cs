namespace AgentSupport.Core.Tenants;

/// <summary><c>support_tenants.kind</c>.</summary>
public enum SupportTenantKind
{
    /// <summary>The one guild-less tenant whose people and capabilities come from the adapter (its key is configured).</summary>
    Integrated,

    /// <summary>A Discord community's tenant, one per server.</summary>
    Community,
}

/// <summary><c>support_tenants.state</c>.</summary>
public enum SupportTenantState
{
    /// <summary>Ingest only: every requester, staff, bot and intake write is refused, and every person read too.</summary>
    Provisioning,

    /// <summary>Serving. Ingest is refused.</summary>
    Active,

    /// <summary>Writes refused; reads and erasure keep running.</summary>
    Suspended,
}

/// <summary><c>support_tenants.capability_source</c>: where a staff member's capabilities come from.</summary>
public enum SupportCapabilitySource
{
    /// <summary>Asked live of the adapter (<c>capabilities</c>). The integrated tenant's only source.</summary>
    Adapter,

    /// <summary>The tenant's own member table (community tenants).</summary>
    Members,
}

/// <summary>One <c>support_tenants</c> row, as <c>support.vw_support_tenants</c> reads it.</summary>
public sealed record SupportTenant
{
    public required Guid Id { get; init; }

    /// <summary>The route's <c>{t}</c>.</summary>
    public required string Key { get; init; }

    public required SupportTenantKind Kind { get; init; }

    /// <summary>NULL exactly for the integrated tenant (the table's CHECK).</summary>
    public ulong? GuildId { get; init; }

    public required SupportTenantState State { get; init; }

    /// <summary>FALSE for the integrated tenant (the table's CHECK), so no discovery view or install count lists it.</summary>
    public required bool Discoverable { get; init; }

    /// <summary>The token issuer whose identities act in this tenant; NULL until the service sets it at startup.</summary>
    public string? IdentityIssuer { get; init; }

    public required SupportCapabilitySource CapabilitySource { get; init; }

    /// <summary>The per-file ceiling (50 MB on the integrated tenant).</summary>
    public required long AttachmentCeilingBytes { get; init; }
}
