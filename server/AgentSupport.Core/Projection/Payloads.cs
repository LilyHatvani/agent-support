using System.Text.Json.Serialization;

namespace AgentSupport.Core.Projection;

// Outbox payloads (support_deliveries.payload): already projected for their audience, so no consumer
// re-projects. They are stored as JSONB and read by the platform's side through Support.Client's mirror types, so every member
// names its JSON spelling explicitly instead of trusting whichever serializer options the writer happens to use
// (the SSE / bare-serializer trap). AgentSupport.Core.Tests holds each to its Support.Client mirror.

/// <summary>
/// <c>kind='channel_message'</c>: one public message for the Discord relay, in the requester projection (the requester
/// is in the channel). Files go as attachment ids, never a signed URL: a link would expire before delivery.
/// </summary>
public sealed record RelayMessagePayload
{
    [JsonPropertyName("ticketNumber")]
    public required long TicketNumber { get; init; }

    [JsonPropertyName("messageSeq")]
    public required long MessageSeq { get; init; }

    /// <summary><c>requester|staff|participant|system</c>.</summary>
    [JsonPropertyName("authorRole")]
    public required string AuthorRole { get; init; }

    /// <summary>The name the channel shows: "Support Team" for a masked staff reply.</summary>
    [JsonPropertyName("authorName")]
    public string? AuthorName { get; init; }

    [JsonPropertyName("isAssistant")]
    public required bool IsAssistant { get; init; }

    [JsonPropertyName("content")]
    public required string Content { get; init; }

    [JsonPropertyName("attachmentIds")]
    public required IReadOnlyList<Guid> AttachmentIds { get; init; }
}

/// <summary>
/// <c>kind='user_event'</c>: what the requester's the platform event stream is told (<c>user-events</c>). Ids only: the
/// stream re-reads the ticket through the requester routes, so nothing here can carry a masked author or a note.
/// </summary>
public sealed record RequesterEventPayload
{
    /// <summary><c>ticket_status|ticket_message</c>.</summary>
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("number")]
    public required long Number { get; init; }

    [JsonPropertyName("status")]
    public string? Status { get; init; }
}
