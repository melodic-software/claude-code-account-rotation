using System.Diagnostics;
using ClaudeCodeAccountRotation.App.Observability;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace ClaudeCodeAccountRotation.App.Tests.Observability;

public sealed class ObservabilitySharedPartsTests
{
    private static readonly DateTimeOffset _start = new(2026, 12, 24, 9, 0, 0, TimeSpan.Zero);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void LocalSpanRingScrubsActivityTagsAndEventsAndDropsNullAndBlankValues()
    {
        LocalSpanRingBuffer ring = new();
        using var activity = new Activity("shared.parts");
        activity.SetIdFormat(ActivityIdFormat.W3C);
        activity.Start();
        activity.SetTag("count", 1.5);
        activity.SetTag("authorization", "hidden");
        activity.AddTag("missing", null);
        activity.SetTag("note", "Bearer abcdefghijklmnop");
        activity.AddEvent(new ActivityEvent("Bearer abcdefghijklmnop", _start, new ActivityTagsCollection
        {
            ["cookie"] = "hidden",
            ["attempt"] = 2,
        }));
        activity.SetStatus(ActivityStatusCode.Error, "  ");
        activity.Stop();

        ring.Record(activity);

        LocalSpanRecord span = ring.Snapshot().Single();
        span.StatusDescription.ShouldBeNull();
        span.Attributes.ShouldBe(new Dictionary<string, string>
        {
            ["count"] = "1.5",
            ["note"] = "Bearer [REDACTED]",
        });
        LocalSpanEvent recorded = span.Events.Single();
        recorded.Name.ShouldBe("Bearer [REDACTED]");
        recorded.Timestamp.ShouldBe(_start);
        recorded.Attributes.ShouldBe(new Dictionary<string, string> { ["attempt"] = "2" });
    }

    [Fact]
    public void OperatorActionRingNumbersEntriesAndKeepsTheNewestWhenItWraps()
    {
        OperatorActionRing ring = new(OperatorActionRing.MinCapacity);
        for (int index = 1; index <= OperatorActionRing.MinCapacity + 2; index++)
        {
            ring.Record(Entry(index % 2 == 0 ? "even" : "odd"));
        }

        ring.TotalRecorded.ShouldBe(18);
        ring.Snapshot().Count.ShouldBe(OperatorActionRing.MinCapacity);
        ring.Snapshot(limit: 2).Select(static entry => entry.ActionId).ShouldBe(["act-18", "act-17"]);
        ring.Snapshot(limit: 2, traceId: " ODD ").Select(static entry => entry.ActionId).ShouldBe(["act-17", "act-15"]);
        ring.Snapshot().Select(static entry => entry.ActionId).Last().ShouldBe("act-3");
        ring.Record(Entry("odd") with { ActionId = " custom " }).ActionId.ShouldBe("custom");
        ring.Record(Entry("odd")).ActionId.ShouldBe("act-20");
    }

    [Fact]
    public async Task HealthCheckCountsBufferedEntriesAndRecentErrors()
    {
        var clock = new TestClock(_start);
        DiagnosticsRingBuffer ring = new(clock: clock);
        ring.Record(new DiagnosticEntry(_start, "error", "test", "old"));
        clock.Advance(TimeSpan.FromMinutes(20));
        ring.Record(new DiagnosticEntry(clock.GetUtcNow(), "ERROR", "test", "new"));
        ring.Record(new DiagnosticEntry(clock.GetUtcNow(), "warning", "test", "newest"));

        HealthCheckResult result = await new DiagnosticsHealthCheck(ring).CheckHealthAsync(new HealthCheckContext(), Token);

        result.Data["ringBufferCount"].ShouldBe(3);
        result.Data["recentErrors15m"].ShouldBe(1);
    }

    private static OperatorActionEntry Entry(string traceId) => new()
    {
        Timestamp = _start,
        TraceId = traceId,
        Actor = "ui",
        Action = "test",
        Method = "post",
        Path = "/test",
        StatusCode = 200,
        DurationMs = 1,
        Outcome = "ok",
        Summary = "test",
    };
}
