namespace AgentSupport.Core.Authorization;

/// <summary>Every service route under <c>/api/internal/helpdesk/tenants/{t}/</c>.</summary>
public enum ServiceRoute
{
    // platform
    Filings,
    PersonUnread,
    PersonTickets,
    Summary,
    TicketList,
    TicketsCreatedSince,
    IdentityMerge,
    ErasureCreate,
    ErasureGet,
    PlatformTicketStatus,

    // bot: the relay
    DeliveryClaim,
    DeliveryFile,
    DeliveryDelivered,
    DeliveryFailed,
    DeliveryDeferred,

    // bot: the commands
    DiscordTicketOpen,
    DiscordTicketList,
    DiscordChannelInfo,
    DiscordTicketAction,
    DiscordCategoryList,
    DiscordCategoryCreate,
    DiscordCategoryDeactivate,
    DiscordSettingsGet,
    DiscordSettingsPut,

    // bot: capture
    DiscordMessageCapture,
    DiscordAttachmentCapture,
    DiscordChannelDestroyed,

    // importer
    IngestBatch,
    IngestAttachment,
    IngestCheckpoint,
    Activate,
}

/// <summary>How a route meets the tenant's state.</summary>
public enum ServiceRouteClass
{
    /// <summary>A read: refused while provisioning (409 <c>tenant_provisioning</c>), served when active or suspended.</summary>
    Read,

    /// <summary>A write: active only (409 <c>tenant_not_active</c> otherwise).</summary>
    Write,

    /// <summary>The migrator's ingest: provisioning only (409 <c>tenant_active</c> once active).</summary>
    Ingest,

    /// <summary>Served in every state: the migrator's checkpoint, and erasure (a person's deletion never waits on a state).</summary>
    Always,
}

/// <summary>The three the platform service callers and the fixed route set each holds.</summary>
public static class ServiceCallers
{
    public const string Platform = "platform";
    public const string Bot = "bot";
    public const string Importer = "importer";

    private static readonly IReadOnlyDictionary<string, IReadOnlySet<ServiceRoute>> Routes =
        new Dictionary<string, IReadOnlySet<ServiceRoute>>(StringComparer.Ordinal)
        {
            [Platform] = new HashSet<ServiceRoute>
            {
                ServiceRoute.Filings, ServiceRoute.PersonUnread, ServiceRoute.PersonTickets, ServiceRoute.Summary,
                ServiceRoute.TicketList, ServiceRoute.TicketsCreatedSince, ServiceRoute.IdentityMerge,
                ServiceRoute.ErasureCreate, ServiceRoute.ErasureGet, ServiceRoute.PlatformTicketStatus,
            },
            [Bot] = new HashSet<ServiceRoute>
            {
                ServiceRoute.DeliveryClaim, ServiceRoute.DeliveryFile, ServiceRoute.DeliveryDelivered, ServiceRoute.DeliveryFailed,
                ServiceRoute.DeliveryDeferred,
                ServiceRoute.DiscordTicketOpen, ServiceRoute.DiscordTicketList, ServiceRoute.DiscordChannelInfo,
                ServiceRoute.DiscordTicketAction, ServiceRoute.DiscordCategoryList, ServiceRoute.DiscordCategoryCreate,
                ServiceRoute.DiscordCategoryDeactivate, ServiceRoute.DiscordSettingsGet, ServiceRoute.DiscordSettingsPut,
                ServiceRoute.DiscordMessageCapture, ServiceRoute.DiscordAttachmentCapture, ServiceRoute.DiscordChannelDestroyed,
            },
            [Importer] = new HashSet<ServiceRoute>
            {
                ServiceRoute.IngestBatch, ServiceRoute.IngestAttachment, ServiceRoute.IngestCheckpoint, ServiceRoute.Activate,
            },
        };

    /// <summary>
    /// The bot routes on which its Discord facts are a trusted claim (Discord staff authority): the commands
    /// and the capture. The relay routes carry no actor at all. test excepts exactly this caller and this set.
    /// </summary>
    public static IReadOnlySet<ServiceRoute> DiscordFactRoutes { get; } = new HashSet<ServiceRoute>
    {
        ServiceRoute.DiscordTicketOpen, ServiceRoute.DiscordTicketList, ServiceRoute.DiscordChannelInfo,
        ServiceRoute.DiscordTicketAction, ServiceRoute.DiscordCategoryList, ServiceRoute.DiscordCategoryCreate,
        ServiceRoute.DiscordCategoryDeactivate, ServiceRoute.DiscordSettingsGet, ServiceRoute.DiscordSettingsPut,
        ServiceRoute.DiscordMessageCapture, ServiceRoute.DiscordAttachmentCapture, ServiceRoute.DiscordChannelDestroyed,
    };

    public static IReadOnlyCollection<string> All => [.. Routes.Keys];

    public static bool Holds(string callerId, ServiceRoute route) =>
        Routes.TryGetValue(callerId, out var routes) && routes.Contains(route);

    public static IReadOnlySet<ServiceRoute> RoutesOf(string callerId) =>
        Routes.TryGetValue(callerId, out var routes) ? routes : new HashSet<ServiceRoute>();

    public static ServiceRouteClass ClassOf(ServiceRoute route) => route switch
    {
        ServiceRoute.PersonUnread or ServiceRoute.PersonTickets or ServiceRoute.Summary or ServiceRoute.TicketList
            or ServiceRoute.TicketsCreatedSince or ServiceRoute.PlatformTicketStatus or ServiceRoute.DeliveryFile or ServiceRoute.DiscordTicketList
            or ServiceRoute.DiscordChannelInfo or ServiceRoute.DiscordCategoryList or ServiceRoute.DiscordSettingsGet
            => ServiceRouteClass.Read,
        ServiceRoute.IngestBatch or ServiceRoute.IngestAttachment or ServiceRoute.Activate => ServiceRouteClass.Ingest,
        ServiceRoute.IngestCheckpoint or ServiceRoute.ErasureCreate or ServiceRoute.ErasureGet => ServiceRouteClass.Always,
        _ => ServiceRouteClass.Write,
    };
}
