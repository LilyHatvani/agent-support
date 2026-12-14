namespace AgentSupport.Api;

/// <summary>
/// The internal prefix, typed once in this host. The service routes under it are gated by the service's own
/// <see cref="Auth.ServiceGate"/> with per-caller secrets it issues; a test pins that every route this host maps under
/// the prefix carries the gate's metadata.
/// </summary>
public static class HelpdeskServicePaths
{
    /// <summary>The internal prefix the edge refuses on every host: private network only.</summary>
    public const string InternalPrefix = "/api/internal";

    /// <summary>The service routes, <c>{prefix}/tenants/{t}/…</c>.</summary>
    public const string ServicePrefix = InternalPrefix + "/helpdesk";

    /// <summary>The adapter's routes on the platform, under <c>SUPPORT_ADAPTER_URL</c>, ending in a slash.</summary>
    public const string AdapterPrefix = InternalPrefix + "/" + AgentSupport.Client.Wire.SupportAdapter.FamilySegment + "/";
}
