using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.Core.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Observability;

public sealed class ObservabilitySharedPartsTests
{
    private static readonly DateTimeOffset _start = new(2026, 12, 24, 9, 0, 0, TimeSpan.Zero);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OtlpExporterKeepsEachSignalAndMetricKindInItsOwnEnvelope()
    {
        Dictionary<string, string> posted = new(StringComparer.Ordinal);
        using var handler = new RecordingHandler(posted);
        using var exporter = new OtlpJsonExporter(
            new ObservabilityOptions(OtlpEndpoint: "http://127.0.0.1:4318"),
            NullLogger<OtlpJsonExporter>.Instance,
            environment: static _ => null,
            clientFactory: () => new HttpClient(handler, disposeHandler: false),
            clock: new TestClock(_start));
        exporter.StartListeners();

        string prefix = "shared_parts_" + Guid.NewGuid().ToString("N");
        using var meter = new Meter(AppTelemetry.SourceName);
        Counter<long> counter = meter.CreateCounter<long>(prefix + "_sum", "runs", "Sum text");
        counter.Add(2);
        counter.Add(3);
        meter.CreateHistogram<double>(prefix + "_histogram", "ms", "Histogram text").Record(7.5);
        _ = meter.CreateObservableGauge(prefix + "_gauge", static () => 1.5, "%", "Gauge text");
        exporter.EnqueueLog(LogLevel.Warning, "SharedParts", "shared-parts-log", _start);
        await exporter.FlushOnceAsync(Token);

        string stamp = ((_start.UtcTicks - DateTime.UnixEpoch.Ticks) * 100L).ToString(System.Globalization.CultureInfo.InvariantCulture);
        JsonObject metrics = JsonNode.Parse(posted["/v1/metrics"])!.AsObject();
        metrics.Select(static pair => pair.Key).ShouldBe(["resourceMetrics"]);
        JsonObject scope = metrics["resourceMetrics"]![0]!["scopeMetrics"]![0]!.AsObject();
        scope.Select(static pair => pair.Key).ShouldBe(["scope", "metrics"]);
        string MetricText(string suffix) => scope["metrics"]!.AsArray()
            .Single(metric => metric!["name"]!.GetValue<string>() == prefix + suffix)!
            .ToJsonString();

        MetricText("_sum").ShouldBe(
            $$$$"""{"name":"{{{{prefix}}}}_sum","description":"Sum text","unit":"runs","sum":{"dataPoints":[{"startTimeUnixNano":"{{{{stamp}}}}","timeUnixNano":"{{{{stamp}}}}","attributes":[],"asInt":"5"}],"aggregationTemporality":2,"isMonotonic":true}}""");
        MetricText("_histogram").ShouldBe(
            $$$$"""{"name":"{{{{prefix}}}}_histogram","description":"Histogram text","unit":"ms","histogram":{"dataPoints":[{"startTimeUnixNano":"{{{{stamp}}}}","timeUnixNano":"{{{{stamp}}}}","count":"1","sum":7.5,"min":7.5,"max":7.5,"bucketCounts":["0","0","1","0","0","0","0","0","0","0","0","0","0","0","0","0"],"explicitBounds":[0,5,10,25,50,75,100,250,500,750,1000,2500,5000,7500,10000],"attributes":[]}],"aggregationTemporality":2}}""");
        MetricText("_gauge").ShouldBe(
            $$$$"""{"name":"{{{{prefix}}}}_gauge","description":"Gauge text","unit":"%","gauge":{"dataPoints":[{"timeUnixNano":"{{{{stamp}}}}","attributes":[],"asDouble":1.5}]}}""");

        JsonObject logScope = JsonNode.Parse(posted["/v1/logs"])!["resourceLogs"]![0]!["scopeLogs"]![0]!.AsObject();
        logScope.Select(static pair => pair.Key).ShouldBe(["scope", "logRecords"]);
        logScope["logRecords"]!.AsArray().Count.ShouldBe(1);
    }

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

    private sealed class RecordingHandler(Dictionary<string, string> posted) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            posted[request.RequestUri!.AbsolutePath] = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
