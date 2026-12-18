using AgentSupport.Api.Auth;
using AgentSupport.Api.Http;
using AgentSupport.Client;
using AgentSupport.Core.Authorization;
using AgentSupport.Core.Tenants;
using Microsoft.AspNetCore.Http;

namespace AgentSupport.Api.Routes;

/// <summary>
/// Whom a ticket may be given to: someone else only while they can act on tickets now in the ticket's tenant, asked fresh as
/// every write is, of that tenant's own source. One rule for every door that assigns (the console, the Discord command).
/// Taking a ticket oneself needs no second question: the door has just judged the person as staff.
/// </summary>
internal static class AssigneeRule
{
    private const string NotStaff = "That person can't take tickets.";

    /// <summary>
    /// Null when <paramref name="subject"/> may be given the ticket; else the refusal: 409 <c>assignee_not_staff</c> (someone
    /// without ticket.act, an unknown or an erased account alike), or 503 when it can't be asked.
    /// </summary>
    public static async Task<IResult?> RefusalAsync(TenantCapabilities capabilities, SupportTenant tenant, string? subject, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        ArgumentNullException.ThrowIfNull(tenant);
        if (string.IsNullOrWhiteSpace(subject))
            return ApiResults.Error(StatusCodes.Status409Conflict, HostCodes.AssigneeNotStaff, NotStaff);
        return await capabilities.GetAsync(tenant, subject, AccessKind.Write, cancellationToken) switch
        {
            CapabilityLookup.Fresh { Snapshot: var snapshot } when snapshot.Grants(SupportCapabilities.TicketAct) => null,
            CapabilityLookup.Unavailable => ApiResults.Error(StatusCodes.Status503ServiceUnavailable, SupportErrorCodes.CapabilityCheckUnavailable),
            _ => ApiResults.Error(StatusCodes.Status409Conflict, HostCodes.AssigneeNotStaff, NotStaff),
        };
    }
}
