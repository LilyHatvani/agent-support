using AgentSupport.Core.Authorization;
using Xunit;

namespace AgentSupport.Core.Tests.Authorization;

/// <summary>
/// 's cache rule through the evaluator, as a revoked staffer experiences it: the next write fails at
/// once, reads stop within 30 s, and an unreachable adapter lets nothing through.
/// </summary>
public sealed class StaffCapabilityResolverTests
{
    private const string Sub = "42";

    /// <summary>The adapter: an I/O boundary whose answer the test changes, as an admin revoking a role would.</summary>
    private sealed class AdapterStub : ICapabilitySource
    {
        public CapabilitySnapshot? Answer { get; set; }

        public Task<CapabilitySnapshot> GetAsync(string subject, CancellationToken cancellationToken = default) =>
            Answer is { } answer ? Task.FromResult(answer) : throw new CapabilitySourceUnavailableException("adapter down");
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static readonly CapabilitySnapshot Actor = new(AccountStanding.Ok, new HashSet<string> { SupportCapabilities.TicketView, SupportCapabilities.TicketAct });
    private static readonly CapabilitySnapshot Revoked = new(AccountStanding.Ok, new HashSet<string>());

    private static bool Permits(CapabilityLookup lookup, AccessKind access, Clock clock)
    {
        var tenant = new Tenants.SupportTenant
        {
            Id = Guid.NewGuid(), Key = "main", Kind = Tenants.SupportTenantKind.Integrated, State = Tenants.SupportTenantState.Active,
            Discoverable = false, IdentityIssuer = "iss", CapabilitySource = Tenants.SupportCapabilitySource.Adapter, AttachmentCeilingBytes = 1,
        };
        var caller = new SupportCaller.Person("iss", Sub, Guid.NewGuid(), clock.Now);
        return SupportAuthorizer.AuthorizePerson(new Tenants.TenantResolution.Resolved(tenant), caller, Tickets.SupportAudience.Staff, access, lookup, clock.Now)
            is SupportDecision.Allowed;
    }

    [Fact]
    public async Task A_revoked_staffers_next_write_fails_and_their_reads_stop_within_30_seconds()
    {
        var clock = new Clock(new DateTimeOffset(2026, 11, 6, 10, 0, 0, TimeSpan.Zero));
        var adapter = new AdapterStub { Answer = Actor };
        var resolver = new StaffCapabilityResolver(adapter, clock);

        Assert.True(Permits(await resolver.GetAsync(Sub, AccessKind.Read), AccessKind.Read, clock));

        adapter.Answer = Revoked; // Tickets removed in the platform
        clock.Now += TimeSpan.FromSeconds(10);

        Assert.False(Permits(await resolver.GetAsync(Sub, AccessKind.Write), AccessKind.Write, clock));

        // the write's fresh answer is what reads reuse from now on
        Assert.False(Permits(await resolver.GetAsync(Sub, AccessKind.Read), AccessKind.Read, clock));
    }

    [Fact]
    public async Task Reads_reuse_an_answer_for_30_seconds_then_ask_again()
    {
        var clock = new Clock(new DateTimeOffset(2026, 11, 6, 10, 0, 0, TimeSpan.Zero));
        var adapter = new AdapterStub { Answer = Actor };
        var resolver = new StaffCapabilityResolver(adapter, clock);

        Assert.IsType<CapabilityLookup.Fresh>(await resolver.GetAsync(Sub, AccessKind.Read));
        adapter.Answer = Revoked;

        clock.Now += TimeSpan.FromSeconds(30);
        var reused = Assert.IsType<CapabilityLookup.Cached>(await resolver.GetAsync(Sub, AccessKind.Read));
        Assert.True(Permits(reused, AccessKind.Read, clock)); // the window a revoked reader keeps reading

        clock.Now += TimeSpan.FromSeconds(1);
        var asked = await resolver.GetAsync(Sub, AccessKind.Read);
        Assert.IsType<CapabilityLookup.Fresh>(asked);
        Assert.False(Permits(asked, AccessKind.Read, clock));
    }

    [Fact]
    public async Task Writes_always_ask_fresh()
    {
        var clock = new Clock(new DateTimeOffset(2026, 11, 6, 10, 0, 0, TimeSpan.Zero));
        var resolver = new StaffCapabilityResolver(new AdapterStub { Answer = Actor }, clock);

        await resolver.GetAsync(Sub, AccessKind.Read);
        Assert.IsType<CapabilityLookup.Fresh>(await resolver.GetAsync(Sub, AccessKind.Write));
    }

    [Fact]
    public async Task An_unreachable_adapter_lets_no_write_through_on_an_old_answer()
    {
        var clock = new Clock(new DateTimeOffset(2026, 11, 6, 10, 0, 0, TimeSpan.Zero));
        var adapter = new AdapterStub { Answer = Actor };
        var resolver = new StaffCapabilityResolver(adapter, clock);
        await resolver.GetAsync(Sub, AccessKind.Read);

        adapter.Answer = null; // down

        var write = await resolver.GetAsync(Sub, AccessKind.Write);
        Assert.Same(CapabilityLookup.Unavailable.Instance, write);
        Assert.False(Permits(write, AccessKind.Write, clock));

        // and the outage forgot what it had, so a read doesn't keep serving it either
        Assert.Same(CapabilityLookup.Unavailable.Instance, await resolver.GetAsync(Sub, AccessKind.Read));
    }
}
