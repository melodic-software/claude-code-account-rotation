using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Observability;

public sealed class ZeroBlackBoxObservabilityTests
{
    private const int TestPort = 48211;
    private const int SmallRingCapacity = 500;
    private const int OversizedBodyLength = 17 * 1024;
    private const int ExpectedTraceIdLength = 32;
    private const int ExpectedSpanIdLength = 16;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void AppTelemetryAlwaysCreatesW3CTraceIdsLocallyAndCapturesScrubbedSpansInRingBuffer()
    {
        var spanRing = new LocalSpanRingBuffer(SmallRingCapacity);
        using var telemetry = new AppTelemetry(new ObservabilityOptions(OtlpEndpoint: null), spanRing);
        string? capturedTraceId;
        string? childSpanId;
        string? parentSpanId;

        using (Activity? parent = telemetry.StartActivity("local.parent.op"))
        {
            parent.ShouldNotBeNull();
            parent.TraceId.ShouldNotBe(default);
            parent.SpanId.ShouldNotBe(default);
            capturedTraceId = parent.TraceId.ToString();
            parentSpanId = parent.SpanId.ToString();
            capturedTraceId.Length.ShouldBe(ExpectedTraceIdLength);
            parentSpanId.Length.ShouldBe(ExpectedSpanIdLength);

            parent.SetTag("safe.tag", "value-ok");
            parent.SetTag("authorization", "Bearer must-strip-header-123456");
            parent.SetTag("detail", "token sk-ant-api03-secret-999999 leaked");
            parent.AddEvent(new ActivityEvent("step.done", tags: new ActivityTagsCollection
            {
                ["info"] = "Bearer hidden-event-token-999999",
                ["password"] = "super-secret-password",
            }));
            parent.SetStatus(ActivityStatusCode.Error, "failed with Bearer err-secret-token-999999");

            using Activity? child = telemetry.StartActivity("local.child.op", ActivityKind.Client);
            child.ShouldNotBeNull();
            child.TraceId.ToString().ShouldBe(capturedTraceId);
            child.ParentSpanId.ToString().ShouldBe(parentSpanId);
            childSpanId = child.SpanId.ToString();
            child.SetStatus(ActivityStatusCode.Ok);
        }

        IReadOnlyList<LocalSpanRecord> spans = spanRing.Snapshot(limit: 10, traceId: capturedTraceId);
        spans.Count.ShouldBe(2);

        LocalSpanRecord recordedParent = spans.Single(s => s.SpanId == parentSpanId);
        recordedParent.Name.ShouldBe("local.parent.op");
        recordedParent.Status.ShouldBe("error");
        recordedParent.StatusDescription.ShouldNotBeNull();
        recordedParent.StatusDescription.ShouldContain("[REDACTED]");
        recordedParent.StatusDescription.ShouldNotContain("err-secret-token-999999");
        recordedParent.Attributes["safe.tag"].ShouldBe("value-ok");
        recordedParent.Attributes.ContainsKey("authorization").ShouldBeFalse();
        recordedParent.Attributes["detail"].ShouldContain("[REDACTED_KEY]");
        recordedParent.Events.Count.ShouldBe(1);
        recordedParent.Events[0].Attributes.ContainsKey("password").ShouldBeFalse();
        recordedParent.Events[0].Attributes["info"].ShouldContain("[REDACTED]");

        LocalSpanRecord recordedChild = spans.Single(s => s.SpanId == childSpanId);
        recordedChild.ParentSpanId.ShouldBe(parentSpanId);
        recordedChild.Kind.ShouldBe("client");
        recordedChild.Status.ShouldBe("ok");

        using var aspNetSource = new ActivitySource("Microsoft.AspNetCore");
        string? aspNetTraceId;
        using (Activity? aspNetActivity = aspNetSource.StartActivity("Microsoft.AspNetCore.HttpRequestIn"))
        {
            aspNetActivity.ShouldNotBeNull();
            aspNetTraceId = aspNetActivity.TraceId.ToString();
        }

        spanRing.Snapshot(limit: 5, traceId: aspNetTraceId).ShouldHaveSingleItem();
    }

