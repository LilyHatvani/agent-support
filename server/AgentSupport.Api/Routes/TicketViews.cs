using AgentSupport.Core.Logging;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Projection;
using AgentSupport.Core.Tenants;
using AgentSupport.Core.Tickets;
using AgentSupport.Api.Adapter;
using AgentSupport.Api.Auth;
using AgentSupport.Api.Wire;
using ILogger = AgentSupport.Core.Logging.ILogger;
using ILoggerFactory = AgentSupport.Core.Logging.ILoggerFactory;

namespace AgentSupport.Api.Routes;

/// <summary>
/// Reads a ticket for one reader and spells it for the browser. Every read goes through the projector
/// (<see cref="Audience.Project"/>): a ticket that isn't the reader's is null, answered as the uniform 404.
/// </summary>
/// <remarks>
/// <b>Names.</b> A staffer's name arrives with their capability answer (the person gate stores it). A requester's never
/// would: requester routes don't ask the adapter. So a staff read refreshes the names it is about to show that were never
/// fetched or are over <see cref="NameFreshness"/> old, in one <c>identities/profile</c> batch, best effort (an adapter
/// outage shows the names Support has). Lane 's rule, recorded.
/// </remarks>
public sealed class TicketViews(
    ISupportTicketStore tickets,
    ISupportIdentityStore identities,
    ISupportOutboxStore outbox,
    ITenantAdapter adapter,
    TimeProvider clock,
    ILoggerFactory loggerFactory)
{
    public static readonly TimeSpan NameFreshness = TimeSpan.FromHours(24);

    private readonly ILogger _logger = loggerFactory.Create<TicketViews>();

    /// <summary>A requester's own tickets, a page of them (the route's list and the console's).</summary>
    public async Task<WirePage<WireRequesterTicketSummary>> RequesterListAsync(
        PersonContext person, TicketStatus? status, string? cursor, int limit, CancellationToken cancellationToken)
    {
        var page = await tickets.ListForRequesterAsync(person.Tenant.Id, person.Caller.IdentityId, status, cursor, limit, cancellationToken);
        var items = page.Items
            .Select(row => Audience.RequesterSummary(row, person.Caller.IdentityId))
            .OfType<RequesterTicketSummaryView>()
            .Select(BrowserWire.Summary)
            .ToArray();
        return new WirePage<WireRequesterTicketSummary>(items, page.NextCursor);
    }

    /// <summary>The staff inbox, a page of it (the route's list and the console's).</summary>
    public async Task<WirePage<WireStaffTicketSummary>> StaffListAsync(PersonContext person, StaffTicketQuery query, CancellationToken cancellationToken)
    {
        var page = await tickets.ListForStaffAsync(person.Tenant.Id, query, cancellationToken);
        var names = await FreshNamesAsync(person.Tenant, page.Names, cancellationToken);
        var items = page.Items.Select(row => BrowserWire.Summary(Audience.StaffSummary(row, names), row.Ticket.CreatedVia)).ToArray();
        return new WirePage<WireStaffTicketSummary>(items, page.NextCursor);
    }

    public async Task<WireRequesterTicket?> RequesterTicketAsync(PersonContext person, long number, CancellationToken cancellationToken)
    {
        var transcript = await tickets.GetTranscriptAsync(person.Tenant.Id, number, cancellationToken);
        if (transcript is null) return null;
        return Audience.Project(transcript, SupportViewer.Requester(person.Caller.IdentityId)) is ProjectedTicket.ForRequester requester
            ? BrowserWire.Ticket(requester.Ticket)
            : null;
    }

    public async Task<WireStaffTicket?> StaffTicketAsync(PersonContext person, long number, CancellationToken cancellationToken)
    {
        var transcript = await tickets.GetTranscriptAsync(person.Tenant.Id, number, cancellationToken);
        if (transcript is null) return null;
        transcript = transcript with { Names = await FreshNamesAsync(person.Tenant, transcript.Names, cancellationToken) };
        return Audience.Project(transcript, SupportViewer.Staff(person.Caller.IdentityId)) is ProjectedTicket.ForStaff staff
            ? BrowserWire.Ticket(staff.Ticket)
            : null;
    }

    /// <summary>A newest-anchored window; null when the ticket isn't the reader's.</summary>
    public async Task<WireMessagePage?> MessagesAsync(PersonContext person, long number, long? beforeSeq, int limit, CancellationToken cancellationToken)
    {
        var ticket = await tickets.GetAsync(person.Tenant.Id, number, cancellationToken);
        var staff = person.Audience == SupportAudience.Staff;
        var viewer = staff ? SupportViewer.Staff(person.Caller.IdentityId) : SupportViewer.Requester(person.Caller.IdentityId);
        if (ticket is null || !Audience.CanSee(ticket, viewer)) return null;

        // A requester's window is filtered in SQL, so internal notes never fill it (or reach this process for them).
        var page = await tickets.GetMessagesAsync(person.Tenant.Id, number, publicOnly: !staff, beforeSeq, limit, cancellationToken);
        var names = staff ? await FreshNamesAsync(person.Tenant, page.Names, cancellationToken) : page.Names;
        var transcript = new SupportTicketTranscript { Ticket = ticket, Messages = page.Messages, Attachments = page.Attachments, Names = names };

        IReadOnlyList<WireMessage> messages;
        switch (Audience.Project(transcript, viewer))
        {
            case ProjectedTicket.ForRequester r:
                messages = r.Messages.Select(BrowserWire.Message).ToArray();
                break;
            case ProjectedTicket.ForStaff s:
                var states = ticket.Binding is null
                    ? new Dictionary<Guid, string>()
                    : await outbox.ChannelStatesAsync(person.Tenant.Id, s.Messages.Select(m => m.Id).ToArray(), cancellationToken);
                messages = s.Messages.Select(m => BrowserWire.Message(m, person.Caller.IdentityId, states.GetValueOrDefault(m.Id) switch
                {
                    null => null,
                    "delivered" => "delivered",
                    "failed" => "failed",
                    _ => "pending",
                })).ToArray();
                break;
            default:
                return null;
        }
        return new WireMessagePage(messages, page.HasMore, page.OldestSeq);
    }

    /// <summary>The one message at <paramref name="seq"/> (a send's answer), as the reader sees it.</summary>
    public async Task<WireMessage?> MessageAsync(PersonContext person, long number, long seq, CancellationToken cancellationToken)
    {
        var page = await MessagesAsync(person, number, seq + 1, 1, cancellationToken);
        return page?.Messages.FirstOrDefault(m => m.Seq == seq);
    }

    /// <summary>
    /// <paramref name="names"/>, with every name that was never fetched or is stale refreshed from the adapter (best effort).
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, SupportIdentityName>> FreshNamesAsync(
        SupportTenant tenant, IReadOnlyDictionary<Guid, SupportIdentityName> names, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var stale = names
            .Where(n => !n.Value.Erased && n.Value.Subject is not null && (n.Value.RefreshedAt is not { } at || now - at > NameFreshness))
            .Take(AgentSupport.Client.Wire.SupportAdapter.MaxProfileSubjects)
            .ToArray();
        // Only the adapter's tenant asks the adapter: a community's people are none of its business.
        if (stale.Length == 0 || tenant.IdentityIssuer is not { } issuer || tenant.CapabilitySource != AgentSupport.Core.Tenants.SupportCapabilitySource.Adapter)
            return names;

        try
        {
            var answer = await adapter.ProfilesAsync(stale.Select(s => s.Value.Subject!).ToArray(), cancellationToken);
            var bySub = answer.Profiles.ToDictionary(p => p.Sub, StringComparer.Ordinal);
            var updated = new Dictionary<Guid, SupportIdentityName>(names);
            foreach (var (id, name) in stale)
            {
                if (!bySub.TryGetValue(name.Subject!, out var profile) || profile.Deleted || profile.DisplayName is not { Length: > 0 } display) continue;
                await identities.EnsureAsync(tenant.Id, issuer, name.Subject!, display, cancellationToken);
                updated[id] = name with { DisplayName = display, RefreshedAt = now };
            }
            return updated;
        }
        catch (TenantAdapterUnavailableException ex)
        {
            _logger.Log(LogLevel.Debug, $"Names not refreshed: {ex.Message}");
            return names;
        }
    }
}
