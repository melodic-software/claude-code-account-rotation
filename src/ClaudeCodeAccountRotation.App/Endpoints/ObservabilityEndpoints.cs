using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;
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

    private sealed record RecentLogsQuery(int? Limit, string? Level, string? MinLevel, string? TraceId, string? Category);

    private static IResult HandleRecentLogs([AsParameters] RecentLogsQuery query, RollingJsonLogProvider logProvider)
    {
        (int? limit, string? level, string? minLevel, string? traceId, string? category) = query;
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
        Result<JsonObject, IResult> body = await ReadBoundedJsonObjectAsync(
            http.Request,
            MaxUiTelemetryBodyBytes,
            tooLargeError: "UI telemetry payload exceeds 16 KB limit",
            invalidError: "request body must be a valid JSON object",
            cancellationToken);
        if (body.IsFailure)
        {
            return body.Error;
        }

        (List<JsonObject>? items, string? validationError) = ExtractValidatedEvents(body.Value);
        if (validationError is not null || items is null)
        {
            return Results.BadRequest(new { error = validationError ?? "invalid UI telemetry payload" });
        }

        List<UiTelemetryEvent> recorded = [with(items.Count)];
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

    internal static async Task<Result<JsonObject, IResult>> ReadBoundedJsonObjectAsync(
        HttpRequest request,
        int maxBytes,
        string tooLargeError,
        string invalidError,
        CancellationToken cancellationToken)
    {
        if (request.ContentLength > maxBytes || await ReadBoundedBodyAsync(request.Body, maxBytes, cancellationToken) is not byte[] rawBytes)
        {
            return Result<JsonObject, IResult>.Failure(Results.Json(
                new { error = tooLargeError },
                statusCode: StatusCodes.Status413PayloadTooLarge));
        }

        if (rawBytes.Length == 0)
        {
            return Result<JsonObject, IResult>.Failure(Results.BadRequest(new { error = "request body must be a JSON object" }));
        }

        return TryParseBody(rawBytes) is JsonObject body
            ? Result<JsonObject, IResult>.Success(body)
            : Result<JsonObject, IResult>.Failure(Results.BadRequest(new { error = invalidError }));
    }

    private static async Task<byte[]?> ReadBoundedBodyAsync(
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
                return null;
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }

        return buffer.ToArray();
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

        string? kind = JsonText.ReadString(body, "kind");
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

        List<JsonObject> items = [with(batch.Count)];
        foreach (JsonNode? node in batch)
        {
            if (node is not JsonObject item)
            {
                return (null, "each batch item must be a JSON object");
            }

            string? kind = JsonText.ReadString(item, "kind");
            if (!UiTelemetryStore.IsAllowedKind(kind))
            {
                return (null, "batch contains a missing or disallowed event kind");
            }

            items.Add(item);
        }

        return (items, null);
    }
}
