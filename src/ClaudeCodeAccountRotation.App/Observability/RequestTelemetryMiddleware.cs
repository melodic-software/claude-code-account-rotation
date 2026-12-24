using System.Diagnostics;
using System.Globalization;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.App.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace ClaudeCodeAccountRotation.App.Observability;

internal sealed partial class RequestTelemetryMiddleware(
    RequestDelegate next,
    ILogger<RequestTelemetryMiddleware> logger,
    AppTelemetry telemetry,
    OperatorActionRing actionRing,
    TimeProvider? clock = null)
{
    public const string TraceIdHeaderName = "X-Trace-Id";
    public const string TraceParentHeaderName = "traceparent";
    public const string ActionHeaderName = "X-CCAR-Action";
    public const string ActorHeaderName = "X-CCAR-Actor";
    public const int ClientClosedRequestStatusCode = 499;
    public const double SlowReadThresholdMs = 500.0;
    private const int DurationRoundingDigits = 2;
    private const int MaxTelemetryFieldLength = 80;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        string method = context.Request.Method;
        string rawPath = RollingJsonLogProvider.RedactSecrets(context.Request.Path.Value ?? "/");
        string routePath = ResolveRoutePath(context, rawPath);
        string? actionKey = ReadActionHeader(context.Request);

        Activity? priorActivity = Activity.Current;
        (Activity? activity, bool ownsActivity) = StartRequestActivity(context, method, routePath, rawPath, actionKey, priorActivity);

        bool useMonotonicClock = ReferenceEquals(_clock, TimeProvider.System);
        long startStamp = useMonotonicClock ? Stopwatch.GetTimestamp() : 0L;
        DateTimeOffset startedAt = _clock.GetUtcNow();
        Exception? unhandled = null;
        bool clientAborted = false;

        try
        {
            string traceId = ResolveTraceId(activity);
            string spanId = ResolveSpanId(activity);
            string traceParent = FormatTraceParent(activity, traceId, spanId);

            if (!string.IsNullOrEmpty(traceId))
            {
                context.Response.Headers[TraceIdHeaderName] = traceId;
            }

            if (!string.IsNullOrEmpty(traceParent))
            {
                context.Response.Headers[TraceParentHeaderName] = traceParent;
            }

            try
            {
                await next(context);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                clientAborted = true;
                throw;
            }
            catch (Exception ex)
            {
                unhandled = ex;
                activity?.SetStatus(ActivityStatusCode.Error, RollingJsonLogProvider.RedactSecrets(ex.Message));
                throw;
            }
            finally
            {
                string? matchedRoute = ResolveMatchedRouteTemplate(context);
                string finalRoutePath = matchedRoute ?? routePath;
                if (activity is not null)
                {
                    if (!string.IsNullOrEmpty(matchedRoute))
                    {
                        activity.SetTag("http.route", matchedRoute);
                    }

                    if (!string.Equals(finalRoutePath, routePath, StringComparison.Ordinal))
                    {
                        activity.DisplayName = method + " " + finalRoutePath;
                    }
                }

                double elapsedMs = useMonotonicClock
                    ? Stopwatch.GetElapsedTime(startStamp).TotalMilliseconds
                    : Math.Max(0.0, (_clock.GetUtcNow() - startedAt).TotalMilliseconds);
                double roundedMs = Math.Round(elapsedMs, DurationRoundingDigits);
                int statusCode = ResolveStatusCode(context.Response.StatusCode, unhandled, clientAborted);

                CompleteActivity(activity, statusCode, unhandled, clientAborted);
                RequestOutcome outcome = new(
                    method,
                    finalRoutePath,
                    rawPath,
                    statusCode,
                    roundedMs,
                    traceId,
                    spanId,
                    actionKey,
                    IsStreamingResponse(context.Response, rawPath),
                    clientAborted);
                RecordStructuredTelemetry(context.Request, outcome, unhandled, startedAt);
            }
        }
        finally
        {
            if (ownsActivity)
            {
                activity?.Dispose();
                if (!ReferenceEquals(Activity.Current, priorActivity))
                {
                    Activity.Current = priorActivity;
                }
            }
        }
    }

    private (Activity? Activity, bool OwnsActivity) StartRequestActivity(
        HttpContext context,
        string method,
        string routePath,
        string rawPath,
        string? actionKey,
        Activity? priorActivity)
    {
        string spanName = method + " " + routePath;
        if (IsHttpServerActivity(priorActivity))
        {
            priorActivity!.DisplayName = spanName;
            EnrichRequestActivity(priorActivity, method, routePath: ResolveMatchedRouteTemplate(context), sanitizedUrlPath: null, actionKey);
            return (priorActivity, false);
        }

        Activity.Current = null;
        Activity? activity = telemetry.StartActivityFromRequest(context, spanName, ActivityKind.Server);
        if (activity is null)
        {
            Activity.Current = priorActivity;
            return (null, false);
        }

        string sanitizedUrlPath = SanitizeTelemetryField(rawPath);
        EnrichRequestActivity(
            activity,
            method,
            routePath: ResolveMatchedRouteTemplate(context),
            sanitizedUrlPath: string.IsNullOrEmpty(sanitizedUrlPath) ? "/" : sanitizedUrlPath,
            actionKey);
        return (activity, true);
    }

    private static bool IsHttpServerActivity(Activity? activity) =>
        activity is not null
        && (activity.Kind == ActivityKind.Server
            || string.Equals(activity.OperationName, "Microsoft.AspNetCore.Hosting.HttpRequestIn", StringComparison.Ordinal));

    private static void EnrichRequestActivity(
        Activity activity,
        string method,
        string? routePath,
        string? sanitizedUrlPath,
        string? actionKey)
    {
        activity.SetTag("http.request.method", method);
        if (sanitizedUrlPath is not null)
        {
            activity.SetTag("url.path", sanitizedUrlPath);
        }

        if (!string.IsNullOrEmpty(routePath))
        {
            activity.SetTag("http.route", routePath);
        }

        if (!string.IsNullOrWhiteSpace(actionKey))
        {
            activity.SetTag("ccar.action", actionKey);
        }
    }

    private static void CompleteActivity(Activity? activity, int statusCode, Exception? unhandled, bool clientAborted)
    {
        if (activity is null)
        {
            return;
        }

        activity.SetTag("http.response.status_code", statusCode);
        if (unhandled is not null || clientAborted)
        {
            return;
        }

        if (statusCode >= StatusCodes.Status500InternalServerError)
        {
            activity.SetStatus(ActivityStatusCode.Error, "HTTP " + statusCode.ToString(CultureInfo.InvariantCulture));
        }
    }

    private void RecordStructuredTelemetry(
        HttpRequest request,
        RequestOutcome record,
        Exception? unhandled,
        DateTimeOffset startedAt)
    {
        bool isMutating = IsMutatingMethod(record.Method);
        bool isCancelled = record.ClientAborted;
        bool isFailed = !isCancelled && (record.StatusCode >= StatusCodes.Status400BadRequest || unhandled is not null);
        bool isSlowRead = !isMutating && !isFailed && !isCancelled && !record.IsStreaming && record.ElapsedMs > SlowReadThresholdMs;

        if (!isFailed && !isCancelled && IsBackgroundTelemetryOrSyncPath(record.RawPath))
        {
            return;
        }

        if (isMutating || isFailed || isCancelled || isSlowRead)
        {
            EmitRequestLog(record, isFailed, isSlowRead);
        }

        if (!isMutating && !isFailed && !isCancelled)
        {
            return;
        }

        string actor = InferActor(request, record.RawPath);
        string action = string.IsNullOrWhiteSpace(record.ActionKey)
            ? ScrubControlCharsAndClamp(record.Method + " " + record.Path, MaxTelemetryFieldLength)
            : record.ActionKey;
        string outcome = ResolveOutcome(record.StatusCode, unhandled, isCancelled);
        string summary = BuildSummary(record.Method, record.Path, record.StatusCode, record.ElapsedMs, unhandled);

        _ = actionRing.Record(new OperatorActionEntry
        {
            Timestamp = startedAt,
            TraceId = string.IsNullOrEmpty(record.TraceId) ? null : record.TraceId,
            Actor = actor,
            Action = action,
            Method = record.Method,
            Path = record.Path,
            StatusCode = record.StatusCode,
            DurationMs = record.ElapsedMs,
            Outcome = outcome,
            Summary = summary,
        });
    }

    private void EmitRequestLog(RequestOutcome record, bool isFailed, bool isSlowRead)
    {
        string actionText = record.ActionKey ?? "-";
        if (record.ClientAborted)
        {
            LogClientAbortedRequest(record.Method, record.Path, record.StatusCode, record.ElapsedMs, record.TraceId, record.SpanId, actionText);
            return;
        }

        if (record.StatusCode >= StatusCodes.Status500InternalServerError)
        {
            LogServerErrorRequest(record.Method, record.Path, record.StatusCode, record.ElapsedMs, record.TraceId, record.SpanId, actionText);
            return;
        }

        if (isFailed)
        {
            LogClientErrorRequest(record.Method, record.Path, record.StatusCode, record.ElapsedMs, record.TraceId, record.SpanId, actionText);
            return;
        }

        if (isSlowRead)
        {
            LogSlowReadRequest(record.Method, record.Path, record.StatusCode, record.ElapsedMs, record.TraceId, record.SpanId, actionText);
            return;
        }

        LogMutatingRequest(record.Method, record.Path, record.StatusCode, record.ElapsedMs, record.TraceId, record.SpanId, actionText);
    }

    private readonly record struct RequestOutcome(
        string Method,
        string Path,
        string RawPath,
        int StatusCode,
        double ElapsedMs,
        string TraceId,
        string SpanId,
        string? ActionKey,
        bool IsStreaming,
        bool ClientAborted);

    private static bool IsStreamingResponse(HttpResponse response, string rawPath)
    {
        if (string.Equals(rawPath, "/api/events", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string? contentType = response.ContentType;
        return !string.IsNullOrWhiteSpace(contentType)
            && contentType.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsBackgroundTelemetryOrSyncPath(string rawPath)
    {
        string trimmed = rawPath.TrimEnd('/');
        return string.Equals(trimmed, "/api/peer/sync", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "/api/telemetry/ui", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ResolveMatchedRouteTemplate(HttpContext context)
    {
        string? routePattern = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
        if (string.IsNullOrWhiteSpace(routePattern))
        {
            return null;
        }

        string normalized = routePattern.StartsWith('/') ? routePattern : "/" + routePattern;
        return ScrubControlCharsAndClamp(RollingJsonLogProvider.RedactSecrets(normalized), MaxTelemetryFieldLength);
    }

    private static string ResolveRoutePath(HttpContext context, string fallbackPath)
    {
        if (ResolveMatchedRouteTemplate(context) is string matched)
        {
            return matched;
        }

        string sanitizedFallback = SanitizeTelemetryField(fallbackPath);
        return string.IsNullOrEmpty(sanitizedFallback) ? "/" : sanitizedFallback;
    }

    private static bool IsMutatingMethod(string method) =>
        HttpMethods.IsPost(method)
        || HttpMethods.IsPut(method)
        || HttpMethods.IsPatch(method)
        || HttpMethods.IsDelete(method);

    private static string InferActor(HttpRequest request, string path)
    {
        if (string.Equals(path, "/api/peer", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/api/peer/", StringComparison.OrdinalIgnoreCase))
        {
            return "peer";
        }

        string? explicitActor = ReadOptionalHeader(request, ActorHeaderName);
        if (!string.IsNullOrWhiteSpace(explicitActor))
        {
            return OperatorActionRing.NormalizeActor(explicitActor);
        }

        string? clientSource = ReadOptionalHeader(request, AssignEndpoints.McpClientHeaderName);
        if (!string.IsNullOrWhiteSpace(clientSource))
        {
            return OperatorActionRing.NormalizeActor(clientSource);
        }

        string userAgent = request.Headers.UserAgent.ToString();
        if (userAgent.Contains("mcp", StringComparison.OrdinalIgnoreCase))
        {
            return "mcp";
        }

        if (userAgent.Contains("ccar-cli", StringComparison.OrdinalIgnoreCase)
            || userAgent.Contains("cli", StringComparison.OrdinalIgnoreCase))
        {
            return "cli";
        }

        if (request.Headers.ContainsKey("Origin")
            || request.Headers.ContainsKey("Referer")
            || request.Headers.ContainsKey(SameOriginMutationFilter.HeaderName))
        {
            return "ui";
        }

        return "auto";
    }

    private static int ResolveStatusCode(int responseStatusCode, Exception? unhandled, bool clientAborted)
    {
        if (clientAborted)
        {
            return ClientClosedRequestStatusCode;
        }

        return unhandled is not null
            ? StatusCodes.Status500InternalServerError
            : responseStatusCode;
    }

    private static string ResolveOutcome(int statusCode, Exception? unhandled, bool clientAborted)
    {
        if (clientAborted)
        {
            return "cancelled";
        }

        if (unhandled is not null || statusCode >= StatusCodes.Status500InternalServerError)
        {
            return "error";
        }

        return statusCode >= StatusCodes.Status400BadRequest ? "refused" : "ok";
    }

    private static string BuildSummary(
        string method,
        string path,
        int statusCode,
        double elapsedMs,
        Exception? unhandled)
    {
        string baseText = string.Create(
            CultureInfo.InvariantCulture,
            $"{method} {path} -> {statusCode} ({elapsedMs:0.##}ms)");
        return unhandled is null ? baseText : baseText + " [" + unhandled.GetType().Name + "]";
    }

    private static string? ReadActionHeader(HttpRequest request)
    {
        string? raw = ReadOptionalHeader(request, ActionHeaderName);
        if (raw is null)
        {
            return null;
        }

        string sanitized = SanitizeTelemetryField(raw);
        return string.IsNullOrEmpty(sanitized) ? null : sanitized;
    }

    private static string SanitizeTelemetryField(string value)
    {
        string decoded = AppEventBus.DecodePercentEncoding(value);
        string redacted = RollingJsonLogProvider.RedactSecrets(decoded);
        string hashed = AppEventBus.HashEmailsInText(redacted);
        return ScrubControlCharsAndClamp(hashed, MaxTelemetryFieldLength);
    }

    private static string ScrubControlCharsAndClamp(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        int len = Math.Min(value.Length, maxLength);
        Span<char> buffer = len <= 128 ? stackalloc char[len] : new char[len];
        for (int index = 0; index < len; index++)
        {
            char ch = value[index];
            buffer[index] = char.IsControl(ch) ? ' ' : ch;
        }

        return new string(buffer).Trim();
    }

    private static string? ReadOptionalHeader(HttpRequest request, string headerName)
    {
        if (!request.Headers.TryGetValue(headerName, out StringValues values) || values.Count == 0)
        {
            return null;
        }

        string raw = values.ToString().Trim();
        return string.IsNullOrEmpty(raw) ? null : RollingJsonLogProvider.RedactSecrets(raw);
    }

    private static string ResolveTraceId(Activity? activity)
    {
        Activity? effective = activity ?? Activity.Current;
        return effective is not null && effective.TraceId != default
            ? effective.TraceId.ToString()
            : string.Empty;
    }

    private static string ResolveSpanId(Activity? activity)
    {
        Activity? effective = activity ?? Activity.Current;
        return effective is not null && effective.SpanId != default
            ? effective.SpanId.ToString()
            : string.Empty;
    }

    private static string FormatTraceParent(Activity? activity, string traceId, string spanId)
    {
        Activity? effective = activity ?? Activity.Current;
        if (effective is not null
            && !string.IsNullOrEmpty(effective.Id)
            && effective.Id.StartsWith("00-", StringComparison.Ordinal))
        {
            return effective.Id;
        }

        if (string.IsNullOrEmpty(traceId) || string.IsNullOrEmpty(spanId))
        {
            return string.Empty;
        }

        string flags = effective is { Recorded: true } ? "01" : "00";
        return "00-" + traceId + "-" + spanId + "-" + flags;
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "HTTP mutation method={Method} path={Path} status={Status} elapsedMs={ElapsedMs} traceId={TraceId} spanId={SpanId} actionKey={ActionKey}")]
    private partial void LogMutatingRequest(
        string method,
        string path,
        int status,
        double elapsedMs,
        string traceId,
        string spanId,
        string actionKey);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "HTTP slow read method={Method} path={Path} status={Status} elapsedMs={ElapsedMs} traceId={TraceId} spanId={SpanId} actionKey={ActionKey}")]
    private partial void LogSlowReadRequest(
        string method,
        string path,
        int status,
        double elapsedMs,
        string traceId,
        string spanId,
        string actionKey);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "HTTP client error method={Method} path={Path} status={Status} elapsedMs={ElapsedMs} traceId={TraceId} spanId={SpanId} actionKey={ActionKey}")]
    private partial void LogClientErrorRequest(
        string method,
        string path,
        int status,
        double elapsedMs,
        string traceId,
        string spanId,
        string actionKey);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "HTTP client aborted method={Method} path={Path} status={Status} elapsedMs={ElapsedMs} traceId={TraceId} spanId={SpanId} actionKey={ActionKey}")]
    private partial void LogClientAbortedRequest(
        string method,
        string path,
        int status,
        double elapsedMs,
        string traceId,
        string spanId,
        string actionKey);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "HTTP server error method={Method} path={Path} status={Status} elapsedMs={ElapsedMs} traceId={TraceId} spanId={SpanId} actionKey={ActionKey}")]
    private partial void LogServerErrorRequest(
        string method,
        string path,
        int status,
        double elapsedMs,
        string traceId,
        string spanId,
        string actionKey);
}
