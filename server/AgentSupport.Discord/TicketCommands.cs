using System.Globalization;
using System.Text.Json.Nodes;

namespace AgentSupport.Discord;

/// <summary>
/// The bot's slash commands, as Discord registers them: <c>/ticket</c> (open, close, reopen, assign, status, note, info,
/// list), <c>/ticket-panel</c>, and <c>/ticket-setup</c> (config, and category add / remove / list). Who may run what is the
/// service's to decide (the staff rule, D-12): <c>/ticket-panel</c> and <c>/ticket-setup</c> are shown to Administrators by
/// default, which a server changes in its own Integrations settings.
/// </summary>
public static class TicketCommands
{
    public const string Ticket = "ticket";
    public const string Panel = "ticket-panel";
    public const string Setup = "ticket-setup";

    // Option types: 1 subcommand, 2 group, 3 string, 4 integer, 6 user, 7 channel, 8 role.
    private const int SubcommandType = 1, GroupType = 2, StringType = 3, IntegerType = 4, UserType = 6, ChannelType = 7, RoleType = 8;

    public static readonly IReadOnlyList<(string Value, string Name)> Statuses =
    [
        ("open", "Open"), ("in_progress", "In progress"), ("waiting", "Waiting"), ("resolved", "Resolved"), ("closed", "Closed"),
    ];

    public static JsonArray All() =>
    [
        new JsonObject
        {
            ["name"] = Ticket,
            ["description"] = "Open and work support tickets",
            ["contexts"] = new JsonArray(0),
            ["options"] = new JsonArray(
                Sub("open", "Open a ticket",
                    Str("subject", "What it's about", required: true, min: 3, max: 200),
                    Str("message", "Tell us more (optional)", max: 2000),
                    Str("category", "The category's name (optional)", max: 100)),
                Sub("close", "Close this ticket", Str("reason", "Why (optional)", max: 1000)),
                Sub("reopen", "Reopen a closed ticket (staff)",
                    Int("number", "The ticket's number", required: true, min: 1), Str("reason", "Why (optional)", max: 1000)),
                Sub("assign", "Assign this ticket (staff)", Option(UserType, "user", "Who works it", required: true)),
                Sub("status", "Set this ticket's status (staff)", Str("status", "The new status", required: true, choices: Statuses)),
                Sub("note", "Add an internal note only staff see (staff)", Str("message", "The note", required: true, max: 2000)),
                Sub("info", "Show this ticket"),
                Sub("list", "List tickets: yours, or all for staff", Str("status", "Only this status", choices: Statuses))),
        },
        new JsonObject
        {
            ["name"] = Panel,
            ["description"] = "Post the ticket panel in this channel",
            ["contexts"] = new JsonArray(0),
            ["default_member_permissions"] = DiscordPermissions.Administrator.ToString(CultureInfo.InvariantCulture),
            ["options"] = new JsonArray(
                Str("title", "The panel's title", max: 200),
                Str("description", "The panel's text", max: 2000),
                Str("button-label", "The button's label", max: 80)),
        },
        new JsonObject
        {
            ["name"] = Setup,
            ["description"] = "Set up tickets on this server",
            ["contexts"] = new JsonArray(0),
            ["default_member_permissions"] = DiscordPermissions.Administrator.ToString(CultureInfo.InvariantCulture),
            ["options"] = new JsonArray(
                Sub("config", "Connect this server, and set where tickets go and who works them",
                    Option(ChannelType, "ticket-category", "The channel category ticket channels go in", channelTypes: [DiscordChannelTypes.GuildCategory]),
                    Option(ChannelType, "log-channel", "Where opened and closed tickets are logged, with transcripts", channelTypes: [DiscordChannelTypes.GuildText]),
                    Option(RoleType, "support-role", "Members with this role work tickets"),
                    Option(RoleType, "admin-role", "Members with this role work tickets and manage ticket channels"),
                    Int("max-open", "Open tickets per person (0 is no cap)", min: 0, max: 100),
                    Str("welcome-message", "The first line of each new ticket", max: 2000),
                    Str("mode", "A private channel or a private thread per ticket",
                        choices: [("channel", "A private channel"), ("thread", "A private thread")])),
                new JsonObject
                {
                    ["type"] = GroupType,
                    ["name"] = "category",
                    ["description"] = "Ticket categories",
                    ["options"] = new JsonArray(
                        Sub("add", "Add a category",
                            Str("name", "Its name", required: true, max: 100),
                            Str("description", "What it's for", max: 200),
                            Str("emoji", "An emoji", max: 32)),
                        Sub("remove", "Stop offering a category", Str("name", "Its name", required: true, max: 100)),
                        Sub("list", "List the categories")),
                }),
        },
    ];

    private static JsonObject Sub(string name, string description, params JsonObject[] options)
    {
        var o = new JsonObject { ["type"] = SubcommandType, ["name"] = name, ["description"] = description };
        if (options.Length > 0) o["options"] = new JsonArray(options.Cast<JsonNode>().ToArray());
        return o;
    }

    private static JsonObject Str(string name, string description, bool required = false, int? min = null, int? max = null,
        IReadOnlyList<(string Value, string Name)>? choices = null)
    {
        var o = Option(StringType, name, description, required);
        if (min is { } mn) o["min_length"] = mn;
        if (max is { } mx) o["max_length"] = mx;
        if (choices is not null) o["choices"] = new JsonArray(choices.Select(c => (JsonNode)new JsonObject { ["name"] = c.Name, ["value"] = c.Value }).ToArray());
        return o;
    }

    private static JsonObject Int(string name, string description, bool required = false, int? min = null, int? max = null)
    {
        var o = Option(IntegerType, name, description, required);
        if (min is { } mn) o["min_value"] = mn;
        if (max is { } mx) o["max_value"] = mx;
        return o;
    }

    private static JsonObject Option(int type, string name, string description, bool required = false, int[]? channelTypes = null)
    {
        var o = new JsonObject { ["type"] = type, ["name"] = name, ["description"] = description, ["required"] = required };
        if (channelTypes is not null) o["channel_types"] = new JsonArray(channelTypes.Select(t => (JsonNode)t).ToArray());
        return o;
    }
}
