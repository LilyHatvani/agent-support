using System.Collections.Concurrent;

namespace AgentSupport.Core.Authorization;

/// <summary>
/// Staff capabilities, mapped by the adapter exactly from today's gates: <c>AdminArea.Tickets</c> ≥ View →
/// <see cref="TicketView"/>; ≥ Act → <see cref="TicketAct"/> (replies, notes, status, priority, assign, reopen, bulk,
/// categories). SystemAdministrator / Owner bypass is the adapter's to apply, as today.
/// </summary>
public static class SupportCapabilities
{
    public const string TicketView = "ticket.view";
    public const string TicketAct = "ticket.act";
}

/// <summary>The adapter's <c>standing</c>: anything but <see cref="Ok"/> carries no staff capability.</summary>
public enum AccountStanding
{
    Ok,
    Banned,
    Deleted,
    Unknown,
}

/// <summary>One answer of the adapter's <c>capabilities</c> route for one subject.</summary>
public sealed record CapabilitySnapshot(AccountStanding Standing, IReadOnlySet<string> Capabilities, string? DisplayName = null, string? AvatarUrl = null)
{
    /// <summary>Whether the answer grants <paramref name="capability"/>: never for an account not in good standing.</summary>
    public bool Grants(string capability) => Standing == AccountStanding.Ok && Capabilities.Contains(capability);
}

/// <summary>Whether the route reads or writes. Writes ask the adapter fresh; reads may reuse a 30 s answer.</summary>
public enum AccessKind
{
    Read,
    Write,
}

/// <summary>A capability answer and how old it is when judged.</summary>
public abstract record CapabilityLookup
{
    private CapabilityLookup() { }

    /// <summary>Asked of the adapter for this request.</summary>
    public sealed record Fresh(CapabilitySnapshot Snapshot) : CapabilityLookup;

    /// <summary>Reused from an earlier request, <paramref name="Age"/> old.</summary>
    public sealed record Cached(CapabilitySnapshot Snapshot, TimeSpan Age) : CapabilityLookup;

    /// <summary>The adapter couldn't be asked: staff routes fail closed (503 <c>capability_check_unavailable</c>).</summary>
    public sealed record Unavailable : CapabilityLookup
    {
        public static Unavailable Instance { get; } = new();
    }
}

/// <summary>The adapter's <c>capabilities</c> route, as the service's adapter client implements it.</summary>
public interface ICapabilitySource
{
    /// <summary>The live answer for <paramref name="subject"/> (a platform user id). Throws <see cref="CapabilitySourceUnavailableException"/> when it can't be had.</summary>
    Task<CapabilitySnapshot> GetAsync(string subject, CancellationToken cancellationToken = default);
}

/// <summary>The adapter is unreachable, timed out, or answered something that isn't its contract.</summary>
public sealed class CapabilitySourceUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Gets a staff member's capabilities under 's cache rule. A <b>read</b> may reuse an answer up to
/// <see cref="ReadReuse"/> old (who it's for: us, the adapter load from list scrolling; 30 s bounds how long a revoked
/// reader keeps reading). A <b>write</b> asks fresh every time and never falls back to a cached answer, so a removed
/// Tickets role fails the very next write. An adapter that can't answer is <see cref="CapabilityLookup.Unavailable"/>.
/// </summary>
public sealed class StaffCapabilityResolver
{
    /// <summary>How long a read may reuse an answer.</summary>
    public static readonly TimeSpan ReadReuse = TimeSpan.FromSeconds(30);

    /// <summary>Past this many remembered subjects, expired answers are swept on the next store.</summary>
    private const int SweepAbove = 1024;

    private readonly ICapabilitySource _source;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, (CapabilitySnapshot Snapshot, DateTimeOffset At)> _answers = new(StringComparer.Ordinal);

    public StaffCapabilityResolver(ICapabilitySource source, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(clock);
        _source = source;
        _clock = clock;
    }

    public async Task<CapabilityLookup> GetAsync(string subject, AccessKind access, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(subject);
        var now = _clock.GetUtcNow();

        if (access == AccessKind.Read && _answers.TryGetValue(subject, out var remembered))
        {
            var age = now - remembered.At;
            if (age >= TimeSpan.Zero && age <= ReadReuse) return new CapabilityLookup.Cached(remembered.Snapshot, age);
        }

        CapabilitySnapshot snapshot;
        try
        {
            snapshot = await _source.GetAsync(subject, cancellationToken);
        }
        catch (CapabilitySourceUnavailableException)
        {
            // Fail closed, and forget what we had: a write must never go through on a stale answer, and a read
            // past its window has nothing left to reuse anyway.
            _answers.TryRemove(subject, out _);
            return CapabilityLookup.Unavailable.Instance;
        }

        Remember(subject, snapshot, _clock.GetUtcNow());
        return new CapabilityLookup.Fresh(snapshot);
    }

    /// <summary>Drops a subject's remembered answer (e.g. after the adapter reported a change).</summary>
    public void Forget(string subject) => _answers.TryRemove(subject, out _);

    private void Remember(string subject, CapabilitySnapshot snapshot, DateTimeOffset at)
    {
        _answers[subject] = (snapshot, at);
        if (_answers.Count <= SweepAbove) return;
        foreach (var entry in _answers)
        {
            if (at - entry.Value.At > ReadReuse) _answers.TryRemove(entry.Key, out _);
        }
    }
}
