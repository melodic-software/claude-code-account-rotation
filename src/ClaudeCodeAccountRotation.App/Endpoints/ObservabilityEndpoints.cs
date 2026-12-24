using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal static class ObservabilityEndpoints
{
    public const int DefaultActionsLimit = 50;
    public const int DefaultTracesLimit = 50;
    public const int DefaultLogsLimit = 100;
    public const int DefaultEventsLimit = 50;
    public const int MaxEventsLimit = 100;
    public const int MaxUiTelemetryBodyBytes = 16 * 1024;
    public const int MaxUiTelemetryBatchSize = 50;
    private const int ReadChunkSize = 4096;

    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        api.MapGet("/actions", HandleActions);
        api.MapGet("/traces", HandleTraces);
        api.MapGet("/logs/recent", HandleRecentLogs);
        api.MapGet("/events/recent", HandleRecentEvents);
        api.MapGet("/ui/state", HandleUiState);
        api.MapPost("/telemetry/ui", HandleUiTelemetryAsync)
            .AddEndpointFilter<SameOriginMutationFilter>();
    }

    private static IResult HandleActions(
        int? limit,
        string? traceId,
        OperatorActionRing actionRing)
    {
        int boundedLimit = Math.Clamp(limit ?? DefaultActionsLimit, 1, actionRing.Capacity);
        IReadOnlyList<OperatorActionEntry> entries = actionRing.Snapshot(boundedLimit, traceId);
        return Results.Ok(new
        {
            totalRecorded = actionRing.TotalRecorded,
            entries,
        });
    }

    private static IResult HandleTraces(
        int? limit,
        string? traceId,
        LocalSpanRingBuffer spanRing)
    {
        int boundedLimit = Math.Clamp(limit ?? DefaultTracesLimit, 1, spanRing.Capacity);
        IReadOnlyList<LocalSpanRecord> spans = spanRing.Snapshot(boundedLimit, traceId);
        return Results.Ok(new
        {
            totalRecorded = spanRing.TotalRecorded,
            spans,
        });
    }

    private static IResult HandleRecentLogs(
        int? limit,
        string? level,
        string? minLevel,
        string? traceId,
        string? category,
        RollingJsonLogProvider logProvider)
    {
        if (!RollingJsonLogProvider.TryNormalizeFilterLevel(level, out string? normalizedLevel))
        {
            return Results.BadRequest(new { error = "unrecognized level '" + level + "'; expected trace, debug, info, warning, error, or critical" });
        }

        if (!RollingJsonLogProvider.TryNormalizeFilterLevel(minLevel, out string? normalizedMinLevel))
        {
            return Results.BadRequest(new { error = "unrecognized minLevel '" + minLevel + "'; expected trace, debug, info, warning, error, or critical" });
        }

        int requestedLimit = limit ?? DefaultLogsLimit;
        IReadOnlyList<JsonObject> entries = logProvider.ReadRecentEntries(
            requestedLimit,
            normalizedLevel,
            traceId,
            category,
            normalizedMinLevel);
        return Results.Ok(new
        {
            count = entries.Count,
            entries,
        });
    }

    private static IResult HandleRecentEvents(
        int? limit,
        AppEventBus eventBus)
    {
        int boundedLimit = Math.Clamp(limit ?? DefaultEventsLimit, 1, MaxEventsLimit);
        IReadOnlyList<AppEvent> events = eventBus.Recent(boundedLimit);
        List<JsonObject> serialized = [.. events.Select(static evt => evt.ToJson())];
        return Results.Ok(new
        {
            count = serialized.Count,
            events = serialized,
        });
    }

    private static IResult HandleUiState(UiTelemetryStore uiTelemetry) =>
        Results.Ok(uiTelemetry.GetSnapshot());

    private static async Task<IResult> HandleUiTelemetryAsync(
        HttpContext http,
        UiTelemetryStore uiTelemetry,
        CancellationToken cancellationToken)
    {
        if (http.Request.ContentLength is long contentLength && contentLength > MaxUiTelemetryBodyBytes)
        {
            return Results.Json(
                new { error = "UI telemetry payload exceeds 16 KB limit" },
                statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        (byte[]? rawBytes, bool tooLarge) = await ReadBoundedBodyAsync(http.Request.Body, MaxUiTelemetryBodyBytes, cancellationToken);
        if (tooLarge)
        {
            return Results.Json(
                new { error = "UI telemetry payload exceeds 16 KB limit" },
                statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        if (rawBytes is null || rawBytes.Length == 0)
        {
            return Results.BadRequest(new { error = "request body must be a JSON object" });
        }

        JsonObject? body = TryParseBody(rawBytes);
        if (body is null)
        {
            return Results.BadRequest(new { error = "request body must be a valid JSON object" });
        }

        (List<JsonObject>? items, string? validationError) = ExtractValidatedEvents(body);
        if (validationError is not null || items is null)
        {
            return Results.BadRequest(new { error = validationError ?? "invalid UI telemetry payload" });
        }

        List<UiTelemetryEvent> recorded = new(items.Count);
        foreach (JsonObject item in items)
        {
            recorded.Add(uiTelemetry.RecordEvent(item));
        }

        string? traceId = recorded[^1].TraceId
            ?? (Activity.Current is { TraceId: var currentTrace } && currentTrace != default
                ? currentTrace.ToString()
                : null);

        return Results.Ok(new
        {
            accepted = recorded.Count,
            traceId,
        });
    }

    internal static async Task<(byte[]? Bytes, bool TooLarge)> ReadBoundedBodyAsync(
        Stream stream,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[ReadChunkSize];
        int totalRead = 0;

        while (true)
        {
            int remainingAllowed = maxBytes - totalRead + 1;
            int toRead = Math.Min(chunk.Length, remainingAllowed);
            int read = await stream.ReadAsync(chunk.AsMemory(0, toRead), cancellationToken);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
            if (totalRead > maxBytes)
            {
                return (null, true);
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }

        return (buffer.ToArray(), false);
    }

    private static JsonObject? TryParseBody(byte[] rawBytes)
    {
        try
        {
            string json = Encoding.UTF8.GetString(rawBytes);
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static (List<JsonObject>? Events, string? Error) ExtractValidatedEvents(JsonObject body)
    {
        if (body["events"] is JsonArray batch)
        {
            return ValidateBatch(batch);
        }

        string? kind = body["kind"] is JsonValue value && value.TryGetValue(out string? text) ? text : null;
        if (!UiTelemetryStore.IsAllowedKind(kind))
        {
            return (null, "event kind is missing or not allowlisted");
        }

        return ([body], null);
    }

    private static (List<JsonObject>? Events, string? Error) ValidateBatch(JsonArray batch)
    {
        if (batch.Count == 0 || batch.Count > MaxUiTelemetryBatchSize)
        {
            return (null, "events batch must contain between 1 and 50 items");
        }

        List<JsonObject> items = new(batch.Count);
        foreach (JsonNode? node in batch)
        {
            if (node is not JsonObject item)
            {
                return (null, "each batch item must be a JSON object");
            }

            string? kind = item["kind"] is JsonValue value && value.TryGetValue(out string? text) ? text : null;
            if (!UiTelemetryStore.IsAllowedKind(kind))
            {
                return (null, "batch contains a missing or disallowed event kind");
            }

            items.Add(item);
        }

        return (items, null);
    }
}
