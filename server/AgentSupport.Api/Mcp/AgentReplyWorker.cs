using AgentSupport.Api.Hosting;
using AgentSupport.Api.Workers;
using AgentSupport.Core.Agents;
using AgentSupport.Core.Logging;
using ILoggerFactory = AgentSupport.Core.Logging.ILoggerFactory;

namespace AgentSupport.Api.Mcp;

/// <summary>
/// The send hold's release (decision 0006): every second, each held agent reply whose stored instant has passed is
/// written as the agent's message (or ends failed, with why), and each released reply not yet fanned out goes to its
/// transports. The hold is that stored instant, not this timer: a restart or a deploy neither drops a reply nor sends it
/// early, it goes at the first pass after its instant. Stop locks the same row the release does, so one of them wins.
/// </summary>
public sealed class AgentReplyWorker(SupportDatabaseConnection database, SupportAgentStore agents, AgentDesk desk, ILoggerFactory loggerFactory)
    : PeriodicWorker(database, loggerFactory)
{
    protected override TimeSpan Interval => TimeSpan.FromSeconds(1);
    protected override string Name => "Agent reply release";

    public override async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        foreach (var (tenantId, replyId, released) in await agents.DueAsync(50, cancellationToken))
        {
            try
            {
                if (!released)
                {
                    var result = await desk.ReleaseAsync(tenantId, replyId, cancellationToken);
                    if (result.State == "failed")
                        Logger.Log(LogLevel.Info, $"An agent's held reply {replyId:D} couldn't go out: {result.Outcome}.");
                }
                else
                {
                    var reply = await agents.ReplyAsync(tenantId, replyId, cancellationToken);
                    if (reply is not null)
                        await desk.FanOutReleasedAsync(tenantId, replyId,
                            new AgentReleaseResult(reply.State, reply.ReleasedTicketNumber ?? reply.TicketNumber, reply.MessageId, reply.Outcome), cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One row's failure never holds the rest; it comes back on the next pass.
                Logger.Log(LogLevel.Info, ex, $"Agent reply {replyId:D}: release pass failed; retried next pass.");
            }
        }
    }
}
