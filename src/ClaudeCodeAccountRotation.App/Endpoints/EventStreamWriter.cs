using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Observability;
using Microsoft.AspNetCore.Http;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal sealed record LastEvent(string? Epoch, long Sequence);

internal sealed class EventStreamWriter(HttpResponse response, AppEventBus eventBus, TimeProvider clock)
{
    public async Task<long> WriteUnseenEventsAsync(
        AppEventBus.EventSubscription subscription,
        long lastSentSequence,
        CancellationToken cancellationToken)
    {
        while (subscription.Reader.TryRead(out AppEvent? evt))
        {
            if (evt.Sequence <= lastSentSequence)
            {
                continue;
            }

            if (evt.Sequence > lastSentSequence + 1)
            {
                lastSentSequence = await ResumeAfterAsync(new LastEvent(eventBus.Epoch, lastSentSequence), cancellationToken);
                if (evt.Sequence <= lastSentSequence)
                {
                    continue;
                }
            }

            await WriteEventAsync(evt, cancellationToken);
            lastSentSequence = evt.Sequence;
        }

        return lastSentSequence;
    }

    private async Task<long> ResumeAfterAsync(
        LastEvent last,
        CancellationToken cancellationToken)
    {
        AppEventBus.EventReplayResult replayResult = eventBus.Since(last.Sequence, last.Epoch);
        if (replayResult.ResyncRequired)
        {
            await WriteResyncRequiredAsync(last.Sequence, replayResult, cancellationToken);
            return replayResult.LatestSequence;
        }

        long lastSent = last.Sequence;
        foreach (AppEvent missed in replayResult.Events)
        {
            await WriteEventAsync(missed, cancellationToken);
            lastSent = missed.Sequence;
        }

        return lastSent;
    }

    public async Task<long?> ReplayRecentAsync(
        long startSequence,
        LastEvent? lastEvent,
        int? replay,
        CancellationToken cancellationToken)
    {
        try
        {
            await WriteCommentAsync("connected", cancellationToken);

            if (lastEvent is not null)
            {
                return await ResumeAfterAsync(lastEvent, cancellationToken);
            }

            long lastSent = startSequence;
            IEnumerable<AppEvent> recent = replay is int count and > 0 ? eventBus.Recent(Math.Min(count, 100)) : [];
            foreach (AppEvent past in recent)
            {
                await WriteEventAsync(past, cancellationToken);
                lastSent = Math.Max(lastSent, past.Sequence);
            }

            return lastSent;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private Task WriteResyncRequiredAsync(
        long lastEventId,
        AppEventBus.EventReplayResult replayResult,
        CancellationToken cancellationToken)
    {
        AppEvent resync = new(
            replayResult.LatestSequence,
            AppEventTypes.ResyncRequired,
            clock.GetUtcNow(),
            new JsonObject
            {
                ["lastEventId"] = lastEventId,
                ["latestSequence"] = replayResult.LatestSequence,
                ["epoch"] = eventBus.Epoch,
                ["reason"] = replayResult.Reason,
            });
        return WriteEventAsync(resync, cancellationToken);
    }

    private async Task WriteEventAsync(
        AppEvent evt,
        CancellationToken cancellationToken)
    {
        string frame = $"id: {eventBus.FormatEventId(evt.Sequence)}\nevent: {evt.Type}\ndata: {evt.ToJson().ToJsonString()}\n\n";
        await response.WriteAsync(frame, cancellationToken);
        await response.Body.FlushAsync(cancellationToken);
    }

    public async Task WriteCommentAsync(string comment, CancellationToken cancellationToken)
    {
        await response.WriteAsync(": " + comment + "\n\n", cancellationToken);
        await response.Body.FlushAsync(cancellationToken);
    }
}
