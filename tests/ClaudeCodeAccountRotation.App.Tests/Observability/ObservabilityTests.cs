using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Observability;

public sealed class ObservabilityTests
{
    [Fact]
    public void RollingJsonLogProviderEnforcesFileSizeAndCountRetentionCapsAndRedactsSecrets()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ccar-log-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var clock = new TestClock(new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero));
            var options = new ObservabilityOptions(LogMaxFileBytes: 1500, LogMaxFiles: 3);
            using var provider = new RollingJsonLogProvider(tempRoot, options, clock);
            ILogger logger = provider.CreateLogger("TestCategory");

            string secretBearer = "Bearer super-secret-loopback-token-123456";
            string secretApiKey = "sk-ant-" + "api03-test-secret-value-987654";

            for (int index = 0; index < 45; index++)
            {
                logger.Log(LogLevel.Warning, default, $"Log line {index} padding {new string('x', 120)} {secretBearer} {secretApiKey}", null, static (s, _) => s);
            }

            LogRetentionStats stats = provider.GetRetentionStats();
            stats.FileCount.ShouldBeLessThanOrEqualTo(3);
            stats.TotalBytes.ShouldBeLessThanOrEqualTo(stats.MaxTotalBytes);
            stats.FileCount.ShouldBeGreaterThanOrEqualTo(1);

            foreach (string file in Directory.EnumerateFiles(stats.LogDirectory, "leader-*.jsonl"))
            {
                string content = File.ReadAllText(file);
                content.ShouldNotContain("super-secret-loopback-token-123456");
                content.ShouldNotContain(secretApiKey);
                content.ShouldContain("[REDACTED]");
                content.ShouldContain("[REDACTED_KEY]");
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void DiagnosticsRingBufferCapsEntriesCapturesWarningsErrorsAnd409Refusals()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var buffer = new DiagnosticsRingBuffer(new ObservabilityOptions(DiagnosticsRingCapacity: 10), clock);
        using var provider = new DiagnosticsRingLoggerProvider(buffer);
        ILogger logger = provider.CreateLogger("ClaudeCodeAccountRotation.App.Test");

        logger.Log(LogLevel.Information, default, "ignored info line", null, static (s, _) => s);
        buffer.Snapshot().ShouldBeEmpty();

        for (int index = 0; index < 12; index++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            logger.Log(LogLevel.Warning, default, $"Warning {index}", null, static (s, _) => s);
        }

        clock.Advance(TimeSpan.FromSeconds(1));
        buffer.RecordRefusal("AssignEndpoints", "LiveHolderConflict", "held on local/win");

        buffer.TotalRecorded.ShouldBe(13);
        IReadOnlyList<DiagnosticEntry> snap = buffer.Snapshot();
        snap.Count.ShouldBe(10);
        snap[0].Refusal.ShouldBe("LiveHolderConflict");
        snap[0].StatusCode.ShouldBe(409);
        snap[1].Message.ShouldContain("Warning 11");
    }

    [Fact]
    public void AppTelemetryHashesEmailsWhenConfiguredAndPropagatesTraceParent()
    {
        using var hashedTelemetry = new AppTelemetry(new ObservabilityOptions(HashAccountEmailsInMetrics: true));
        using var plainTelemetry = new AppTelemetry(new ObservabilityOptions(HashAccountEmailsInMetrics: false));

        string hashed = hashedTelemetry.AccountTag("Alice@Example.com");
        hashed.ShouldStartWith("sha256:");
        hashed.ShouldNotContain("alice");
        hashed.ShouldBe(hashedTelemetry.AccountTag("alice@example.com"));

        plainTelemetry.AccountTag("Alice@Example.com").ShouldBe("alice@example.com");

        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == AppTelemetry.SourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        using Activity? activity = hashedTelemetry.StartActivity("test.span");
        activity.ShouldNotBeNull();

        using var request = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:48211/api/status");
        AppTelemetry.InjectTraceParent(request);
        request.Headers.Contains("traceparent").ShouldBeTrue();
        request.Headers.GetValues("traceparent").Single().ShouldBe(activity.Id);
    }

    [Fact]
    public async Task OtlpJsonExporterIsInactiveByDefaultAndScrubsSensitiveAttributesWhenEnabled()
    {
        using var disabled = new OtlpJsonExporter(
            new ObservabilityOptions(OtlpEndpoint: null),
            NullLogger<OtlpJsonExporter>.Instance,
            environment: static _ => null);
        disabled.IsEnabled.ShouldBeFalse();

        using var telemetry = new AppTelemetry();
        using var otlp = new OtlpCapture(telemetry);
        otlp.Exporter.IsEnabled.ShouldBeTrue();
        otlp.Exporter.StartListeners();

        using (Activity? span = telemetry.StartActivity("ci.test_export"))
        {
            span?.SetTag("safe.key", "ok");
            span?.SetTag("authorization", "Bearer must-not-export");
            span?.SetTag("cookie", "session=secret");
            span?.SetTag("access_token", "tok-123");
        }

        using var otherHost = new AppTelemetry();
        otherHost.StartActivity("unrelated.host")?.Dispose();
        telemetry.RecordCiRotation("smart_rotate", "REVIEWS");
        await otlp.Exporter.FlushOnceAsync(TestContext.Current.CancellationToken);

        string trace = otlp.Body("/v1/traces");
        trace.ShouldContain("ci.test_export");
        trace.ShouldNotContain("unrelated.host");
        otlp.Posted.ShouldContain(item => item.Uri.AbsolutePath.EndsWith("/v1/metrics", StringComparison.Ordinal));
        foreach ((_, string body) in otlp.Posted)
        {
            body.ShouldNotContain("must-not-export");
            body.ShouldNotContain("session=secret");
            body.ShouldNotContain("tok-123");
        }
    }

    [Fact]
    public async Task OtlpJsonExporterEmitsSumHistogramAndGaugeMetricSemantics()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ccar-otlp-metrics", Guid.NewGuid().ToString("N"));
        try
        {
            DateTimeOffset firstMeasuredAt = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            var clock = new TestClock(firstMeasuredAt);
            using var telemetry = new AppTelemetry();
            using var otlp = new OtlpCapture(telemetry, clock: clock);
            otlp.Exporter.StartListeners();

            var quota = new QuotaState();
            AccountEmail email = AccountEmail.Parse("otlp@example.com").Value;
            quota.RecordSnapshot(new UsageSnapshot(
                email,
                clock.GetUtcNow().AddMinutes(-5),
                QuotaSource.OnDemandRefresh,
                [Weekly(62.5, clock.GetUtcNow().AddDays(3))],
                null));

            using var attribution = new CiLaneAttributionStore(tempRoot);
            telemetry.RegisterGauges(quota, clock, attribution);

            telemetry.RecordCiRotation("smart_rotate", "REVIEWS", 1);
            telemetry.RecordSwitch("local", succeeded: true, elapsedMs: 12.5);
            clock.Advance(TimeSpan.FromSeconds(30));
            DateTimeOffset lastMeasuredAt = clock.GetUtcNow();
            using var otherHost = new AppTelemetry();
            otherHost.RecordCiRotation("smart_rotate", "REVIEWS");
            telemetry.RecordCiRotation("smart_rotate", "REVIEWS", 2);
            telemetry.RecordSwitch("local", succeeded: true, elapsedMs: 80.0);

            await otlp.Exporter.FlushOnceAsync(TestContext.Current.CancellationToken);

            string metricsBody = otlp.Body("/v1/metrics");
            JsonArray metrics = JsonNode.Parse(metricsBody)!["resourceMetrics"]![0]!["scopeMetrics"]![0]!["metrics"]!.AsArray();

            JsonObject counterMetric = metrics.Select(static n => n!.AsObject())
                .Single(static m => m["name"]!.GetValue<string>() == "ci_rotations_total");
            counterMetric.ContainsKey("gauge").ShouldBeFalse();
            JsonObject sumObj = counterMetric["sum"]!.AsObject();
            sumObj["isMonotonic"]!.GetValue<bool>().ShouldBeTrue();
            sumObj["aggregationTemporality"]!.GetValue<int>().ShouldBe(2);
            JsonObject sumPoint = sumObj["dataPoints"]![0]!.AsObject();
            sumPoint["asInt"]!.GetValue<string>().ShouldBe("3");
            sumPoint["startTimeUnixNano"]!.GetValue<string>().ShouldBe(UnixNanoseconds(firstMeasuredAt));
            sumPoint["timeUnixNano"]!.GetValue<string>().ShouldBe(UnixNanoseconds(lastMeasuredAt));

            JsonObject histMetric = metrics.Select(static n => n!.AsObject())
                .Single(static m => m["name"]!.GetValue<string>() == "switch_duration_ms");
            histMetric.ContainsKey("gauge").ShouldBeFalse();
            JsonObject histObj = histMetric["histogram"]!.AsObject();
            histObj["aggregationTemporality"]!.GetValue<int>().ShouldBe(2);
            JsonObject histPoint = histObj["dataPoints"]![0]!.AsObject();
            histPoint["count"]!.GetValue<string>().ShouldBe("2");
            histPoint["startTimeUnixNano"]!.GetValue<string>().ShouldBe(UnixNanoseconds(firstMeasuredAt));
            histPoint["timeUnixNano"]!.GetValue<string>().ShouldBe(UnixNanoseconds(lastMeasuredAt));
            histPoint["sum"]!.GetValue<double>().ShouldBe(92.5);
            histPoint["min"]!.GetValue<double>().ShouldBe(12.5);
            histPoint["max"]!.GetValue<double>().ShouldBe(80.0);
            JsonArray bounds = histPoint["explicitBounds"]!.AsArray();
            JsonArray bucketCounts = histPoint["bucketCounts"]!.AsArray();
            bucketCounts.Count.ShouldBe(bounds.Count + 1);
            bucketCounts[3]!.GetValue<string>().ShouldBe("1");
            bucketCounts[6]!.GetValue<string>().ShouldBe("1");

            JsonObject gaugeMetric = metrics.Select(static n => n!.AsObject())
                .Single(static m => m["name"]!.GetValue<string>() == "account_usage_weekly_percent");
            gaugeMetric.ContainsKey("sum").ShouldBeFalse();
            gaugeMetric.ContainsKey("histogram").ShouldBeFalse();
            string expectedAccountTag = AppTelemetry.FormatAccountTag(email.Value, hashAccountEmails: true);
            JsonObject gaugePoint = gaugeMetric["gauge"]!["dataPoints"]!.AsArray()
                .Select(static n => n!.AsObject())
                .Single(dp => dp["attributes"]!.AsArray()
                    .Any(attr => attr!["key"]!.GetValue<string>() == "account"
                        && attr["value"]!["stringValue"]!.GetValue<string>() == expectedAccountTag));
            gaugePoint["asDouble"]!.GetValue<double>().ShouldBe(62.5);
            gaugePoint["timeUnixNano"]!.GetValue<string>().ShouldBe(UnixNanoseconds(lastMeasuredAt));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CiLaneAttributionStoreAttributesDeltasAcrossRolesPersistsAndPrunesOldBuckets()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ccar-attr-tests", Guid.NewGuid().ToString("N"));
        try
        {
            AccountEmail email = AccountEmail.Parse("ci-pool@example.com").Value;
            CiRole reviews = new("REVIEWS", CiSecretScope.Organization, "octo");
            CiRole evals = new("EVALS", CiSecretScope.Organization, "octo");
            Roster roster = Roster.Empty.With(new RosterEntry(email)
                .ClaimingToken(reviews, new DateOnly(2026, 12, 1), null)
                .ClaimingToken(evals, new DateOnly(2026, 12, 1), null));

            DateTimeOffset resetAt = new(2026, 12, 27, 0, 0, 0, TimeSpan.Zero);
            DateTimeOffset t0 = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
            DateTimeOffset t1 = t0.AddHours(2);
            DateTimeOffset oldDay = t0.AddDays(-40);

            using (var store = new CiLaneAttributionStore(tempRoot))
            {
                await store.RecordCiRunsAsync("LEGACY", 5, oldDay, TestContext.Current.CancellationToken);
                await store.RecordUsageSnapshotAsync(
                    email,
                    new UsageSnapshot(email, t0, QuotaSource.OnDemandRefresh, [Weekly(20.0, resetAt)], null),
                    roster,
                    TestContext.Current.CancellationToken);
                await store.RecordUsageSnapshotAsync(
                    email,
                    new UsageSnapshot(email, t1, QuotaSource.OnDemandRefresh, [Weekly(50.0, resetAt)], null),
                    roster,
                    TestContext.Current.CancellationToken);
                await store.RecordCiRunsAsync("REVIEWS", 3, t1, TestContext.Current.CancellationToken);
            }

            using var reloaded = new CiLaneAttributionStore(tempRoot);
            IReadOnlyList<CiLaneAttributionSummary> summary = reloaded.GetSummary(TimeSpan.FromDays(7), t1);
            summary.Count.ShouldBe(2);
            summary.ShouldContain(item => item.Role == "reviews" && Math.Abs(item.DeltaPercent - 15.0) < 0.01 && Math.Abs(item.PctShare - 50.0) < 0.1 && item.Runs7d == 3);
            summary.ShouldContain(item => item.Role == "evals" && Math.Abs(item.DeltaPercent - 15.0) < 0.01 && Math.Abs(item.PctShare - 50.0) < 0.1);
            summary.ShouldNotContain(item => item.Role == "legacy");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CiLaneAttributionStorePersistsEveryOverlappingUpdate()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ccar-attr-overlap-" + Guid.NewGuid().ToString("N"));
        CancellationToken token = TestContext.Current.CancellationToken;
        DateTimeOffset now = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
        try
        {
            using var store = new CiLaneAttributionStore(tempRoot);
            for (int round = 1; round <= 40; round++)
            {
                await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => store.RecordCiRunsAsync("reviews", 1, now, token), token)));
                using var reloaded = new CiLaneAttributionStore(tempRoot);
                reloaded.GetSummary(TimeSpan.FromDays(7), now).ShouldHaveSingleItem().Runs7d.ShouldBe(round * 8);
            }
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task CiLaneAttributionStoreReadsAroundWronglyTypedFields()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ccar-attr-types-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(tempRoot, CiLaneAttributionStore.FileName),
                """
                {
                  "buckets": [
                    { "day": 20261220, "role": "evals", "deltaPercent": 5, "runs": 1 },
                    { "day": "2026-12-20", "role": "reviews", "deltaPercent": 12.5, "runs": "3" }
                  ],
                  "watermarks": { "a@example.com": { "weeklyPercent": "10", "capturedAt": 1, "roles": [1, "reviews"] } }
                }
                """,
                TestContext.Current.CancellationToken);

            using var store = new CiLaneAttributionStore(tempRoot);
            CiLaneAttributionSummary summary = store
                .GetSummary(TimeSpan.FromDays(7), new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero))
                .ShouldHaveSingleItem();
            summary.Role.ShouldBe("reviews");
            summary.DeltaPercent.ShouldBe(12.5);
            summary.Runs7d.ShouldBe(0);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void AppTelemetryObservableGaugesReportWeeklyUsageStalenessAndAttribution()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ccar-gauge-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var clock = new TestClock(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
            var quota = new QuotaState();
            AccountEmail email = AccountEmail.Parse("gauge@example.com").Value;
            quota.RecordSnapshot(new UsageSnapshot(
                email,
                clock.GetUtcNow().AddMinutes(-10),
                QuotaSource.OnDemandRefresh,
                [Weekly(62.5, clock.GetUtcNow().AddDays(3))],
                null));

            using var attribution = new CiLaneAttributionStore(tempRoot);
            using var telemetry = new AppTelemetry(new ObservabilityOptions(HashAccountEmailsInMetrics: true));
            telemetry.RegisterGauges(quota, clock, attribution);

            Dictionary<string, double> observed = [];
            using var listener = new MeterListener
            {
                InstrumentPublished = (instrument, l) =>
                {
                    if (ReferenceEquals(instrument.Meter, telemetry.Meter))
                    {
                        l.EnableMeasurementEvents(instrument);
                    }
                },
            };
            listener.SetMeasurementEventCallback<double>((instrument, value, _, _) => observed[instrument.Name] = value);
            listener.Start();
            listener.RecordObservableInstruments();

            observed["account_usage_weekly_percent"].ShouldBe(62.5);
            observed["account_staleness_seconds"].ShouldBe(600.0);

            attribution.Dispose();
            attribution.GetSummary(TimeSpan.FromDays(7), clock.GetUtcNow()).ShouldBeEmpty();
            listener.RecordObservableInstruments();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task HostShutdownDisposesAppTelemetrySoPriorAppsDoNotLeakObservableGauges()
    {
        Meter meter;
        await using (var factory = new AppFactory())
        {
            using HttpClient client = factory.CreateClient();
            using HttpResponseMessage health = await client.GetAsync(new Uri("/healthz", UriKind.Relative), TestContext.Current.CancellationToken);
            health.StatusCode.ShouldBe(HttpStatusCode.OK);
            meter = factory.Services.GetRequiredService<AppTelemetry>().Meter;
            PublishedInstruments(meter).ShouldContain("account_usage_weekly_percent");
        }

        PublishedInstruments(meter).ShouldBeEmpty();
    }

    private static List<string> PublishedInstruments(Meter meter)
    {
        List<string> names = [];
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, _) =>
            {
                if (ReferenceEquals(instrument.Meter, meter))
                {
                    names.Add(instrument.Name);
                }
            },
        };
        listener.Start();
        return names;
    }

    private static string UnixNanoseconds(DateTimeOffset instant) =>
        (instant.ToUnixTimeMilliseconds() * 1_000_000).ToString(CultureInfo.InvariantCulture);

    private static UsageLimit Weekly(double percent, DateTimeOffset resetsAt) =>
        new("seven_day", LimitKind.WeeklyAll, null, percent, null, resetsAt, null, IsActive: true);
}
