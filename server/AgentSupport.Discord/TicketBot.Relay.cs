using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using AgentSupport.Client;
using AgentSupport.Client.Wire;

namespace AgentSupport.Discord;

public sealed partial class TicketBot
{
    /// <summary>When a channel was first heard gone: a second "gone" a poll later is the verdict (one miss is not).</summary>
    private readonly ConcurrentDictionary<ulong, DateTimeOffset> _goneOnce = new();

    /// <summary>
    /// One pass of the relay over every community whose Discord messages are this application's: web replies go to their
    /// ticket's channel (once, by the delivery's nonce), and a ticket closed on the web has its log entry, its transcript
    /// and its channel removed. Every outcome is reported: delivered, deferred when there was no answer ("don't drop,
    /// resync"), or failed only on an answer. Answers how many deliveries it handled.
    /// </summary>
    public async Task<int> RelayOnceAsync(CancellationToken ct)
    {
        await FlushFactsAsync(ct);
        var handled = 0;
        foreach (var community in _communities.Values)
        {
            if (!community.Resolution.DeliveriesOwned) continue;
            IReadOnlyList<ClaimedDelivery> claimed;
            try
            {
                claimed = await community.Client.ClaimDeliveriesAsync(_options.ApplicationId, 10, ct);
            }
            catch (SupportServiceException ex)
            {
                _log.Info($"The relay couldn't claim for community {community.Resolution.TenantKey}: {ex.Message}");
                continue;
            }
            foreach (var delivery in claimed)
            {
                await DeliverAsync(community, delivery, ct);
                handled++;
            }
        }
        return handled;
    }

    private async Task DeliverAsync(Community community, ClaimedDelivery d, CancellationToken ct)
    {
        try
        {
            if (d.Kind == "channel_close")
            {
                await CloseFromWebAsync(community, d, ct);
                return;
            }
            if (d.ChannelMessage is not { } m)
            {
                await community.Client.MarkFailedAsync(d.Id, "payload_unreadable", retryable: false, ct);
                return;
            }
            var url = community.TicketUrl(m.TicketNumber);
            var files = new List<DiscordFile>();
            var skipped = 0;
            foreach (var attachmentId in m.AttachmentIds)
            {
                try
                {
                    await using var file = await community.Client.OpenDeliveryFileAsync(d.Id, attachmentId, ct);
                    if (file.Length > _options.MaxFileBytes) { skipped++; continue; }
                    using var buffer = new MemoryStream();
                    await file.Content.CopyToAsync(buffer, ct);
                    if (buffer.Length > _options.MaxFileBytes) { skipped++; continue; }
                    files.Add(new DiscordFile(file.FileName ?? "file", buffer.ToArray(), file.ContentType));
                }
                catch (Exception ex) when (ex is SupportServiceException or IOException)
                {
                    await community.Client.DeferDeliveryAsync(d.Id, DeliveryReasons.ForFileRead(ex), ct);
                    return;
                }
            }
            var text = TicketText.Relay(m, url);
            if (skipped > 0) text = TicketText.Fit(text + "\n(A file too large for Discord is on the web ticket.)", url);
            var body = new JsonObject
            {
                ["content"] = text,
                ["allowed_mentions"] = TicketText.NoMentions(),
                ["nonce"] = d.Nonce,
                ["enforce_nonce"] = true,
            };
            ulong sent;
            try
            {
                sent = await _discord.SendMessageAsync(d.ChannelId, body, files, ct);
            }
            catch (DiscordRestException archived) when (archived.Code == 50083)
            {
                // A thread closed and archived, then reopened on the web: it is brought back for the reply.
                await _discord.ModifyChannelAsync(d.ChannelId, new JsonObject { ["archived"] = false, ["locked"] = false }, ct);
                sent = await _discord.SendMessageAsync(d.ChannelId, body, files, ct);
            }
            _goneOnce.TryRemove(d.ChannelId, out _);
            await community.Client.MarkDeliveredAsync(d.Id, sent, ct);
            await ProblemAsync(community.GuildId, "relay_refused", null, ct);
        }
        catch (DiscordRestException ex) when (ex.RateLimited)
        {
            await DeferQuietlyAsync(community, d, DeliveryReasons.RateLimited, ct);
        }
        catch (DiscordRestException ex) when (ex.UnknownChannel)
        {
            // Gone means heard twice, a poll apart: the first miss waits, the second ends the channel (not the ticket).
            if (_goneOnce.TryAdd(d.ChannelId, DateTimeOffset.UtcNow))
                await DeferQuietlyAsync(community, d, "channel_unconfirmed", ct);
            else
            {
                _goneOnce.TryRemove(d.ChannelId, out _);
                _ticketChannels.TryRemove(d.ChannelId, out _);
                await ReportQuietlyAsync(() => community.Client.MarkFailedAsync(d.Id, DeliveryReasons.ChannelGone, retryable: false, ct));
            }
        }
        catch (DiscordRestException ex) when (ex.Refused)
        {
            await ProblemAsync(community.GuildId, "relay_refused",
                "The bot can't post in a ticket's channel, so web replies wait. Give it View Channel, Send Messages and Attach Files there.", ct);
            await DeferQuietlyAsync(community, d, DeliveryReasons.BotRefused, ct);
        }
        catch (DiscordRestException ex)
        {
            // Discord refused this message itself: one counted attempt (1, 5, 10, 15 minutes apart, five at most).
            _log.Warning($"Discord refused a relayed message ({ex.Status} {ex.Code}).", ex);
            await ReportQuietlyAsync(() => community.Client.MarkFailedAsync(d.Id, "discord_refused", retryable: true, ct));
        }
        catch (DiscordNoAnswerException)
        {
            await DeferQuietlyAsync(community, d, DeliveryReasons.NoAnswer, ct);
        }
        catch (SupportServiceException ex)
        {
            // The service didn't take the report: the lease hands the delivery back, and its nonce makes the repeat safe.
            _log.Info($"A relay report wasn't taken: {ex.Message}");
        }
    }

    /// <summary>A ticket closed on the web: its log entry and transcript, then its channel (deleted) or thread (archived).</summary>
    private async Task CloseFromWebAsync(Community community, ClaimedDelivery d, CancellationToken ct)
    {
        var number = d.ChannelClose?.TicketNumber ?? 0;
        if (number > 0) await LogCloseAsync(community, number, "Ticket closed", "Closed on the web desk.", ct);
        await RemoveTicketChannelAsync(community, d.ChannelId, ct);
        _ticketChannels.TryRemove(d.ChannelId, out _);
        await community.Client.MarkDeliveredAsync(d.Id, d.ChannelId, ct);
    }

    private async Task DeferQuietlyAsync(Community community, ClaimedDelivery d, string reason, CancellationToken ct) =>
        await ReportQuietlyAsync(() => community.Client.DeferDeliveryAsync(d.Id, reason, ct));

    private async Task ReportQuietlyAsync(Func<Task> report)
    {
        try
        {
            await report();
        }
        catch (SupportServiceException ex)
        {
            _log.Info($"A relay report wasn't taken: {ex.Message}");
        }
    }
}
