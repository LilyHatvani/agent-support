using System.Text.Json;
using System.Threading.Channels;
using AgentSupport.Core.Authorization;
using AgentSupport.Api.Auth;
using AgentSupport.Api.Workers;
using Microsoft.AspNetCore.Http;

namespace AgentSupport.Api.Routes;

/// <summary>
///  <c>GET …/staff/stream</c>: the tenant's staff events as server-sent events (new ticket, new message, status,
/// assignment) — ids only, so the console re-reads what changed through the staff routes and nothing here can carry a
/// note or a name. <b>Re-authorized in the loop</b>: the capability is asked fresh every
/// <see cref="StaffStreamTimings.ReauthorizeEvery"/> (30 s) and the stream closes when it lapses or the adapter can't say; it also closes at the
/// token's <c>exp</c>. The console reconnects with a fresh mint.
/// </summary>
/// <summary>The stream's cadence: the capability re-check (every 30 s) and the keep-alive.</summary>
public sealed record StaffStreamTimings(TimeSpan ReauthorizeEvery, TimeSpan Heartbeat)
{
    public static StaffStreamTimings Default { get; } = new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(15));
}

public static class StaffStream
{

    /// <summary>Why a stream ended, in its last frame (<c>event: end</c>).</summary>
    public static class EndReasons
    {
        public const string TokenExpired = "token_expired";
        public const string CapabilityLapsed = "capability_lapsed";
        public const string CapabilityCheckUnavailable = "capability_check_unavailable";
    }

    public static async Task RunAsync(HttpContext http, SupportEventHub hub, TenantCapabilities capabilities, StaffStreamTimings timings, TimeProvider clock)
    {
        var person = http.Person();
        var ct = http.RequestAborted;
        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["X-Accel-Buffering"] = "no";

        var events = Channel.CreateBounded<SupportEventSignal>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest });
        using var subscription = hub.Subscribe(person.Tenant.Id, signal => events.Writer.TryWrite(signal));

        await WriteAsync(http, "ready", "{}", ct);
        var nextCheck = clock.GetUtcNow() + timings.ReauthorizeEvery;
        while (!ct.IsCancellationRequested)
        {
            var now = clock.GetUtcNow();
            if (now >= person.Token.ExpiresAt)
            {
                await EndAsync(http, EndReasons.TokenExpired, ct);
                return;
            }
            if (now >= nextCheck)
            {
                var reason = await StillPermittedAsync(capabilities, person.Tenant, person.Caller.Subject, ct);
                if (reason is not null)
                {
                    await EndAsync(http, reason, ct);
                    return;
                }
                nextCheck = now + timings.ReauthorizeEvery;
            }

            var wait = Min(timings.Heartbeat, nextCheck - now, person.Token.ExpiresAt - now);
            // On the host's clock, so the re-check and the token's end follow it (a test's clock in a test).
            using var timer = new CancellationTokenSource(wait > TimeSpan.Zero ? wait : TimeSpan.FromMilliseconds(10), clock);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
            try
            {
                if (await events.Reader.WaitToReadAsync(timeout.Token))
                {
                    while (events.Reader.TryRead(out var signal))
                        await WriteAsync(http, "ticket", JsonSerializer.Serialize(new { kind = signal.Kind, number = signal.Number, status = signal.Status }), ct);
                    continue;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The wait ended: a heartbeat, a re-check or the token's end comes next.
            }
            catch (OperationCanceledException)
            {
                return;
            }
            await http.Response.WriteAsync(": keep-alive\n\n", ct);
            await http.Response.Body.FlushAsync(ct);
        }
    }

    /// <summary>Null while the staffer may still read the stream; otherwise why not.</summary>
    internal static async Task<string?> StillPermittedAsync(TenantCapabilities capabilities, AgentSupport.Core.Tenants.SupportTenant tenant, string subject, CancellationToken ct) =>
        // Write access asks the adapter fresh (never a reused answer): the stream's 30 s is the reuse window itself.
        await capabilities.GetAsync(tenant, subject, AccessKind.Write, ct) switch
        {
            CapabilityLookup.Fresh { Snapshot: var s } when s.Grants(SupportCapabilities.TicketView) => null,
            CapabilityLookup.Unavailable => EndReasons.CapabilityCheckUnavailable,
            _ => EndReasons.CapabilityLapsed,
        };

    private static async Task EndAsync(HttpContext http, string reason, CancellationToken ct)
    {
        try
        {
            await WriteAsync(http, "end", JsonSerializer.Serialize(new { reason }), ct);
        }
        catch (OperationCanceledException)
        {
            // The client left first.
        }
    }

    private static async Task WriteAsync(HttpContext http, string eventName, string data, CancellationToken ct)
    {
        await http.Response.WriteAsync($"event: {eventName}\ndata: {data}\n\n", ct);
        await http.Response.Body.FlushAsync(ct);
    }

    private static TimeSpan Min(params TimeSpan[] values) => values.Min();
}
