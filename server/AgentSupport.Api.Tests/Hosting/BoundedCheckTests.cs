using System.Diagnostics;
using AgentSupport.Api.Hosting;
using Xunit;

namespace AgentSupport.Api.Tests.Hosting;

/// <summary>
/// The check behind the engine's readiness: it always answers within its deadline, whatever the question does, and only an
/// answer in time is a yes: a readiness request that hung would hold every caller behind it, a deployment gate included.
/// </summary>
public sealed class BoundedCheckTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(2);

    private static async Task<(BoundedCheckResult Result, TimeSpan Took)> TimedAsync(BoundedCheck check)
    {
        var started = Stopwatch.GetTimestamp();
        var result = await check.RunAsync().WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        return (result, Stopwatch.GetElapsedTime(started));
    }

    /// <summary>The gap it closes: the part before the first await ran on the caller's thread, outside every timeout, and the
    /// callers behind it queued without a limit.</summary>
    [Fact]
    public async Task A_check_that_blocks_before_it_returns_its_task_holds_neither_the_first_caller_nor_the_next()
    {
        using var release = new ManualResetEventSlim();
        var check = new BoundedCheck("t", Deadline, TimeSpan.Zero, _ => { release.Wait(); return Task.FromResult(true); });
        try
        {
            var answers = await Task.WhenAll(TimedAsync(check), TimedAsync(check), TimedAsync(check));

            Assert.All(answers, a =>
            {
                Assert.False(a.Result.Passed);
                Assert.Equal(BoundedCheck.Overdue, a.Result.Failure);
                Assert.True(a.Took < Deadline + Slack, $"answered after {a.Took}");
            });
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task A_late_yes_is_a_no_and_an_earlier_yes_is_not_served_past_its_window()
    {
        var answerNow = true;
        var late = new TaskCompletionSource<bool>();
        var check = new BoundedCheck("t", Deadline, TimeSpan.Zero, _ => answerNow ? Task.FromResult(true) : late.Task);

        Assert.True((await TimedAsync(check)).Result.Passed);

        answerNow = false; // the dependency goes silent
        Assert.False((await TimedAsync(check)).Result.Passed);

        late.SetResult(true); // and answers after the deadline: that run's verdict stays a no
        answerNow = true;
        Assert.True((await TimedAsync(check)).Result.Passed); // the next run asks again
    }

    [Fact]
    public async Task Cancelling_an_overdue_check_never_delays_the_answer()
    {
        using var release = new ManualResetEventSlim();
        var told = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Npgsql's own shape: its cancellation callback opens a connection, synchronously.
        var check = new BoundedCheck("t", Deadline, TimeSpan.Zero, token =>
        {
            token.Register(() => { told.TrySetResult(); release.Wait(); });
            return new TaskCompletionSource<bool>().Task;
        });
        try
        {
            var (result, took) = await TimedAsync(check);

            Assert.Equal(BoundedCheck.Overdue, result.Failure);
            Assert.True(took < Deadline + Slack, $"answered after {took}");
            await told.Task.WaitAsync(Slack, TestContext.Current.CancellationToken); // and the check was told to stop
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task Checks_that_never_end_stop_being_started_and_the_answer_recovers_once_one_ends()
    {
        using var release = new ManualResetEventSlim();
        var started = 0;
        var check = new BoundedCheck("t", TimeSpan.FromMilliseconds(30), TimeSpan.Zero, _ =>
        {
            if (Interlocked.Increment(ref started) <= BoundedCheck.MaxOverdue) release.Wait();
            return Task.FromResult(true);
        });
        try
        {
            for (var i = 0; i < BoundedCheck.MaxOverdue; i++)
                Assert.Equal(BoundedCheck.Overdue, (await TimedAsync(check)).Result.Failure);

            Assert.Equal(BoundedCheck.Stuck, (await TimedAsync(check)).Result.Failure);
            Assert.Equal(BoundedCheck.MaxOverdue, Volatile.Read(ref started));
        }
        finally
        {
            release.Set();
        }

        var waited = Stopwatch.StartNew();
        while (!(await TimedAsync(check)).Result.Passed && waited.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.True((await TimedAsync(check)).Result.Passed);
    }

    [Fact]
    public async Task A_check_that_throws_is_a_no_that_names_the_type_and_each_change_is_told_once()
    {
        var up = false;
        var otherReason = false;
        var told = new List<(bool Passed, bool Flipped)>();
        var check = new BoundedCheck("t", Deadline, TimeSpan.Zero,
            _ => up ? Task.FromResult(true) : throw (otherReason
                ? new InvalidOperationException("wrong password") // the same type: only the message tells them apart
                : new InvalidOperationException("Host=prod;Password=x")),
            (result, flipped) => { lock (told) told.Add((result.Passed, flipped)); });

        var first = (await TimedAsync(check)).Result;
        _ = await TimedAsync(check);
        await ToldAsync(1);
        otherReason = true;
        _ = await TimedAsync(check);
        await ToldAsync(2);
        up = true;
        _ = await TimedAsync(check);
        _ = await TimedAsync(check);

        Assert.Equal(nameof(InvalidOperationException), first.Failure);
        await ToldAsync(3);
        // A no, another reason for the same no, a yes. The repeats in between say nothing.
        Assert.Equal([(false, true), (false, false), (true, true)], Told());

        (bool, bool)[] Told() { lock (told) return [.. told]; }

        async Task ToldAsync(int count)
        {
            var waited = Stopwatch.StartNew();
            while (Told().Length < count && waited.Elapsed < TimeSpan.FromSeconds(5))
                await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }
}
