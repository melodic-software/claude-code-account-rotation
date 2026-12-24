using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Observability;

public sealed class RequestTelemetryAndOtlpReviewTests
{
    private const int TestSpanRingCapacity = 500;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RequestTelemetryMiddlewareHonorsClientHeaderBeforeSameOriginUiFallback()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 24, 13, 0, 0, TimeSpan.Zero));
        var spanRing = new LocalSpanRingBuffer(TestSpanRingCapacity);
        using var telemetry = new AppTelemetry(spanRingBuffer: spanRing);
        var actionRing = new OperatorActionRing();
        var logs = new RecordingLogger<RequestTelemetryMiddleware>();

        RequestTelemetryMiddleware middleware = new(
            ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            logs,
            telemetry,
            actionRing,
            clock);

        var mcpContext = new DefaultHttpContext();
        mcpContext.Request.Method = HttpMethods.Post;
        mcpContext.Request.Path = "/api/ci/smart-rotate";
        mcpContext.Request.Headers[SameOriginMutationFilter.HeaderName] = "1";
        mcpContext.Request.Headers[AssignEndpoints.McpClientHeaderName] = "mcp";
        await middleware.InvokeAsync(mcpContext);

        var cliContext = new DefaultHttpContext();
        cliContext.Request.Method = HttpMethods.Post;
        cliContext.Request.Path = "/api/refresh";
        cliContext.Request.Headers[SameOriginMutationFilter.HeaderName] = "1";
        cliContext.Request.Headers[AssignEndpoints.McpClientHeaderName] = "cli";
        await middleware.InvokeAsync(cliContext);

        IReadOnlyList<OperatorActionEntry> entries = actionRing.Snapshot(limit: 10);
        entries.ShouldContain(static e => e.Path == "/api/ci/smart-rotate" && e.Actor == "mcp");
        entries.ShouldContain(static e => e.Path == "/api/refresh" && e.Actor == "cli");
    }

    [Fact]
    public async Task RequestTelemetryMiddlewareExcludesStreamingSseResponsesFromSlowReadWarnings()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 24, 13, 5, 0, TimeSpan.Zero));
        var spanRing = new LocalSpanRingBuffer(TestSpanRingCapacity);
        using var telemetry = new AppTelemetry(spanRingBuffer: spanRing);
        var actionRing = new OperatorActionRing();
        var logs = new RecordingLogger<RequestTelemetryMiddleware>();

        RequestTelemetryMiddleware ssePathMiddleware = new(
            ctx =>
            {
                clock.Advance(TimeSpan.FromSeconds(10));
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            logs,
            telemetry,
            actionRing,
            clock);

        var eventsContext = new DefaultHttpContext();
        eventsContext.Request.Method = HttpMethods.Get;
        eventsContext.Request.Path = "/api/events";
        await ssePathMiddleware.InvokeAsync(eventsContext);

        RequestTelemetryMiddleware sseContentTypeMiddleware = new(
            ctx =>
            {
                clock.Advance(TimeSpan.FromSeconds(10));
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                ctx.Response.ContentType = "text/event-stream; charset=utf-8";
                return Task.CompletedTask;
            },
            logs,
            telemetry,
            actionRing,
            clock);

        var customStreamContext = new DefaultHttpContext();
        customStreamContext.Request.Method = HttpMethods.Get;
        customStreamContext.Request.Path = "/api/custom-stream";
        await sseContentTypeMiddleware.InvokeAsync(customStreamContext);

        logs.Warnings.ShouldBeEmpty();
        logs.Errors.ShouldBeEmpty();
        actionRing.Snapshot().ShouldBeEmpty();
    }

    [Fact]
    public async Task RequestTelemetryMiddlewareRecordsClientAbortAs499CancelledWithoutErrorOrSpanError()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 24, 13, 10, 0, TimeSpan.Zero));
        var spanRing = new LocalSpanRingBuffer(TestSpanRingCapacity);
        using var telemetry = new AppTelemetry(spanRingBuffer: spanRing);
        var actionRing = new OperatorActionRing();
        var logs = new RecordingLogger<RequestTelemetryMiddleware>();

        using var abortCts = new CancellationTokenSource();
        RequestTelemetryMiddleware abortMiddleware = new(
            async ctx =>
            {
                await abortCts.CancelAsync();
                throw new OperationCanceledException(ctx.RequestAborted);
            },
            logs,
            telemetry,
            actionRing,
            clock);

        var abortContext = new DefaultHttpContext { RequestAborted = abortCts.Token };
        abortContext.Request.Method = HttpMethods.Get;
        abortContext.Request.Path = "/api/dashboard";

        _ = await Should.ThrowAsync<OperationCanceledException>(() => abortMiddleware.InvokeAsync(abortContext));

        string abortTraceId = abortContext.Response.Headers[RequestTelemetryMiddleware.TraceIdHeaderName].ToString();
        abortTraceId.ShouldNotBeNullOrWhiteSpace();

        OperatorActionEntry entry = actionRing.Snapshot(limit: 5, traceId: abortTraceId).ShouldHaveSingleItem();
        entry.StatusCode.ShouldBe(RequestTelemetryMiddleware.ClientClosedRequestStatusCode);
        entry.Outcome.ShouldBe("cancelled");

        logs.Errors.ShouldBeEmpty();
        logs.Warnings.ShouldBeEmpty();
        logs.Entries.ShouldContain(static e => e.Level == LogLevel.Debug && e.Message.Contains("499", StringComparison.Ordinal));

        LocalSpanRecord span = spanRing.Snapshot(limit: 50, traceId: abortTraceId).ShouldHaveSingleItem();
        span.Status.ShouldBe("unset");
        span.Attributes["http.response.status_code"].ShouldBe("499");
    }

    [Fact]
    public async Task RequestTelemetryMiddlewareExportsResolvableParentSpanIdFromTraceParentOrRootSpan()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 24, 13, 15, 0, TimeSpan.Zero));
        var spanRing = new LocalSpanRingBuffer(TestSpanRingCapacity);
        using var telemetry = new AppTelemetry(new ObservabilityOptions(OtlpEndpoint: "http://127.0.0.1:4318"), spanRing);
        var actionRing = new OperatorActionRing();
        List<(Uri Uri, string Body)> posted = [];
        using var handler = new StubHttpHandler((uri, body) => posted.Add((uri, body)));
        using var exporter = new OtlpJsonExporter(
            new ObservabilityOptions(OtlpEndpoint: "http://127.0.0.1:4318"),
            NullLogger<OtlpJsonExporter>.Instance,
            environment: static _ => null,
            clientFactory: () => new HttpClient(handler, disposeHandler: false));
        exporter.StartListeners();

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddSingleton(spanRing);
        builder.Services.AddSingleton(telemetry);
        builder.Services.AddSingleton(actionRing);

        await using WebApplication app = builder.Build();
        app.UseMiddleware<RequestTelemetryMiddleware>();
        app.MapGet("/api/ping", static () => Results.Ok(new { ok = true }));

        await app.StartAsync(Token);
        using HttpClient client = app.GetTestClient();

        string incomingTraceId = ActivityTraceId.CreateRandom().ToString();
        string incomingParentSpanId = ActivitySpanId.CreateRandom().ToString();
        using var tracedReq = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/ping", UriKind.Relative));
        tracedReq.Headers.TryAddWithoutValidation("traceparent", $"00-{incomingTraceId}-{incomingParentSpanId}-01");
        using HttpResponseMessage tracedResp = await client.SendAsync(tracedReq, Token);
        tracedResp.StatusCode.ShouldBe(HttpStatusCode.OK);

        using HttpResponseMessage rootResp = await client.GetAsync(new Uri("/api/ping", UriKind.Relative), Token);
        rootResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        string rootTraceId = rootResp.Headers.GetValues(RequestTelemetryMiddleware.TraceIdHeaderName).Single();

        await app.StopAsync(Token);
        await exporter.FlushOnceAsync(Token);

        string tracesBody = posted.Single(p => p.Uri.AbsolutePath.EndsWith("/v1/traces", StringComparison.Ordinal)).Body;
        JsonArray exportedSpans = JsonNode.Parse(tracesBody)!["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]!.AsArray();

        JsonObject childSpan = exportedSpans.OfType<JsonObject>()
            .Single(s => s["traceId"]!.GetValue<string>() == incomingTraceId);
        childSpan["parentSpanId"]!.GetValue<string>().ShouldBe(incomingParentSpanId);

        JsonObject rootSpan = exportedSpans.OfType<JsonObject>()
            .Single(s => s["traceId"]!.GetValue<string>() == rootTraceId);
        rootSpan["parentSpanId"].ShouldBeNull();
    }

    [Fact]
    public async Task OtlpJsonExporterOmitsSpanIdWhenForeignTraceIdDiffersFromActiveSpan()
    {
        List<(Uri Uri, string Body)> posted = [];
        using var handler = new StubHttpHandler((uri, body) => posted.Add((uri, body)));
        using var exporter = new OtlpJsonExporter(
            new ObservabilityOptions(OtlpEndpoint: "http://127.0.0.1:4318"),
            NullLogger<OtlpJsonExporter>.Instance,
            environment: static _ => null,
            clientFactory: () => new HttpClient(handler, disposeHandler: false));
        using var telemetry = new AppTelemetry(spanRingBuffer: new LocalSpanRingBuffer(TestSpanRingCapacity));

        string foreignTraceId = ActivityTraceId.CreateRandom().ToString();
        string activeTraceId;
        string activeSpanId;

        using (Activity? active = telemetry.StartActivity("http.active.request"))
        {
            active.ShouldNotBeNull();
            activeTraceId = active.TraceId.ToString();
            activeSpanId = active.SpanId.ToString();

            DateTimeOffset now = TimeProvider.System.GetUtcNow();
            exporter.EnqueueLog(LogLevel.Warning, "ForeignTraceTest", "foreign-log", now, traceId: foreignTraceId);
            exporter.EnqueueLog(LogLevel.Warning, "ForeignTraceTest", "matching-log", now, traceId: activeTraceId);
            exporter.EnqueueLog(LogLevel.Warning, "ForeignTraceTest", "ambient-log", now);
        }

        await exporter.FlushOnceAsync(Token);

        string logsBody = posted.Single(p => p.Uri.AbsolutePath.EndsWith("/v1/logs", StringComparison.Ordinal)).Body;
        JsonArray records = JsonNode.Parse(logsBody)!["resourceLogs"]![0]!["scopeLogs"]![0]!["logRecords"]!.AsArray();

        JsonObject foreignRecord = records.OfType<JsonObject>()
            .Single(static r => r["body"]!["stringValue"]!.GetValue<string>() == "foreign-log");
        foreignRecord["traceId"]!.GetValue<string>().ShouldBe(foreignTraceId);
        foreignRecord["spanId"].ShouldBeNull();

        JsonObject matchingRecord = records.OfType<JsonObject>()
            .Single(static r => r["body"]!["stringValue"]!.GetValue<string>() == "matching-log");
        matchingRecord["traceId"]!.GetValue<string>().ShouldBe(activeTraceId);
        matchingRecord["spanId"]!.GetValue<string>().ShouldBe(activeSpanId);

        JsonObject ambientRecord = records.OfType<JsonObject>()
            .Single(static r => r["body"]!["stringValue"]!.GetValue<string>() == "ambient-log");
        ambientRecord["traceId"]!.GetValue<string>().ShouldBe(activeTraceId);
        ambientRecord["spanId"]!.GetValue<string>().ShouldBe(activeSpanId);
    }

    [Fact]
    public async Task RequestTelemetryMiddlewareScrubsControlCharsAndCapsLengthOnActionHeaderAndFallbackPath()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 24, 13, 20, 0, TimeSpan.Zero));
        var spanRing = new LocalSpanRingBuffer(TestSpanRingCapacity);
        using var telemetry = new AppTelemetry(spanRingBuffer: spanRing);
        var actionRing = new OperatorActionRing();
        var logs = new RecordingLogger<RequestTelemetryMiddleware>();

        RequestTelemetryMiddleware middleware = new(
            ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return Task.CompletedTask;
            },
            logs,
            telemetry,
            actionRing,
            clock);

        var actionCtx = new DefaultHttpContext();
        actionCtx.Request.Method = HttpMethods.Post;
        actionCtx.Request.Path = "/api/unknown/" + new string('p', 120);
        actionCtx.Request.Headers[RequestTelemetryMiddleware.ActionHeaderName] =
            "switch%0Ainjected%0Dline%1B[31mred-" + new string('a', 120);
        await middleware.InvokeAsync(actionCtx);

        string actionTraceId = actionCtx.Response.Headers[RequestTelemetryMiddleware.TraceIdHeaderName].ToString();
        OperatorActionEntry actionEntry = actionRing.Snapshot(limit: 5, traceId: actionTraceId).ShouldHaveSingleItem();
        LocalSpanRecord actionSpan = spanRing.Snapshot(limit: 50, traceId: actionTraceId).ShouldHaveSingleItem();

        actionEntry.Action.Length.ShouldBeLessThanOrEqualTo(80);
        actionEntry.Action.Any(char.IsControl).ShouldBeFalse();
        actionEntry.Action.ShouldContain("switch injected line");
        actionEntry.Path.Length.ShouldBeLessThanOrEqualTo(80);
        actionEntry.Path.Any(char.IsControl).ShouldBeFalse();

        actionSpan.Attributes["ccar.action"].Length.ShouldBeLessThanOrEqualTo(80);
        actionSpan.Attributes["ccar.action"].Any(char.IsControl).ShouldBeFalse();
        actionSpan.Attributes["url.path"].Length.ShouldBeLessThanOrEqualTo(80);
        actionSpan.Attributes["url.path"].Any(char.IsControl).ShouldBeFalse();
        logs.Entries.ShouldAllBe(static e => !e.Message.Any(char.IsControl));

        var pathCtx = new DefaultHttpContext();
        pathCtx.Request.Method = HttpMethods.Post;
        pathCtx.Request.Path = "/api/missing%0A%0D%1B/" + new string('z', 120);
        await middleware.InvokeAsync(pathCtx);

        string pathTraceId = pathCtx.Response.Headers[RequestTelemetryMiddleware.TraceIdHeaderName].ToString();
        OperatorActionEntry pathEntry = actionRing.Snapshot(limit: 5, traceId: pathTraceId).ShouldHaveSingleItem();
        pathEntry.Path.Length.ShouldBeLessThanOrEqualTo(80);
        pathEntry.Path.Any(char.IsControl).ShouldBeFalse();
        pathEntry.Action.Length.ShouldBeLessThanOrEqualTo(80);
        pathEntry.Action.Any(char.IsControl).ShouldBeFalse();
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
}
