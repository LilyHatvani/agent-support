using System.Text;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Projection;
using AgentSupport.Core.Standalone;
using AgentSupport.Core.Tenants;
using AgentSupport.Core.Tickets;
using Microsoft.AspNetCore.Http;

namespace AgentSupport.Api.Routes;

/// <summary>
/// A ticket's TXT transcript (D-28), the same text wherever it is handed out: the log channel (the bot's route), the
/// requester's download and staff's. It is the public thread only (<see cref="Audience.TranscriptText"/>): the messages
/// are read public-only in SQL, so an internal note never even reaches the builder.
/// </summary>
public sealed class Transcripts(ISupportTicketStore tickets, SupportCommunityStore communities)
{
    /// <summary>The longest thread a transcript reads (a window of 200 at a time).</summary>
    public const int MaxMessages = 20_000;

    public async Task<string?> TextAsync(SupportTenant tenant, long number, CancellationToken cancellationToken)
    {
        var ticket = await tickets.GetAsync(tenant.Id, number, cancellationToken);
        if (ticket is null) return null;
        var messages = new List<SupportMessageRecord>();
        var attachments = new List<SupportAttachmentRecord>();
        var names = new Dictionary<Guid, SupportIdentityName>();
        long? before = null;
        while (messages.Count < MaxMessages)
        {
            var page = await tickets.GetMessagesAsync(tenant.Id, number, publicOnly: true, before, SupportTicketStore.MaxMessageWindow, cancellationToken);
            messages.AddRange(page.Messages);
            attachments.AddRange(page.Attachments);
            foreach (var (id, name) in page.Names) names[id] = name;
            if (!page.HasMore || page.OldestSeq is not { } oldest) break;
            before = oldest;
        }
        var community = tenant.Kind == SupportTenantKind.Community ? (await communities.GetAsync(tenant.Id, cancellationToken))?.Name : null;
        return Audience.TranscriptText(ticket, messages, attachments, names, community);
    }

    /// <summary>The transcript as a download: <c>ticket-{n}-transcript.txt</c>, plain UTF-8 text, never rendered.</summary>
    public static IResult File(long number, string text) =>
        Results.File(Encoding.UTF8.GetBytes(text), "text/plain; charset=utf-8",
            $"ticket-{number.ToString(System.Globalization.CultureInfo.InvariantCulture)}-transcript.txt");
}
