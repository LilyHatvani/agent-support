using System.Globalization;
using AgentSupport.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace AgentSupport.Discord;

/// <summary>
/// The bot's settings, all configuration (nothing is built in): the service it talks to, its caller secret, its Discord
/// application and token. Missing any, the bot doesn't connect; it stays up and healthy and says what is missing.
/// </summary>
public sealed class TicketBotSettings
{
    public const string ApiUrlVariable = SupportServiceCallers.ServiceUrlVariable;               // HELPDESK_API_URL
    public const string SecretVariable = SupportServiceCallers.BotSecretVariable;                // HELPDESK_BOT_SECRET
    public const string ApplicationIdVariable = SupportServiceCallers.BotApplicationIdVariable;  // HELPDESK_BOT_APPLICATION_ID
    public const string TokenVariable = "HELPDESK_BOT_TOKEN";
    public const string CommandGuildVariable = "HELPDESK_BOT_COMMAND_GUILD_ID";
    public const string DiscordApiVariable = "HELPDESK_DISCORD_API_URL";
    public const string GatewayHostVariable = "HELPDESK_DISCORD_GATEWAY_URL";

    public Uri? ApiUrl { get; }
    public string? Secret { get; }
    public ulong? ApplicationId { get; }
    public string? Token { get; }
    public ulong? CommandGuildId { get; }
    public Uri DiscordApi { get; }
    public string? GatewayHost { get; }

    public TicketBotSettings(IConfiguration configuration)
    {
        ApiUrl = Uri.TryCreate(configuration[ApiUrlVariable]?.Trim(), UriKind.Absolute, out var api) && api.Scheme is "http" or "https" ? api : null;
        Secret = configuration[SecretVariable] is { Length: >= 32 } secret ? secret : null;
        ApplicationId = Snowflake(configuration[ApplicationIdVariable]);
        Token = configuration[TokenVariable] is { Length: > 0 } token ? token.Trim() : null;
        CommandGuildId = Snowflake(configuration[CommandGuildVariable]);
        DiscordApi = Uri.TryCreate(configuration[DiscordApiVariable]?.Trim(), UriKind.Absolute, out var discord)
            ? new Uri(discord.ToString().TrimEnd('/') + "/")
            : new Uri(DiscordRest.DefaultApiBase);
        GatewayHost = configuration[GatewayHostVariable] is { Length: > 0 } gateway ? gateway.Trim() : null;
    }

    /// <summary>What's missing, in the operator's words; empty when the bot can run.</summary>
    public IReadOnlyList<string> Missing()
    {
        var missing = new List<string>();
        if (ApiUrl is null) missing.Add($"{ApiUrlVariable} (the service's private address)");
        if (Secret is null) missing.Add($"{SecretVariable} (32+ characters, the same value as the service's)");
        if (ApplicationId is null) missing.Add($"{ApplicationIdVariable} (your Discord application's id)");
        if (Token is null) missing.Add($"{TokenVariable} (your Discord bot's token)");
        return missing;
    }

    private static ulong? Snowflake(string? text) =>
        ulong.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id is > 0 and <= long.MaxValue ? id : null;
}

/// <summary>
/// The bot process (<c>AGENT_SUPPORT_ROLE=bot</c>): the gateway session, the relay every two seconds, and a status heartbeat
/// every ten minutes. Without its settings it logs what's missing and waits; the web desk never depends on it.
/// </summary>
public sealed class TicketBotHost(TicketBotSettings settings, IBotLog log) : BackgroundService
{
    public static readonly TimeSpan RelayEvery = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan HeartbeatEvery = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (settings.Missing() is { Count: > 0 } missing)
        {
            log.Warning("The ticket bot isn't connecting: set " + string.Join(", ", missing) + ". The web desk works without it.");
            return;
        }
        var support = HttpSupportServiceClient.ForCommunityBot(new HttpClient(HttpSupportServiceClient.CreateHttpHandler())
        {
            BaseAddress = new Uri(settings.ApiUrl!.GetLeftPart(UriPartial.Authority) + "/api/internal/helpdesk/"),
            Timeout = TimeSpan.FromSeconds(30),
        }, settings.Secret!);
        var discord = new DiscordRest(
            new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { BaseAddress = settings.DiscordApi, Timeout = TimeSpan.FromSeconds(15) },
            new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = true }) { Timeout = TimeSpan.FromSeconds(60) },
            settings.Token!);
        var options = new TicketBotOptions { ApplicationId = settings.ApplicationId!.Value, CommandGuildId = settings.CommandGuildId };
        var bot = new TicketBot(discord, support, options, log);
        await using var gateway = new DiscordNetGateway(bot, options, settings.Token!, log, settings.GatewayHost);
        await gateway.StartAsync(stoppingToken);

        var nextHeartbeat = DateTimeOffset.UtcNow + HeartbeatEvery;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                while (await bot.RelayOnceAsync(stoppingToken) > 0)
                {
                    // Drain what's waiting before sleeping.
                }
                if (DateTimeOffset.UtcNow >= nextHeartbeat)
                {
                    await bot.HeartbeatAsync(stoppingToken);
                    nextHeartbeat = DateTimeOffset.UtcNow + HeartbeatEvery;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.Error("The ticket bot's relay pass failed; it tries again.", ex);
            }
            try
            {
                await Task.Delay(RelayEvery, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
