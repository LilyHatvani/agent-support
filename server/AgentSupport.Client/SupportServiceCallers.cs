namespace AgentSupport.Client;

/// <summary>
/// The service gate's vocabulary: the three Support-issued caller ids, the two headers every service
/// request carries, and the variable each caller's secret lives in. The secret is compared constant-time against the
/// named caller's own; any refusal is 401.
/// </summary>
public static class SupportServiceCallers
{
    public const string CallerHeader = "X-Helpdesk-Caller";
    public const string SecretHeader = "X-Helpdesk-Secret";

    /// <summary>The platform, the platform, the platform, the platform: filings, unread, summaries, merge, erasure.</summary>
    public const string Platform = "platform";

    /// <summary>The platform: the relay, the commands, the capture.</summary>
    public const string Bot = "bot";

    /// <summary>The migrator, only for the migration window.</summary>
    public const string Importer = "importer";

    public const string PlatformSecretVariable = "HELPDESK_PLATFORM_SECRET";
    public const string BotSecretVariable = "HELPDESK_BOT_SECRET";
    public const string ImporterSecretVariable = "HELPDESK_IMPORTER_SECRET";

    // The service routes' path prefix (under the internal prefix, on the service's private address) is not typed
    // here: a caller's HttpClient.BaseAddress carries it, ending in a slash: the origin in ServiceUrlVariable, then the
    // internal prefix, then "/" + ServiceRouteSegment + "/".

    /// <summary>
    /// The service's origin on the private network (scheme, host and port, no path), the one variable every platform
    /// caller reads. Never a public origin: the service routes are for callers inside the deployment, and an edge in
    /// front of a public origin may refuse a body as large as an imported file.
    /// </summary>
    public const string ServiceUrlVariable = "HELPDESK_API_URL";

    /// <summary>The service routes' segment under the internal prefix (the service's <c>HelpdeskServicePaths.ServicePrefix</c>).</summary>
    public const string ServiceRouteSegment = "helpdesk";

    /// <summary>
    /// The bot's Discord application id: on the service the relay's only claimant (its <c>BotRoutes.Variable</c>), on the
    /// migrator the application every legacy channel binding and Discord setting is filed under (the platform stores none).
    /// </summary>
    public const string BotApplicationIdVariable = "HELPDESK_BOT_APPLICATION_ID";
}

/// <summary>
/// The Discord <c>nonce</c> of a relayed message: the base64url of the delivery id's 16
/// bytes (RFC 4122 byte order), 22 characters, under Discord's 25-character cap. The same delivery always yields the
/// same nonce, so a lease-expiry re-send inside Discord's dedupe window returns the earlier message.
/// </summary>
public static class SupportDeliveryNonce
{
    public const int Length = 22;

    public static string For(Guid deliveryId)
    {
        Span<byte> bytes = stackalloc byte[16];
        if (!deliveryId.TryWriteBytes(bytes, bigEndian: true, out _))
            throw new InvalidOperationException("A Guid always writes 16 bytes.");
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