    [Fact]
    public void RollingJsonLogProviderAndDiagnosticsRingBufferCaptureTraceAndSpanIdsAndFilterLogs()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ccar-trace-logs-" + Guid.NewGuid().ToString("N"));
        try
        {
            var clock = new TestClock(new DateTimeOffset(2026, 12, 24, 5, 0, 0, TimeSpan.Zero));
            using var telemetry = new AppTelemetry();
            using var logProvider = new RollingJsonLogProvider(tempRoot, new ObservabilityOptions(), clock);
            var diagnostics = new DiagnosticsRingBuffer(new ObservabilityOptions(), clock);
            ILogger logger = logProvider.CreateLogger("ClaudeCodeAccountRotation.App.TraceTest");

            string traceA;
            string spanA;
            using (Activity? actA = telemetry.StartActivity("trace.a"))
            {
                actA.ShouldNotBeNull();
                traceA = actA.TraceId.ToString();
                spanA = actA.SpanId.ToString();

                logger.Log(LogLevel.Warning, default, "Correlated warning with Bearer super-secret-value-123456", null, static (s, _) => s);
                diagnostics.Record(new DiagnosticEntry(clock.GetUtcNow(), "warning", "TraceTest", "Diagnostic warning"));
            }

            string traceB;
            using (Activity? actB = telemetry.StartActivity("trace.b"))
            {
                actB.ShouldNotBeNull();
                traceB = actB.TraceId.ToString();
                logger.Log(LogLevel.Error, default, "Correlated error in trace B", null, static (s, _) => s);
            }

            DiagnosticEntry diag = diagnostics.Snapshot().ShouldHaveSingleItem();
            diag.TraceId.ShouldBe(traceA);
            diag.SpanId.ShouldBe(spanA);

            IReadOnlyList<JsonObject> byTraceA = logProvider.ReadRecentEntries(limit: 10, traceId: traceA);
            byTraceA.Count.ShouldBe(1);
            byTraceA[0]["traceId"]!.GetValue<string>().ShouldBe(traceA);
            byTraceA[0]["spanId"]!.GetValue<string>().ShouldBe(spanA);
            byTraceA[0]["message"]!.GetValue<string>().ShouldContain("[REDACTED]");
            byTraceA[0]["message"]!.GetValue<string>().ShouldNotContain("super-secret-value-123456");

            IReadOnlyList<JsonObject> errorsOnly = logProvider.ReadRecentEntries(limit: 10, level: "error", category: "TraceTest");
            errorsOnly.Count.ShouldBe(1);
            errorsOnly[0]["traceId"]!.GetValue<string>().ShouldBe(traceB);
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
    public async Task RequestTelemetryMiddlewareEchoesTraceHeadersLogsMutationsFailuresSlowReadsAndStaysQuietOnPolling()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 24, 6, 0, 0, TimeSpan.Zero));
        var spanRing = new LocalSpanRingBuffer();
        using var telemetry = new AppTelemetry(spanRingBuffer: spanRing);
        var actionRing = new OperatorActionRing();
        var logs = new RecordingLogger<RequestTelemetryMiddleware>();

        string incomingTraceId = "4bf92f3577b34da6a3ce929d0e0e4736";
        string incomingParentSpan = "00f067aa01234567";
        string incomingTraceParent = $"00-{incomingTraceId}-{incomingParentSpan}-01";

        RequestTelemetryMiddleware fastGetMiddleware = new(
            ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            logs,
            telemetry,
            actionRing,
            clock);

        var pollContext = new DefaultHttpContext();
        pollContext.Request.Method = HttpMethods.Get;
        pollContext.Request.Path = "/api/dashboard";
        pollContext.Request.Headers["traceparent"] = incomingTraceParent;
        await fastGetMiddleware.InvokeAsync(pollContext);

        pollContext.Response.Headers["X-Trace-Id"].ToString().ShouldBe(incomingTraceId);
        pollContext.Response.Headers["traceparent"].ToString().ShouldStartWith("00-" + incomingTraceId + "-");
        logs.Lines.ShouldBeEmpty();
        actionRing.Snapshot().ShouldBeEmpty();

        RequestTelemetryMiddleware slowGetMiddleware = new(
            ctx =>
            {
                clock.Advance(TimeSpan.FromMilliseconds(650));
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            logs,
            telemetry,
            actionRing,
            clock);

        var slowContext = new DefaultHttpContext();
        slowContext.Request.Method = HttpMethods.Get;
        slowContext.Request.Path = "/api/recommendations";
        await slowGetMiddleware.InvokeAsync(slowContext);

        logs.Lines.Count.ShouldBe(1);
        logs.Warnings.Count.ShouldBe(1);
        logs.Warnings.Single().ShouldContain("slow read");
        actionRing.Snapshot().ShouldBeEmpty();

        RequestTelemetryMiddleware mutationMiddleware = new(
            ctx =>
            {
                clock.Advance(TimeSpan.FromMilliseconds(25));
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            logs,
            telemetry,
            actionRing,
            clock);

        var postContext = new DefaultHttpContext();
        postContext.Request.Method = HttpMethods.Post;
        postContext.Request.Path = "/api/accounts/switch";
        postContext.Request.Headers["X-CCAR-Action"] = "switch.local";
        postContext.Request.Headers["X-CCAR-Actor"] = "cli";
        await mutationMiddleware.InvokeAsync(postContext);

        string postTraceId = postContext.Response.Headers["X-Trace-Id"].ToString();
        postTraceId.Length.ShouldBe(ExpectedTraceIdLength);
        logs.Lines.Count.ShouldBe(2);
        logs.Lines.Last().ShouldContain("switch.local");

        OperatorActionEntry mutationEntry = actionRing.Snapshot(limit: 5, traceId: postTraceId).ShouldHaveSingleItem();
        mutationEntry.Actor.ShouldBe("cli");
        mutationEntry.Action.ShouldBe("switch.local");
        mutationEntry.Method.ShouldBe("POST");
        mutationEntry.StatusCode.ShouldBe(StatusCodes.Status200OK);
        mutationEntry.Outcome.ShouldBe("ok");

        RequestTelemetryMiddleware failureMiddleware = new(
            ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status409Conflict;
                return Task.CompletedTask;
            },
            logs,
            telemetry,
            actionRing,
            clock);

        var failContext = new DefaultHttpContext();
        failContext.Request.Method = HttpMethods.Get;
        failContext.Request.Path = "/api/peer/sync";
        failContext.Request.Headers["X-CCAR-Actor"] = "ui";
        await failureMiddleware.InvokeAsync(failContext);

        logs.Lines.Count.ShouldBe(3);
        logs.Warnings.Count.ShouldBe(2);

        OperatorActionEntry failEntry = actionRing.Snapshot(limit: 1).ShouldHaveSingleItem();
        failEntry.Actor.ShouldBe("peer");
        failEntry.StatusCode.ShouldBe(StatusCodes.Status409Conflict);
        failEntry.Outcome.ShouldBe("refused");
    }

    [Fact]
    public async Task OtlpJsonExporterIgnoresAmbientStandardEnvAndExportsSpanStatusEventsAndV1Logs()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ccar-otlp-logs-" + Guid.NewGuid().ToString("N"));
        try
        {
            (Uri? loopbackStandardUri, string? loopbackStandardSource) = OtlpJsonExporter.ResolveEndpointWithSource(
                new ObservabilityOptions(OtlpEndpoint: null),
                static name => name == "OTEL_EXPORTER_OTLP_ENDPOINT" ? "http://127.0.0.1:4318" : null);
            loopbackStandardUri.ShouldBeNull();
            loopbackStandardSource.ShouldBeNull();

            OtlpJsonExporter.ResolveEndpoint(
                new ObservabilityOptions(OtlpEndpoint: null),
                static name => name == "OTEL_EXPORTER_OTLP_ENDPOINT" ? "https://ambient.example.com:4318" : null)
                .ShouldBeNull();

            (Uri? primaryUri, string? primarySource) = OtlpJsonExporter.ResolveEndpointWithSource(
                new ObservabilityOptions(OtlpEndpoint: null),
                static name => name switch
                {
                    OtlpJsonExporter.EnvironmentVariableName => "http://127.0.0.1:4319",
                    "OTEL_EXPORTER_OTLP_ENDPOINT" => "http://127.0.0.1:4318",
                    _ => null,
                });
            primaryUri.ShouldBe(new Uri("http://127.0.0.1:4319"));
            primarySource.ShouldBe("env:CCAR_OTLP_ENDPOINT");

            List<(Uri Uri, string Body)> posted = [];
            using var handler = new StubHttpHandler((uri, body) => posted.Add((uri, body)));
            using var exporter = new OtlpJsonExporter(
                new ObservabilityOptions(OtlpEndpoint: null),
                NullLogger<OtlpJsonExporter>.Instance,
                environment: static name => name == OtlpJsonExporter.EnvironmentVariableName ? "http://127.0.0.1:4318" : null,
                clientFactory: () => new HttpClient(handler, disposeHandler: false));
            exporter.StartListeners();

            var clock = new TestClock(new DateTimeOffset(2026, 12, 24, 7, 0, 0, TimeSpan.Zero));
            using var logProvider = new RollingJsonLogProvider(tempRoot, new ObservabilityOptions(), clock);
            logProvider.AttachOtlpExporter(exporter);
            var uiStore = new UiTelemetryStore(clock, otlpExporter: exporter);
            using var telemetry = new AppTelemetry();

            string traceId;
            using (Activity? span = telemetry.StartActivity("otlp.span.with.events"))
            {
                span.ShouldNotBeNull();
                traceId = span.TraceId.ToString();
                span.SetStatus(ActivityStatusCode.Error, "boom Bearer span-secret-123456");
                span.AddEvent(new ActivityEvent("retry.scheduled", tags: new ActivityTagsCollection
                {
                    ["attempt"] = 2,
                    ["token"] = "must-strip",
                }));

                ILogger logger = logProvider.CreateLogger("OtlpLogTest");
                logger.Log(LogLevel.Error, default, "Exported log with ghp_1234567890abcdef", null, static (s, _) => s);
            }

            _ = uiStore.RecordEvent(new JsonObject
            {
                ["kind"] = "ui.error",
                ["summary"] = "Browser crash sk-ant-api03-leak-999999",
                ["traceId"] = traceId,
            });

            await exporter.FlushOnceAsync(Token);

            string tracesBody = posted.Single(p => p.Uri.AbsolutePath.EndsWith("/v1/traces", StringComparison.Ordinal)).Body;
            JsonArray exportedSpans = JsonNode.Parse(tracesBody)!["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]!.AsArray();
            JsonObject exportedSpan = exportedSpans.Select(static n => n!.AsObject())
                .Single(s => s["traceId"]!.GetValue<string>() == traceId);
            exportedSpan["status"]!["code"]!.GetValue<int>().ShouldBe(2);
            exportedSpan["status"]!["message"]!.GetValue<string>().ShouldContain("[REDACTED]");
            exportedSpan["status"]!["message"]!.GetValue<string>().ShouldNotContain("span-secret-123456");
            JsonArray exportedEvents = exportedSpan["events"]!.AsArray();
            exportedEvents.Count.ShouldBe(1);
            exportedEvents[0]!["name"]!.GetValue<string>().ShouldBe("retry.scheduled");
            exportedEvents[0]!["attributes"]!.ToJsonString().ShouldNotContain("must-strip");

            string logsBody = posted.Single(p => p.Uri.AbsolutePath.EndsWith("/v1/logs", StringComparison.Ordinal)).Body;
            JsonArray logRecords = JsonNode.Parse(logsBody)!["resourceLogs"]![0]!["scopeLogs"]![0]!["logRecords"]!.AsArray();
            logRecords.Count.ShouldBe(2);
            logsBody.ShouldNotContain("ghp_1234567890abcdef");
            logsBody.ShouldNotContain("sk-ant-api03-leak-999999");

            JsonObject firstLog = logRecords[0]!.AsObject();
            firstLog["traceId"]!.GetValue<string>().ShouldBe(traceId);
            firstLog["severityNumber"]!.GetValue<int>().ShouldBe(17);
            firstLog["severityText"]!.GetValue<string>().ShouldBe("ERROR");
            firstLog["body"]!["stringValue"]!.GetValue<string>().ShouldContain("[REDACTED_GH_TOKEN]");

            JsonObject uiLog = logRecords[1]!.AsObject();
            uiLog["traceId"]!.GetValue<string>().ShouldBe(traceId);
            uiLog["body"]!["stringValue"]!.GetValue<string>().ShouldContain("[REDACTED_KEY]");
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
    public async Task ObservabilityEndpointsExposeInspectionDataAndEnforceUiTelemetryGuardrails()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ccar-obs-endpoints-" + Guid.NewGuid().ToString("N"));
        try
        {
            var clock = new TestClock(new DateTimeOffset(2026, 12, 24, 8, 0, 0, TimeSpan.Zero));
            var spanRing = new LocalSpanRingBuffer();
            using var telemetry = new AppTelemetry(spanRingBuffer: spanRing);
            var actionRing = new OperatorActionRing();
            using var logProvider = new RollingJsonLogProvider(tempRoot, new ObservabilityOptions(), clock);
            using var eventBus = new AppEventBus(clock, NullLogger<AppEventBus>.Instance);
            var uiStore = new UiTelemetryStore(clock, actionRing, spanRing);
            var origins = new LoopbackOrigins(TestPort);

            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(logProvider);
            builder.Services.AddSingleton<TimeProvider>(clock);
            builder.Services.AddSingleton(spanRing);
            builder.Services.AddSingleton(telemetry);
            builder.Services.AddSingleton(actionRing);
            builder.Services.AddSingleton(logProvider);
            builder.Services.AddSingleton(eventBus);
            builder.Services.AddSingleton(uiStore);
            builder.Services.AddSingleton(origins);

            await using WebApplication app = builder.Build();
            app.UseMiddleware<RequestTelemetryMiddleware>();
            RouteGroupBuilder api = app.MapGroup("/api");
            ObservabilityEndpoints.Map(api);
            api.MapPost("/demo-mutate", (ILogger<ZeroBlackBoxObservabilityTests> logger) =>
            {
                logger.Log(LogLevel.Warning, default, "Demo mutation executed", null, static (s, _) => s);
                return Results.Ok(new { ok = true });
            });

            await app.StartAsync(Token);
            using HttpClient client = app.GetTestClient();

            _ = eventBus.Publish(AppEventTypes.AccountSwitched, new JsonObject { ["account"] = "alice@example.com" });

            using var mutateReq = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/demo-mutate", UriKind.Relative));
            mutateReq.Headers.Add("X-CCAR-Action", "demo.action");
            mutateReq.Headers.Add("X-CCAR-Actor", "mcp");
            using HttpResponseMessage mutateResp = await client.SendAsync(mutateReq, Token);
            mutateResp.StatusCode.ShouldBe(HttpStatusCode.OK);
            string demoTraceId = mutateResp.Headers.GetValues("X-Trace-Id").Single();

            using HttpResponseMessage noHeaderResp = await client.PostAsJsonAsync(new Uri("/api/telemetry/ui", UriKind.Relative), new { kind = "ui.click" }, Token);
            noHeaderResp.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

            using var crossOriginReq = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/telemetry/ui", UriKind.Relative))
            {
                Content = JsonContent.Create(new { kind = "ui.click" }),
            };
            crossOriginReq.Headers.Add(SameOriginMutationFilter.HeaderName, "1");
            crossOriginReq.Headers.Add("Origin", "https://evil.example");
            using HttpResponseMessage crossOriginResp = await client.SendAsync(crossOriginReq, Token);
            crossOriginResp.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

            using var badKindReq = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/telemetry/ui", UriKind.Relative))
            {
                Content = JsonContent.Create(new { kind = "ui.exec_shell", summary = "nope" }),
            };
            badKindReq.Headers.Add(SameOriginMutationFilter.HeaderName, "1");
            using HttpResponseMessage badKindResp = await client.SendAsync(badKindReq, Token);
            badKindResp.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

            string hugeSummary = new('z', OversizedBodyLength);
            using var oversizedReq = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/telemetry/ui", UriKind.Relative))
            {
                Content = new StringContent(
                    new JsonObject { ["kind"] = "ui.click", ["summary"] = hugeSummary }.ToJsonString(),
                    Encoding.UTF8,
                    "application/json"),
            };
            oversizedReq.Headers.Add(SameOriginMutationFilter.HeaderName, "1");
            using HttpResponseMessage oversizedResp = await client.SendAsync(oversizedReq, Token);
            oversizedResp.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);

            JsonObject uiBatch = new()
            {
                ["events"] = new JsonArray(
                    new JsonObject { ["kind"] = "ui.tab", ["tab"] = "fleet", ["traceId"] = demoTraceId },
                    new JsonObject
                    {
                        ["kind"] = "ui.state",
                        ["activeTab"] = "fleet",
                        ["renderedAlerts"] = new JsonArray("Quota high for Bearer secret-alert-token-123456"),
                    },
                    new JsonObject
                    {
                        ["kind"] = "ui.toast",
                        ["level"] = "warning",
                        ["summary"] = "Switched with sk-ant-api03-toast-secret-123",
                    },
                    new JsonObject
                    {
                        ["kind"] = "ui.error",
                        ["summary"] = "Uncaught TypeError with ghp_abcdef1234567890",
                        ["traceId"] = demoTraceId,
                    },
                    new JsonObject
                    {
                        ["kind"] = "ui.click",
                        ["action"] = "rotate_now",
                        ["target"] = "#rotate-btn",
                        ["traceId"] = demoTraceId,
                    }),
            };
            using var validUiReq = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/telemetry/ui", UriKind.Relative))
            {
                Content = new StringContent(uiBatch.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            validUiReq.Headers.Add(SameOriginMutationFilter.HeaderName, "1");
            using HttpResponseMessage validUiResp = await client.SendAsync(validUiReq, Token);
            validUiResp.StatusCode.ShouldBe(HttpStatusCode.OK);
            JsonNode validUiBody = JsonNode.Parse(await validUiResp.Content.ReadAsStringAsync(Token))!;
            validUiBody["accepted"]!.GetValue<int>().ShouldBe(5);

            JsonNode uiState = JsonNode.Parse(await client.GetStringAsync(new Uri("/api/ui/state", UriKind.Relative), Token))!;
            uiState["activeTab"]!.GetValue<string>().ShouldBe("fleet");
            uiState["renderedAlerts"]![0]!.GetValue<string>().ShouldContain("[REDACTED]");
            uiState["renderedAlerts"]![0]!.GetValue<string>().ShouldNotContain("secret-alert-token-123456");
            uiState["lastToast"]!["message"]!.GetValue<string>().ShouldContain("[REDACTED_KEY]");
            uiState["jsErrors"]!.AsArray().Count.ShouldBe(1);
            uiState["jsErrors"]![0]!["message"]!.GetValue<string>().ShouldContain("[REDACTED_GH_TOKEN]");
            uiState["updatedAt"].ShouldNotBeNull();
            uiState["recentEvents"]!.AsArray().Count.ShouldBe(5);

            JsonNode actionsJson = JsonNode.Parse(await client.GetStringAsync(new Uri($"/api/actions?limit=20&traceId={demoTraceId}", UriKind.Relative), Token))!;
            actionsJson["totalRecorded"]!.GetValue<long>().ShouldBeGreaterThanOrEqualTo(4);
            JsonArray actionEntries = actionsJson["entries"]!.AsArray();
            actionEntries.ShouldContain(e => e!["action"]!.GetValue<string>() == "demo.action" && e["actor"]!.GetValue<string>() == "mcp");
            actionEntries.ShouldContain(e => e!["action"]!.GetValue<string>() == "ui.click:rotate_now" && e["actor"]!.GetValue<string>() == "ui");

            JsonNode tracesJson = JsonNode.Parse(await client.GetStringAsync(new Uri($"/api/traces?limit=20&traceId={demoTraceId}", UriKind.Relative), Token))!;
            tracesJson["totalRecorded"]!.GetValue<long>().ShouldBeGreaterThanOrEqualTo(2);
            JsonArray spansArray = tracesJson["spans"]!.AsArray();
            spansArray.ShouldContain(s => s!["name"]!.GetValue<string>() == "POST /api/demo-mutate");
            spansArray.ShouldContain(s => s!["name"]!.GetValue<string>() == "ui.click");

            JsonNode logsJson = JsonNode.Parse(await client.GetStringAsync(new Uri($"/api/logs/recent?limit=20&level=warning&traceId={demoTraceId}", UriKind.Relative), Token))!;
            logsJson["count"]!.GetValue<int>().ShouldBeGreaterThanOrEqualTo(1);
            logsJson["entries"]!.AsArray().ShouldContain(e => e!["message"]!.GetValue<string>().Contains("Demo mutation executed", StringComparison.Ordinal));

            JsonNode eventsJson = JsonNode.Parse(await client.GetStringAsync(new Uri("/api/events/recent?limit=10", UriKind.Relative), Token))!;
            eventsJson["count"]!.GetValue<int>().ShouldBe(1);
            eventsJson["events"]![0]!["type"]!.GetValue<string>().ShouldBe(AppEventTypes.AccountSwitched);

            await app.StopAsync(Token);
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
    public async Task OtlpExporterHashesAccountEmailsInLogsAndTracesAndUsesRouteTemplates()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ccar-otlp-email-hash-" + Guid.NewGuid().ToString("N"));
        try
        {
            var clock = new TestClock(new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero));
            var spanRing = new LocalSpanRingBuffer();
            using var telemetry = new AppTelemetry(new ObservabilityOptions(OtlpEndpoint: "http://127.0.0.1:4318"), spanRing);
            var actionRing = new OperatorActionRing();
            List<(Uri Uri, string Body)> posted = [];
            using var handler = new StubHttpHandler((uri, body) => posted.Add((uri, body)));
            using var exporter = new OtlpJsonExporter(
                new ObservabilityOptions(OtlpEndpoint: "http://127.0.0.1:4318", HashAccountEmailsInMetrics: true),
                NullLogger<OtlpJsonExporter>.Instance,
                environment: static _ => null,
                clientFactory: () => new HttpClient(handler, disposeHandler: false));
            exporter.StartListeners();

            using var logProvider = new RollingJsonLogProvider(tempRoot, new ObservabilityOptions(), clock);
            logProvider.AttachOtlpExporter(exporter);

            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(logProvider);
            builder.Services.AddSingleton<TimeProvider>(clock);
            builder.Services.AddSingleton(spanRing);
            builder.Services.AddSingleton(telemetry);
            builder.Services.AddSingleton(actionRing);
            builder.Services.AddSingleton(logProvider);

            await using WebApplication app = builder.Build();
            app.UseMiddleware<RequestTelemetryMiddleware>();
            app.MapPost("/api/accounts/{email}/switch", (string email, ILogger<ZeroBlackBoxObservabilityTests> logger) =>
            {
                logger.Log(LogLevel.Information, default, email, null, static (addr, _) => "Switching account " + addr + " via /api/accounts/bob%40example.com/switch");
                return Results.Ok(new { switched = true });
            });

            await app.StartAsync(Token);
            using HttpClient client = app.GetTestClient();

            using HttpResponseMessage rawEmailResp = await client.PostAsync(
                new Uri("/api/accounts/alice@example.com/switch", UriKind.Relative),
                content: null,
                Token);
            rawEmailResp.StatusCode.ShouldBe(HttpStatusCode.OK);

            using HttpResponseMessage encodedEmailResp = await client.PostAsync(
                new Uri("/api/accounts/bob%40example.com/switch", UriKind.Relative),
                content: null,
                Token);
            encodedEmailResp.StatusCode.ShouldBe(HttpStatusCode.OK);

            using (Activity? directSpan = telemetry.StartActivity("POST /api/accounts/charlie@example.com/switch"))
            {
                directSpan.ShouldNotBeNull();
                directSpan.SetTag("account.raw", "charlie@example.com");
                directSpan.SetTag("account.encoded", "/api/accounts/dana%40example.com/switch");
                directSpan.SetStatus(ActivityStatusCode.Error, "failed for charlie@example.com and dana%40example.com");
                directSpan.AddEvent(new ActivityEvent(
                    "failover charlie@example.com",
                    tags: new ActivityTagsCollection
                    {
                        ["target"] = "dana%40example.com",
                    }));
            }

            exporter.EnqueueLog(
                LogLevel.Warning,
                "EmailHashTest",
                "Log mentioning alice@example.com and dana%40example.com",
                clock.GetUtcNow(),
                attributes: [new("account", "charlie@example.com"), new("encoded", "bob%40example.com")]);

            await exporter.FlushOnceAsync(Token);

            string tracesBody = posted.Single(p => p.Uri.AbsolutePath.EndsWith("/v1/traces", StringComparison.Ordinal)).Body;
            string logsBody = posted.Single(p => p.Uri.AbsolutePath.EndsWith("/v1/logs", StringComparison.Ordinal)).Body;

            foreach (string forbidden in (string[])
            [
                "alice@example.com",
                "alice%40example.com",
                "bob@example.com",
                "bob%40example.com",
                "charlie@example.com",
                "charlie%40example.com",
                "dana@example.com",
                "dana%40example.com",
            ])
            {
                tracesBody.ShouldNotContain(forbidden, Case.Insensitive);
                logsBody.ShouldNotContain(forbidden, Case.Insensitive);
            }

            tracesBody.ShouldContain("POST /api/accounts/{email}/switch");
            tracesBody.ShouldContain("/api/accounts/{email}/switch");
            tracesBody.ShouldContain(AppTelemetry.FormatAccountTag("charlie@example.com", hashAccountEmails: true));
            tracesBody.ShouldContain(AppTelemetry.FormatAccountTag("dana@example.com", hashAccountEmails: true));
            logsBody.ShouldContain(AppTelemetry.FormatAccountTag("alice@example.com", hashAccountEmails: true));
            logsBody.ShouldContain(AppTelemetry.FormatAccountTag("bob@example.com", hashAccountEmails: true));
            logsBody.ShouldContain(AppTelemetry.FormatAccountTag("charlie@example.com", hashAccountEmails: true));
            logsBody.ShouldContain(AppTelemetry.FormatAccountTag("dana@example.com", hashAccountEmails: true));

            await app.StopAsync(Token);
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
    public async Task DoublePercentEncodedEmailsInActionHeaderAndOtlpAttributesAreHashedBeforeExport()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ccar-otlp-double-enc-" + Guid.NewGuid().ToString("N"));
        try
        {
            var clock = new TestClock(new DateTimeOffset(2026, 12, 24, 9, 30, 0, TimeSpan.Zero));
            var spanRing = new LocalSpanRingBuffer();
            using var telemetry = new AppTelemetry(new ObservabilityOptions(OtlpEndpoint: "http://127.0.0.1:4318"), spanRing);
            var actionRing = new OperatorActionRing();
            List<(Uri Uri, string Body)> posted = [];
            using var handler = new StubHttpHandler((uri, body) => posted.Add((uri, body)));
            using var exporter = new OtlpJsonExporter(
                new ObservabilityOptions(OtlpEndpoint: "http://127.0.0.1:4318", HashAccountEmailsInMetrics: true),
                NullLogger<OtlpJsonExporter>.Instance,
                environment: static _ => null,
                clientFactory: () => new HttpClient(handler, disposeHandler: false));
            exporter.StartListeners();

            using var logProvider = new RollingJsonLogProvider(tempRoot, new ObservabilityOptions(), clock);
            logProvider.AttachOtlpExporter(exporter);

            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(logProvider);
            builder.Services.AddSingleton<TimeProvider>(clock);
            builder.Services.AddSingleton(spanRing);
            builder.Services.AddSingleton(telemetry);
            builder.Services.AddSingleton(actionRing);
            builder.Services.AddSingleton(logProvider);

            await using WebApplication app = builder.Build();
            app.UseMiddleware<RequestTelemetryMiddleware>();
            app.MapPost("/api/accounts/{email}/switch", () => Results.Ok(new { switched = true }));

            await app.StartAsync(Token);
            using HttpClient client = app.GetTestClient();

            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/accounts/a%40b.com/switch", UriKind.Relative));
            request.Headers.Add(RequestTelemetryMiddleware.ActionHeaderName, "POST%20%2Fapi%2Faccounts%2Fa%2540b.com%2Fswitch");
            using HttpResponseMessage response = await client.SendAsync(request, Token);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);

            exporter.EnqueueLog(
                LogLevel.Warning,
                "DoubleEncodedTest",
                "Action target a%2540b.com",
                clock.GetUtcNow(),
                attributes: [new("ccar.action", "POST%20%2Fapi%2Faccounts%2Fa%2540b.com%2Fswitch")]);

            await exporter.FlushOnceAsync(Token);

            string expectedHash = AppTelemetry.FormatAccountTag("a@b.com", hashAccountEmails: true);
            string tracesBody = posted.Single(p => p.Uri.AbsolutePath.EndsWith("/v1/traces", StringComparison.Ordinal)).Body;
            string logsBody = posted.Single(p => p.Uri.AbsolutePath.EndsWith("/v1/logs", StringComparison.Ordinal)).Body;
            OperatorActionEntry actionEntry = actionRing.Snapshot(limit: 5).ShouldHaveSingleItem();

            foreach (string forbidden in (string[])["a@b.com", "a%40b.com", "a%2540b.com"])
            {
                tracesBody.ShouldNotContain(forbidden, Case.Insensitive);
                logsBody.ShouldNotContain(forbidden, Case.Insensitive);
                actionEntry.Action.ShouldNotContain(forbidden, Case.Insensitive);
            }

            tracesBody.ShouldContain(expectedHash);
            logsBody.ShouldContain(expectedHash);
            actionEntry.Action.ShouldContain(expectedHash);

            await app.StopAsync(Token);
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
    public void UiTelemetryStoreGeneratesUniqueChildSpanIdsAndParentsOnlyMatchingTrace()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero));
        var spanRing = new LocalSpanRingBuffer(SmallRingCapacity);
        using var telemetry = new AppTelemetry(spanRingBuffer: spanRing);
        var uiStore = new UiTelemetryStore(clock, spanRing: spanRing);

        string parentTraceId;
        string parentSpanId;
        string foreignTraceId = ActivityTraceId.CreateRandom().ToString();

        using (Activity? parent = telemetry.StartActivity("http.ui.telemetry.batch"))
        {
            parent.ShouldNotBeNull();
            parentTraceId = parent.TraceId.ToString();
            parentSpanId = parent.SpanId.ToString();

            UiTelemetryEvent first = uiStore.RecordEvent(new JsonObject
            {
                ["kind"] = "ui.click",
                ["action"] = "first_btn",
            });
            UiTelemetryEvent second = uiStore.RecordEvent(new JsonObject
            {
                ["kind"] = "ui.click",
                ["action"] = "second_btn",
                ["traceId"] = parentTraceId,
            });
            UiTelemetryEvent foreign = uiStore.RecordEvent(new JsonObject
            {
                ["kind"] = "ui.click",
                ["action"] = "foreign_btn",
                ["traceId"] = foreignTraceId,
            });

            first.SpanId.ShouldBeNull();
            second.SpanId.ShouldBeNull();
            foreign.SpanId.ShouldBeNull();
        }

        IReadOnlyList<LocalSpanRecord> matchingSpans =
        [
            .. spanRing.Snapshot(limit: 10, traceId: parentTraceId).Where(static s => s.Name == "ui.click"),
        ];
        matchingSpans.Count.ShouldBe(2);
        matchingSpans[0].SpanId.Length.ShouldBe(ExpectedSpanIdLength);
        matchingSpans[1].SpanId.Length.ShouldBe(ExpectedSpanIdLength);
        matchingSpans[0].SpanId.ShouldNotBe(matchingSpans[1].SpanId);
        matchingSpans[0].ParentSpanId.ShouldBe(parentSpanId);
        matchingSpans[1].ParentSpanId.ShouldBe(parentSpanId);
        matchingSpans[0].SpanId.ShouldNotBe(matchingSpans[0].ParentSpanId);
        matchingSpans[1].SpanId.ShouldNotBe(matchingSpans[1].ParentSpanId);

        LocalSpanRecord foreignSpan = spanRing.Snapshot(limit: 10, traceId: foreignTraceId).ShouldHaveSingleItem();
        foreignSpan.SpanId.Length.ShouldBe(ExpectedSpanIdLength);
        foreignSpan.SpanId.ShouldNotBe(parentSpanId);
        foreignSpan.ParentSpanId.ShouldBeNull();
    }

    [Fact]
    public void UiTelemetryStoreRecursivelyScrubsSensitiveNestedKeysInAttributesAndAlerts()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 24, 10, 5, 0, TimeSpan.Zero));
        var spanRing = new LocalSpanRingBuffer(SmallRingCapacity);
        var uiStore = new UiTelemetryStore(clock, spanRing: spanRing);

        UiTelemetryEvent recorded = uiStore.RecordEvent(new JsonObject
        {
            ["kind"] = "ui.click",
            ["action"] = "submit",
            ["data"] = new JsonObject
            {
                ["form"] = new JsonObject
                {
                    ["password"] = "x",
                    ["user"] = "alice",
                    ["nested"] = new JsonArray(
                        new JsonObject
                        {
                            ["api_key"] = "nested-secret-val",
                            ["label"] = "keep-me",
                        }),
                },
            },
        });

        recorded.Attributes.ShouldContainKey("form");
        string formAttr = recorded.Attributes["form"];
        formAttr.ShouldNotContain("password", Case.Insensitive);
        formAttr.ShouldNotContain("\"x\"");
        formAttr.ShouldNotContain("api_key", Case.Insensitive);
        formAttr.ShouldNotContain("nested-secret-val");
        formAttr.ShouldContain("alice");
        formAttr.ShouldContain("keep-me");

        LocalSpanRecord span = spanRing.Snapshot(limit: 5).ShouldHaveSingleItem();
        span.Attributes["form"].ShouldNotContain("password", Case.Insensitive);
        span.Attributes["form"].ShouldNotContain("nested-secret-val");

        _ = uiStore.RecordEvent(new JsonObject
        {
            ["kind"] = "ui.state",
            ["renderedAlerts"] = new JsonArray(
                new JsonObject
                {
                    ["message"] = "quota warning",
                    ["authorization"] = "top-level-auth-val",
                    ["details"] = new JsonObject
                    {
                        ["secret"] = "deep-secret-val",
                        ["severity"] = "high",
                    },
                }),
        });

        UiStateSnapshot snapshot = uiStore.GetSnapshot();
        string alertText = snapshot.RenderedAlerts.ShouldHaveSingleItem();
        alertText.ShouldNotContain("authorization", Case.Insensitive);
        alertText.ShouldNotContain("top-level-auth-val");
        alertText.ShouldNotContain("secret", Case.Insensitive);
        alertText.ShouldNotContain("deep-secret-val");
        alertText.ShouldContain("quota warning");
        alertText.ShouldContain("high");
    }

    [Fact]
    public async Task OtlpJsonExporterLogsFirstNonSuccessStatusAtWarningAndSubsequentAtDebug()
    {
        var logger = new RecordingLogger<OtlpJsonExporter>();
        using var handler = new StatusStubHttpHandler(HttpStatusCode.UnsupportedMediaType);
        using var exporter = new OtlpJsonExporter(
            new ObservabilityOptions(OtlpEndpoint: "http://127.0.0.1:4318"),
            logger,
            environment: static _ => null,
            clientFactory: () => new HttpClient(handler, disposeHandler: false));

        exporter.EnqueueLog(LogLevel.Information, "StatusTest", "first batch", TimeProvider.System.GetUtcNow());
        await exporter.FlushOnceAsync(Token);

        logger.Warnings.Count.ShouldBe(1);
        logger.Warnings.Single().ShouldContain("415");
        logger.Lines.Count.ShouldBe(1);

        exporter.EnqueueLog(LogLevel.Information, "StatusTest", "second batch", TimeProvider.System.GetUtcNow());
        await exporter.FlushOnceAsync(Token);

        logger.Warnings.Count.ShouldBe(1);
        logger.Lines.Count.ShouldBe(2);
    }

    [Fact]
    public void DevOtelDashboardScriptExistsWithLoopbackAspireDefaults()
    {
        string repoRoot = LocateRepositoryRoot();
        string scriptPath = Path.Combine(repoRoot, "eng", "dev-otel-dashboard.sh");
        File.Exists(scriptPath).ShouldBeTrue();
        string content = File.ReadAllText(scriptPath);
        content.ShouldContain("mcr.microsoft.com/dotnet/aspire-dashboard:9.1@sha256:");
        content.ShouldNotContain(":latest");
        content.ShouldNotContain("DOTNET_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS");
        content.ShouldContain("127.0.0.1:${ui_port}:18888");
        content.ShouldContain("127.0.0.1:${otlp_http_port}:18890");
        content.ShouldContain("CCAR_OTLP_ENDPOINT=http://127.0.0.1:");

        if (!OperatingSystem.IsWindows())
        {
            UnixFileMode mode = File.GetUnixFileMode(scriptPath);
            mode.HasFlag(UnixFileMode.UserExecute).ShouldBeTrue();
        }
    }

    private static string LocateRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ClaudeCodeAccountRotation.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root.");
    }

    private sealed class StubHttpHandler(Action<Uri, string> onPost) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            onPost(request.RequestUri!, body);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class StatusStubHttpHandler(HttpStatusCode statusCode) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(statusCode));
    }
}
