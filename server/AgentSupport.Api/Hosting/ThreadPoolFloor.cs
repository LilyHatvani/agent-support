namespace AgentSupport.Api.Hosting;

/// <summary>
/// How many worker threads the pool gives out at once, before it starts adding them one by one.
///
/// <para>Every request, continuation and timer needs a pool thread. Up to the floor one is there at once; past it the pool
/// adds about one a second. Its default floor is the processor count, so on a small container a boot that blocks a few
/// dozen threads leaves every new request waiting for minutes: measured 2026-12-16 with a floor of 32, 40 blocked threads
/// delayed a readiness answer by 9 s and 100 by more than 60 s. With this floor both were answered at once.</para>
///
/// <para>It is room, not a cure. It helps against threads that WAIT; work that keeps every processor busy delays a request with
/// any floor (measured on 2 processors: 150 busy items, 17 s either way). More waiting threads than this starve the host
/// again: 205 cost 7 s. A floor creates no thread; the pool still only starts what queued work asks for.</para>
/// </summary>
public static class ThreadPoolFloor
{
    public const int Workers = 200;

    /// <summary>Raises the worker floor to <see cref="Workers"/>. Never lowers it. Idempotent.</summary>
    public static void Raise()
    {
        ThreadPool.GetMinThreads(out var workers, out var completionPorts);
        if (workers < Workers) ThreadPool.SetMinThreads(Workers, completionPorts);
    }
}
