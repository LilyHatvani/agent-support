using System.Diagnostics;

namespace AgentSupport.Api.Hosting;

/// <summary>What one <see cref="BoundedCheck"/> run found.</summary>
/// <param name="Passed">The check answered yes, in time. Nothing else is a pass.</param>
/// <param name="Failure">
/// Why not, safe to show anyone: <see cref="BoundedCheck.Overdue"/>, <see cref="BoundedCheck.Stuck"/>, an exception's TYPE
/// name, or null when the check itself said no. Never a message: a failed connection's message names host and port.
/// </param>
/// <param name="Exception">The check's own exception, for the log.</param>
/// <param name="Elapsed">How long the caller-visible part took.</param>
/// <param name="EndedAt">When the run ended. An answer handed out later is this old, never older than the reuse window.</param>
public sealed record BoundedCheckResult(
    bool Passed, string? Failure, Exception? Exception, TimeSpan Elapsed, DateTimeOffset EndedAt);

/// <summary>
/// One yes/no question about a dependency that anyone may ask at any rate, and that always gets its answer in time: one
/// run at a time, shared by every caller; its answer reused for a short window; "no" once the deadline passes. The
/// engine's readiness (<see cref="SupportReadiness"/>) is this check with its own question.
///
/// <para><b>The deadline holds whatever the check does.</b> The check starts on a thread of its own, so one that blocks
/// before it returns its task (a connect, a lock, a full disk) holds neither a caller nor a pool thread. The deadline is
/// kept by a second thread that only waits, not by a timer, because timers need a free pool thread too. Readiness used
/// to start the check on the caller's thread, and one blocked check held every later caller behind it without a limit.</para>
///
/// <para><b>No answer is never a yes, and a hang-up changes nothing.</b> A run belongs to no caller, so a caller who leaves
/// neither ends it nor leaves a verdict behind.</para>
///
/// <para><b>An overdue check is left behind, and counted.</b> Its token is cancelled and its end observed. Npgsql can
/// take 15 s to notice (measured against a socket that accepts and never answers), so several may be alive at once;
/// past <see cref="MaxOverdue"/> no more are started and the answer is <see cref="Stuck"/> until one ends.</para>
/// </summary>
public sealed class BoundedCheck
{
    /// <summary><see cref="BoundedCheckResult.Failure"/> when the deadline passed first.</summary>
    public const string Overdue = "timeout";

    /// <summary><see cref="BoundedCheckResult.Failure"/> when <see cref="MaxOverdue"/> earlier runs are still hanging.</summary>
    public const string Stuck = "stuck";

    /// <summary>How many overdue runs may hang at once. A 3 s deadline with a 2 s window and a 15 s hang reaches 4.</summary>
    public const int MaxOverdue = 8;

    private readonly string _name;
    private readonly TimeSpan _deadline;
    private readonly TimeSpan _reuseFor;
    private readonly Func<CancellationToken, Task<bool>> _check;
    private readonly Action<BoundedCheckResult, bool>? _changed;
    private readonly TimeProvider _clock;

    private readonly Lock _gate = new();
    private Task<BoundedCheckResult>? _running;
    private (BoundedCheckResult Result, long At)? _last;
    private (bool Passed, string? Failure, string? Message)? _reported;
    private int _overdue;

    /// <param name="name">Names the threads, for a dump.</param>
    /// <param name="deadline">One run, start to answer.</param>
    /// <param name="reuseFor">How long an answer serves every caller before the next run. Zero: only callers of the same run share it.</param>
    /// <param name="check">The question. Throwing is a no.</param>
    /// <param name="changed">
    /// Told of the first answer and of each different one, after the callers have it: log here. Its second argument is true when
    /// the answer went between yes and no (or is the first), false when only the reason for a no changed.
    /// </param>
    /// <param name="clock">The reuse window's clock. The deadline is always real time.</param>
    public BoundedCheck(
        string name,
        TimeSpan deadline,
        TimeSpan reuseFor,
        Func<CancellationToken, Task<bool>> check,
        Action<BoundedCheckResult, bool>? changed = null,
        TimeProvider? clock = null)
    {
        _name = name;
        _deadline = deadline;
        _reuseFor = reuseFor;
        _check = check;
        _changed = changed;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>A recent answer, the running check's, or a new one's. Ends within the deadline and never throws.</summary>
    public Task<BoundedCheckResult> RunAsync()
    {
        lock (_gate)
        {
            if (_last is { } last && _clock.GetElapsedTime(last.At) < _reuseFor) return Task.FromResult(last.Result);
            if (_running is not null) return _running;

            var answer = new TaskCompletionSource<BoundedCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                new Thread(() => Run(answer)) { IsBackground = true, Name = _name + " check" }.Start();
            }
            catch (Exception ex) when (ex is OutOfMemoryException or ThreadStartException)
            {
                // The machine has no thread left to ask with: a no, and the next caller tries again.
                return Task.FromResult(new BoundedCheckResult(false, ex.GetType().Name, ex, TimeSpan.Zero, _clock.GetUtcNow()));
            }
            return _running = answer.Task;
        }
    }

    private void Run(TaskCompletionSource<BoundedCheckResult> answer)
    {
        var started = Stopwatch.GetTimestamp();
        var cancel = new CancellationTokenSource();
        Task<bool>? check = null;
        string? failure = null;
        Exception? exception = null;
        var passed = false;

        if (Volatile.Read(ref _overdue) >= MaxOverdue)
        {
            failure = Stuck;
        }
        else
        {
            try
            {
                // LongRunning is a thread of its own for the part before the first await.
                check = Task.Factory.StartNew(
                    () => _check(cancel.Token),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
                    TaskScheduler.Default).Unwrap();

                if (Task.WaitAny([check], _deadline) != 0) failure = Overdue;
                else if (check.IsCompletedSuccessfully) passed = check.Result;
                else if (check.IsCanceled) failure = Overdue;
                else exception = check.Exception?.InnerException ?? check.Exception;
            }
            catch (Exception ex)
            {
                exception = ex;
            }
            failure ??= exception?.GetType().Name;
        }

        var left = check is { IsCompleted: false };
        if (left) Interlocked.Increment(ref _overdue);

        var result = new BoundedCheckResult(passed, failure, exception, Stopwatch.GetElapsedTime(started), _clock.GetUtcNow());
        bool changed, flipped;
        lock (_gate)
        {
            _last = (result, _clock.GetTimestamp());
            _running = null;
            flipped = _reported?.Passed != passed;
            // The message too, which stays inside: "starting up" and "wrong password" are one exception type.
            var reported = (passed, failure, exception?.Message);
            changed = _reported != reported;
            _reported = reported;
        }
        answer.SetResult(result);

        // Only now what may block this thread: the callers have their answer.
        try
        {
            if (changed) _changed?.Invoke(result, flipped);
        }
        catch (Exception)
        {
            // A log that fails must not end the process from a bare thread; the answer is already out.
        }

        if (!left)
        {
            cancel.Dispose();
            return;
        }

        _ = check!.ContinueWith(
            ended => { _ = ended.Exception; Interlocked.Decrement(ref _overdue); },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            // Runs the check's own cancellation callbacks here. Npgsql's opens a second connection to say "stop".
            cancel.Cancel();
        }
        catch (Exception)
        {
            // A callback that threw: the check's problem, and its end is observed above.
        }
        // Not disposed: the check may still register on it, and a source without a timer holds nothing.
    }
}
