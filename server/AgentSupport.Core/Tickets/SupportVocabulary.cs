namespace AgentSupport.Core.Tickets;

/// <summary><c>support_tickets.status</c>: today's vocabulary exactly (<c>22_tables_tickets.sql</c> chk_ticket_status).</summary>
public enum TicketStatus
{
    Open,
    InProgress,
    Waiting,
    Resolved,
    Closed,
}

/// <summary><c>support_messages.author_role</c>.</summary>
public enum MessageAuthorRole
{
    Requester,
    Staff,

    /// <summary>A Discord channel member who is neither the requester nor staff.</summary>
    Participant,

    /// <summary>Platform-authored (intake's dossier and misuse notes, a channel deleted outside the bot). No identity.</summary>
    System,
}

/// <summary><c>support_messages.visibility</c>. A file's visibility is its message's.</summary>
public enum MessageVisibility
{
    Public,
    Internal,
}

/// <summary>Who a projection is for.</summary>
public enum SupportAudience
{
    Requester,
    Staff,
}

/// <summary><c>support_ticket_events.kind</c>.</summary>
public enum TicketEventKind
{
    Created,
    Status,
    Priority,
    Category,
    Assigned,
    Reopened,
    ReopenRequested,
    ReopenDeclined,
    TransportBound,
    TransportUnbound,
    LegalHold,
    Redacted,
    Migrated,
    Tags,
    MessageRetracted,
    PersonRequested,
}

/// <summary>
/// The stored and wire spelling of every Support vocabulary: lowercase snake_case, exactly as the table CHECKs hold them.
/// Parsing is exact (no case folding, no trimming): a value the database didn't write is not one of ours.
/// </summary>
public static class SupportVocabulary
{
    /// <summary><c>support_tickets.priority</c>: today's vocabulary (<c>low|normal|high|urgent</c>).</summary>
    public static IReadOnlyList<string> Priorities { get; } = ["low", "normal", "high", "urgent"];

    public static bool IsPriority(string? value) => value is not null && Priorities.Contains(value, StringComparer.Ordinal);

    public static string ToWire(this TicketStatus status) => status switch
    {
        TicketStatus.Open => "open",
        TicketStatus.InProgress => "in_progress",
        TicketStatus.Waiting => "waiting",
        TicketStatus.Resolved => "resolved",
        TicketStatus.Closed => "closed",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

    public static bool TryParseStatus(string? value, out TicketStatus status)
    {
        TicketStatus? parsed = value switch
        {
            "open" => TicketStatus.Open,
            "in_progress" => TicketStatus.InProgress,
            "waiting" => TicketStatus.Waiting,
            "resolved" => TicketStatus.Resolved,
            "closed" => TicketStatus.Closed,
            _ => null,
        };
        status = parsed.GetValueOrDefault();
        return parsed is not null;
    }

    public static string ToWire(this MessageAuthorRole role) => role switch
    {
        MessageAuthorRole.Requester => "requester",
        MessageAuthorRole.Staff => "staff",
        MessageAuthorRole.Participant => "participant",
        MessageAuthorRole.System => "system",
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, null),
    };

    public static bool TryParseAuthorRole(string? value, out MessageAuthorRole role)
    {
        MessageAuthorRole? parsed = value switch
        {
            "requester" => MessageAuthorRole.Requester,
            "staff" => MessageAuthorRole.Staff,
            "participant" => MessageAuthorRole.Participant,
            "system" => MessageAuthorRole.System,
            _ => null,
        };
        role = parsed.GetValueOrDefault();
        return parsed is not null;
    }

    public static string ToWire(this MessageVisibility visibility) => visibility switch
    {
        MessageVisibility.Public => "public",
        MessageVisibility.Internal => "internal",
        _ => throw new ArgumentOutOfRangeException(nameof(visibility), visibility, null),
    };

    public static bool TryParseVisibility(string? value, out MessageVisibility visibility)
    {
        MessageVisibility? parsed = value switch
        {
            "public" => MessageVisibility.Public,
            "internal" => MessageVisibility.Internal,
            _ => null,
        };
        visibility = parsed.GetValueOrDefault();
        return parsed is not null;
    }

    public static string ToWire(this SupportAudience audience) => audience switch
    {
        SupportAudience.Requester => "requester",
        SupportAudience.Staff => "staff",
        _ => throw new ArgumentOutOfRangeException(nameof(audience), audience, null),
    };

    public static bool TryParseAudience(string? value, out SupportAudience audience)
    {
        SupportAudience? parsed = value switch
        {
            "requester" => SupportAudience.Requester,
            "staff" => SupportAudience.Staff,
            _ => null,
        };
        audience = parsed.GetValueOrDefault();
        return parsed is not null;
    }

    public static string ToWire(this TicketEventKind kind) => kind switch
    {
        TicketEventKind.Created => "created",
        TicketEventKind.Status => "status",
        TicketEventKind.Priority => "priority",
        TicketEventKind.Category => "category",
        TicketEventKind.Assigned => "assigned",
        TicketEventKind.Reopened => "reopened",
        TicketEventKind.ReopenRequested => "reopen_requested",
        TicketEventKind.ReopenDeclined => "reopen_declined",
        TicketEventKind.TransportBound => "transport_bound",
        TicketEventKind.TransportUnbound => "transport_unbound",
        TicketEventKind.LegalHold => "legal_hold",
        TicketEventKind.Redacted => "redacted",
        TicketEventKind.Migrated => "migrated",
        TicketEventKind.Tags => "tags",
        TicketEventKind.MessageRetracted => "message_retracted",
        TicketEventKind.PersonRequested => "person_requested",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    public static bool TryParseEventKind(string? value, out TicketEventKind kind)
    {
        foreach (var candidate in Enum.GetValues<TicketEventKind>())
        {
            if (string.Equals(candidate.ToWire(), value, StringComparison.Ordinal))
            {
                kind = candidate;
                return true;
            }
        }
        kind = default;
        return false;
    }
}
