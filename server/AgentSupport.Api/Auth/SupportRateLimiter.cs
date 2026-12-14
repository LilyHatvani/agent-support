using System.Collections.Concurrent;
using System.Threading.RateLimiting;

namespace AgentSupport.Api.Auth;

/// <summary>
/// The per-person request budgets: keyed by the token's issuer and subject, never by IP — the edge strips the client
/// address headers on support., and one person behind a shared address must not starve another. No queue: over a budget
/// is an immediate 429. The community API limiter's shape (that family can't be referenced from this one).
/// </summary>
/// <remarks>
/// Every request spends one of <see cref="DefaultPermitLimit"/> a minute (a fixed window). A write also spends one from a
/// token bucket of <see cref="ChangeBurst"/> refilling at <see cref="ChangesPerMinute"/> a minute: a write asks the
/// adapter fresh, so the bucket bounds what one person costs the platform. An upload mint also spends one of
/// <see cref="UploadPermitLimit"/> per <see cref="UploadWindow"/> (a ticketless 24 h record must not be farmed).
/// </remarks>
public sealed class SupportRateLimiter : IDisposable
{
    /// <summary>Requests per person per <see cref="Window"/>: a page load is one, a save is one plus its re-mint.</summary>
    public const int DefaultPermitLimit = 120;

    /// <summary>Writes a person may make back to back, from a full bucket.</summary>
    public const int ChangeBurst = 28;

    /// <summary>How fast the change bucket refills: one write every three seconds.</summary>
    public const int ChangesPerMinute = 20;

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly PartitionedRateLimiter<string> _requests;
    private readonly ChangeBuckets _changes;
    private readonly PartitionedRateLimiter<string> _uploads = PartitionedRateLimiter.Create<string, string>(caller =>
        RateLimitPartition.GetFixedWindowLimiter(caller, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = UploadPermitLimit,
            Window = UploadWindow,
            QueueLimit = 0,
            AutoReplenishment = true,
        }));

    /// <summary>Upload mints per person per <see cref="UploadWindow"/>: a message carries at most 10 files.</summary>
    public const int UploadPermitLimit = 30;

    public static readonly TimeSpan UploadWindow = TimeSpan.FromMinutes(10);

    public SupportRateLimiter(TimeProvider clock) : this(clock, DefaultPermitLimit, ChangeBurst, ChangesPerMinute) { }

    public SupportRateLimiter(TimeProvider clock, int permitLimit, int changeBurst, int changesPerMinute)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(permitLimit);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(changeBurst);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(changesPerMinute);
        _requests = PerUser(permitLimit);
        _changes = new ChangeBuckets(clock, changeBurst, Window / changesPerMinute);
    }

    /// <summary>
    /// Takes one request (and, for a change, one change) from the user's budgets. False, with when to retry, when either
    /// is spent.
    /// </summary>
    public bool TryAcquire(string caller, bool isChange, out TimeSpan? retryAfter)
    {
        if (!TryTake(_requests, caller, out retryAfter)) return false;
        return !isChange || _changes.TryTake(caller, out retryAfter);
    }

    /// <summary>Takes one upload mint from the person's budget.</summary>
    public bool TryAcquireUpload(string caller, out TimeSpan? retryAfter) => TryTake(_uploads, caller, out retryAfter);

    public void Dispose()
    {
        _requests.Dispose();
        _uploads.Dispose();
    }

    private static bool TryTake(PartitionedRateLimiter<string> limiter, string caller, out TimeSpan? retryAfter)
    {
        using var lease = limiter.AttemptAcquire(caller);
        retryAfter = !lease.IsAcquired && lease.TryGetMetadata(MetadataName.RetryAfter, out var after) ? after : null;
        return lease.IsAcquired;
    }

    private static PartitionedRateLimiter<string> PerUser(int permitLimit) =>
        PartitionedRateLimiter.Create<string, string>(caller =>
            RateLimitPartition.GetFixedWindowLimiter(caller, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permitLimit,
                Window = Window,
                QueueLimit = 0,
                AutoReplenishment = true,
            }));

    /// <summary>
    /// One token bucket per user, kept as the moment the bucket would be full again (the generic cell rate algorithm): exact
    /// integer arithmetic on the clock's timestamps, read from the host's <see cref="TimeProvider"/> rather than a timer, so
    /// a refill is exactly one token per interval. A user whose bucket is full is forgotten (they'd get a full one anyway).
    /// </summary>
    private sealed class ChangeBuckets(TimeProvider clock, int burst, TimeSpan interval)
    {
        /// <summary>How often the full buckets are swept: every this many takes.</summary>
        private const int SweepEvery = 1024;

        private readonly ConcurrentDictionary<string, Bucket> _buckets = new();
        private readonly long _interval = Math.Max(1, (long)(interval.Ticks * ((double)clock.TimestampFrequency / TimeSpan.TicksPerSecond)));
        private int _takes;

        // Full at FullAt; one token short per interval before it. Retired: swept, look it up again.
        private sealed class Bucket(long fullAt)
        {
            public long FullAt = fullAt;
            public bool Retired;
        }

        public bool TryTake(string caller, out TimeSpan? retryAfter)
        {
            var now = clock.GetTimestamp();
            // The most the bucket may lack and still give one: burst − 1 tokens' worth.
            var tolerance = (burst - 1) * _interval;
            bool taken;
            while (true)
            {
                var bucket = _buckets.GetOrAdd(caller, static (_, at) => new Bucket(at), now);
                lock (bucket)
                {
                    if (bucket.Retired) continue;
                    var fullAt = Math.Max(bucket.FullAt, now);
                    var lacking = fullAt - now;
                    if (lacking > tolerance)
                    {
                        retryAfter = Elapsed(lacking - tolerance);
                        taken = false;
                    }
                    else
                    {
                        bucket.FullAt = fullAt + _interval;
                        retryAfter = null;
                        taken = true;
                    }
                }
                break;
            }

            if (Interlocked.Increment(ref _takes) % SweepEvery == 0)
                Sweep(now);
            return taken;
        }

        private void Sweep(long now)
        {
            foreach (var (user, bucket) in _buckets)
            {
                lock (bucket)
                {
                    if (bucket.FullAt > now) continue;
                    bucket.Retired = true;
                }
                _buckets.TryRemove(KeyValuePair.Create(user, bucket));
            }
        }

        private TimeSpan Elapsed(long timestamps) =>
            TimeSpan.FromTicks((long)Math.Ceiling(timestamps * ((double)TimeSpan.TicksPerSecond / clock.TimestampFrequency)));
    }
}
