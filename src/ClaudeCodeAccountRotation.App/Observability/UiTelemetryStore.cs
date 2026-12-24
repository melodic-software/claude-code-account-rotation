using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Observability;

internal sealed record UiToastSnapshot(
    string Level,
    string Message,
    DateTimeOffset Timestamp);

internal sealed record UiErrorEntry(
    DateTimeOffset Timestamp,
    string Message,
    string? Source,
    string? TraceId);

internal sealed record UiTelemetryEvent
{
    public required DateTimeOffset Timestamp { get; init; }

    public required string Kind { get; init; }

    public string? Action { get; init; }

    public string? Target { get; init; }

    public string? Tab { get; init; }

    public string? Level { get; init; }

    public string? Summary { get; init; }

    public string? TraceId { get; init; }

    public string? SpanId { get; init; }

    public double? DurationMs { get; init; }

    public required IReadOnlyDictionary<string, string> Attributes { get; init; }
}

internal sealed record UiStateSnapshot(
    string? ActiveTab,
    IReadOnlyList<string> RenderedAlerts,
    UiToastSnapshot? LastToast,
    IReadOnlyList<UiErrorEntry> JsErrors,
    DateTimeOffset? UpdatedAt,
    IReadOnlyList<UiTelemetryEvent> RecentEvents);

internal sealed class UiTelemetryStore
{
    public const int DefaultEventCapacity = 100;
    public const int DefaultErrorCapacity = 50;
    public const int MaxAlerts = 50;
    public const int MaxStringLength = 1024;
    private const int HexTraceIdLength = 32;
    private const int HexSpanIdLength = 16;

    private static readonly HashSet<string> _allowedKinds = new(StringComparer.Ordinal)
    {
        "ui.click",
        "ui.action",
        "ui.tab",
        "ui.confirm",
        "ui.toast",
        "ui.error",
        "ui.assertion",
        "ui.state",
    };

    private readonly Lock _mutex = new();
    private readonly UiTelemetryEvent[] _events;
    private readonly UiErrorEntry[] _errors;
    private readonly TimeProvider _clock;
    private readonly OperatorActionRing? _actionRing;
    private readonly LocalSpanRingBuffer? _spanRing;
    private OtlpJsonExporter? _otlpExporter;
    private int _eventHead;
    private int _eventCount;
    private int _errorHead;
    private int _errorCount;
    private string? _activeTab;
    private IReadOnlyList<string> _renderedAlerts = [];
    private UiToastSnapshot? _lastToast;
    private DateTimeOffset? _updatedAt;

    public UiTelemetryStore(
        TimeProvider? clock = null,
        OperatorActionRing? actionRing = null,
        LocalSpanRingBuffer? spanRing = null,
        OtlpJsonExporter? otlpExporter = null)
    {
        _clock = clock ?? TimeProvider.System;
        _actionRing = actionRing;
        _spanRing = spanRing;
        _otlpExporter = otlpExporter;
        _events = new UiTelemetryEvent[DefaultEventCapacity];
        _errors = new UiErrorEntry[DefaultErrorCapacity];
    }

    public static IReadOnlySet<string> AllowedKinds => _allowedKinds;

    public static bool IsAllowedKind(string? kind) =>
        !string.IsNullOrWhiteSpace(kind) && _allowedKinds.Contains(kind.Trim());

    public void AttachOtlpExporter(OtlpJsonExporter exporter)
    {
        ArgumentNullException.ThrowIfNull(exporter);
        Volatile.Write(ref _otlpExporter, exporter);
    }

    public UiTelemetryEvent RecordEvent(JsonObject rawEvent)
    {
        ArgumentNullException.ThrowIfNull(rawEvent);
        string kind = ReadCleanString(rawEvent, "kind") ?? string.Empty;
        if (!IsAllowedKind(kind))
        {
            throw new ArgumentException("Disallowed UI telemetry event kind.", nameof(rawEvent));
        }

        DateTimeOffset now = _clock.GetUtcNow();
        Activity? current = Activity.Current;
        string? traceId = NormalizeHexId(ReadRawString(rawEvent, "traceId"), HexTraceIdLength)
            ?? (current is not null && current.TraceId != default ? current.TraceId.ToString() : null);
        string? spanId = NormalizeHexId(ReadRawString(rawEvent, "spanId"), HexSpanIdLength);

        string? action = ReadCleanString(rawEvent, "action");
        string? target = ReadCleanString(rawEvent, "target");
        string? tab = ReadCleanString(rawEvent, "tab") ?? ReadCleanString(rawEvent, "activeTab");
        string? level = ReadCleanString(rawEvent, "level");
        string? summary = ReadCleanString(rawEvent, "summary") ?? ReadCleanString(rawEvent, "message");
        double? durationMs = ReadDouble(rawEvent, "durationMs");
        Dictionary<string, string> attributes = ExtractAttributes(rawEvent);

        UiTelemetryEvent recorded = new()
        {
            Timestamp = now,
            Kind = kind,
            Action = action,
            Target = target,
            Tab = tab,
            Level = level,
            Summary = summary,
            TraceId = traceId,
            SpanId = spanId,
            DurationMs = durationMs,
            Attributes = attributes,
        };

        UpdateState(recorded, rawEvent, now);
        ForwardToActionRing(recorded);
        ForwardToSpanRing(recorded);
        ForwardToOtlpLogs(recorded);
        return recorded;
    }

    public UiStateSnapshot GetSnapshot()
    {
        lock (_mutex)
        {
            var recentEvents = new UiTelemetryEvent[_eventCount];
            for (int index = 0; index < _eventCount; index++)
            {
                int slot = (_eventHead - 1 - index + _events.Length) % _events.Length;
                recentEvents[index] = _events[slot];
            }

            var recentErrors = new UiErrorEntry[_errorCount];
            for (int index = 0; index < _errorCount; index++)
            {
                int slot = (_errorHead - 1 - index + _errors.Length) % _errors.Length;
                recentErrors[index] = _errors[slot];
            }

            return new UiStateSnapshot(
                _activeTab,
                _renderedAlerts,
                _lastToast,
                recentErrors,
                _updatedAt,
                recentEvents);
        }
    }

    private void UpdateState(UiTelemetryEvent recorded, JsonObject rawEvent, DateTimeOffset now)
    {
        lock (_mutex)
        {
            _events[_eventHead] = recorded;
            _eventHead = (_eventHead + 1) % _events.Length;
            if (_eventCount < _events.Length)
            {
                _eventCount++;
            }

            _updatedAt = now;
            ApplyKindStateLocked(recorded, rawEvent, now);
        }
    }

    private void ApplyKindStateLocked(UiTelemetryEvent recorded, JsonObject rawEvent, DateTimeOffset now)
    {
        switch (recorded.Kind)
        {
            case "ui.tab":
                string? nextTab = recorded.Tab ?? recorded.Target;
                if (!string.IsNullOrWhiteSpace(nextTab))
                {
                    _activeTab = nextTab;
                }

                break;

            case "ui.toast":
                if (!string.IsNullOrWhiteSpace(recorded.Summary))
                {
                    _lastToast = new UiToastSnapshot(recorded.Level ?? "info", recorded.Summary, now);
                }

                break;

            case "ui.error":
                string message = recorded.Summary ?? "Unhandled UI error";
                string? source = ReadCleanString(rawEvent, "source") ?? recorded.Target;
                _errors[_errorHead] = new UiErrorEntry(now, message, source, recorded.TraceId);
                _errorHead = (_errorHead + 1) % _errors.Length;
                if (_errorCount < _errors.Length)
                {
                    _errorCount++;
                }

                break;

            case "ui.state":
                ApplyUiStateLocked(recorded, rawEvent, now);
                break;

            default:
                if (!string.IsNullOrWhiteSpace(recorded.Tab))
                {
                    _activeTab = recorded.Tab;
                }

                break;
        }
    }

    private void ApplyUiStateLocked(UiTelemetryEvent recorded, JsonObject rawEvent, DateTimeOffset now)
    {
        if (!string.IsNullOrWhiteSpace(recorded.Tab))
        {
            _activeTab = recorded.Tab;
        }

        if (rawEvent["renderedAlerts"] is JsonArray alertsArray)
        {
            List<string> scrubbedAlerts = [];
            foreach (JsonNode? item in alertsArray)
            {
                if (scrubbedAlerts.Count >= MaxAlerts)
                {
                    break;
                }

                string? text = ExtractAlertText(item);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    scrubbedAlerts.Add(text);
                }
            }

            _renderedAlerts = scrubbedAlerts;
        }

        UiToastSnapshot? toastFromState = ExtractToast(rawEvent["lastToast"], now);
        if (toastFromState is not null)
        {
            _lastToast = toastFromState;
        }
    }

    private void ForwardToActionRing(UiTelemetryEvent evt)
    {
        if (_actionRing is null || string.Equals(evt.Kind, "ui.state", StringComparison.Ordinal))
        {
            return;
        }

        bool isError = string.Equals(evt.Kind, "ui.error", StringComparison.Ordinal);
        string actionName = string.IsNullOrWhiteSpace(evt.Action) ? evt.Kind : evt.Kind + ":" + evt.Action;
        string path = string.IsNullOrWhiteSpace(evt.Tab) ? "/ui" : "/ui/" + evt.Tab;
        string summary = evt.Summary ?? evt.Target ?? actionName;

        _ = _actionRing.Record(new OperatorActionEntry
        {
            Timestamp = evt.Timestamp,
            TraceId = evt.TraceId,
            Actor = "ui",
            Action = actionName,
            Method = "UI",
            Path = path,
            StatusCode = isError ? StatusCodes.Status500InternalServerError : StatusCodes.Status200OK,
            DurationMs = evt.DurationMs ?? 0.0,
            Outcome = isError ? "error" : "ok",
            Summary = summary,
        });
    }

    private void ForwardToSpanRing(UiTelemetryEvent evt)
    {
        if (_spanRing is null)
        {
            return;
        }

        string traceId = evt.TraceId ?? ActivityTraceId.CreateRandom().ToString();
        string spanId = evt.SpanId ?? ActivitySpanId.CreateRandom().ToString();
        Activity? current = Activity.Current;
        string? parentSpanId = current is not null
            && current.TraceId != default
            && current.SpanId != default
            && string.Equals(current.TraceId.ToString(), traceId, StringComparison.Ordinal)
            && !string.Equals(current.SpanId.ToString(), spanId, StringComparison.Ordinal)
                ? current.SpanId.ToString()
                : null;
        Dictionary<string, string> attrs = new(evt.Attributes, StringComparer.Ordinal)
        {
            ["ui.kind"] = evt.Kind,
        };
        AddIfPresent(attrs, "ui.action", evt.Action);
        AddIfPresent(attrs, "ui.target", evt.Target);
        AddIfPresent(attrs, "ui.tab", evt.Tab);
        AddIfPresent(attrs, "ui.level", evt.Level);

        bool isError = string.Equals(evt.Kind, "ui.error", StringComparison.Ordinal);
        _spanRing.Record(new LocalSpanRecord
        {
            TraceId = traceId,
            SpanId = spanId,
            ParentSpanId = parentSpanId,
            Name = evt.Kind,
            Kind = "client",
            StartTimeUtc = evt.Timestamp,
            DurationMs = evt.DurationMs ?? 0.0,
            Status = isError ? "error" : "ok",
            StatusDescription = isError ? evt.Summary : null,
            Attributes = attrs,
            Events = [],
        });
    }

    private void ForwardToOtlpLogs(UiTelemetryEvent evt)
    {
        OtlpJsonExporter? exporter = Volatile.Read(ref _otlpExporter);
        if (exporter is null || !exporter.IsEnabled)
        {
            return;
        }

        LogLevel level = ResolveLogLevel(evt.Kind, evt.Level);
        string message = evt.Summary ?? evt.Action ?? evt.Kind;
        List<KeyValuePair<string, object?>> attributes =
        [
            new("ui.kind", evt.Kind),
        ];
        if (!string.IsNullOrWhiteSpace(evt.Action))
        {
            attributes.Add(new("ui.action", evt.Action));
        }

        if (!string.IsNullOrWhiteSpace(evt.Tab))
        {
            attributes.Add(new("ui.tab", evt.Tab));
        }

        if (!string.IsNullOrWhiteSpace(evt.Target))
        {
            attributes.Add(new("ui.target", evt.Target));
        }

        exporter.EnqueueLog(level, "UiTelemetry", message, evt.Timestamp, evt.TraceId, evt.SpanId, attributes);
    }

    private static LogLevel ResolveLogLevel(string kind, string? level)
    {
        if (string.Equals(kind, "ui.error", StringComparison.Ordinal))
        {
            return LogLevel.Error;
        }

        if (string.Equals(level, "error", StringComparison.OrdinalIgnoreCase))
        {
            return LogLevel.Error;
        }

        if (string.Equals(level, "warn", StringComparison.OrdinalIgnoreCase)
            || string.Equals(level, "warning", StringComparison.OrdinalIgnoreCase))
        {
            return LogLevel.Warning;
        }

        return LogLevel.Information;
    }

    private static Dictionary<string, string> ExtractAttributes(JsonObject rawEvent)
    {
        Dictionary<string, string> result = new(StringComparer.Ordinal);
        if (rawEvent["data"] is not JsonObject dataObj)
        {
            return result;
        }

        foreach ((string key, JsonNode? value) in dataObj)
        {
            if (value is null || OtlpJsonExporter.IsSensitiveAttributeKey(key))
            {
                continue;
            }

            string text = value is JsonValue scalar
                ? scalar.ToString()
                : SanitizeJsonNode(value)!.ToJsonString();
            result[key] = ScrubAndTruncate(text);
        }

        return result;
    }

    private static string? ExtractAlertText(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node is JsonValue val && val.TryGetValue(out string? text))
        {
            return ScrubAndTruncate(text);
        }

        return ScrubAndTruncate(SanitizeJsonNode(node)!.ToJsonString());
    }

    private static JsonNode? SanitizeJsonNode(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node is JsonValue)
        {
            return node.DeepClone();
        }

        if (node is JsonObject obj)
        {
            JsonObject sanitized = [];
            foreach ((string key, JsonNode? value) in obj)
            {
                if (OtlpJsonExporter.IsSensitiveAttributeKey(key))
                {
                    continue;
                }

                sanitized[key] = SanitizeJsonNode(value);
            }

            return sanitized;
        }

        if (node is JsonArray arr)
        {
            JsonArray sanitized = [];
            foreach (JsonNode? item in arr)
            {
                sanitized.Add(SanitizeJsonNode(item));
            }

            return sanitized;
        }

        return node.DeepClone();
    }

    private static UiToastSnapshot? ExtractToast(JsonNode? node, DateTimeOffset now)
    {
        if (node is null)
        {
            return null;
        }

        if (node is JsonValue val && val.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text))
        {
            return new UiToastSnapshot("info", ScrubAndTruncate(text), now);
        }

        if (node is JsonObject obj)
        {
            string? message = ReadCleanString(obj, "message") ?? ReadCleanString(obj, "summary");
            if (!string.IsNullOrWhiteSpace(message))
            {
                string level = ReadCleanString(obj, "level") ?? "info";
                return new UiToastSnapshot(level, message, now);
            }
        }

        return null;
    }

    private static string? ReadRawString(JsonObject obj, string key) =>
        obj[key] is JsonValue val && val.TryGetValue(out string? text) ? text : null;

    private static string? ReadCleanString(JsonObject obj, string key)
    {
        string? raw = ReadRawString(obj, key);
        return string.IsNullOrWhiteSpace(raw) ? null : ScrubAndTruncate(raw.Trim());
    }

    private static double? ReadDouble(JsonObject obj, string key)
    {
        if (obj[key] is not JsonValue val)
        {
            return null;
        }

        if (val.TryGetValue(out double d) && double.IsFinite(d) && d >= 0.0)
        {
            return d;
        }

        if (val.TryGetValue(out long l) && l >= 0)
        {
            return l;
        }

        return null;
    }

    private static string? NormalizeHexId(string? raw, int expectedLength)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string trimmed = raw.Trim();
        if (trimmed.Length != expectedLength)
        {
            return null;
        }

        return trimmed.Any(static ch => !Uri.IsHexDigit(ch)) ? null : trimmed.ToLowerInvariant();
    }

    private static string ScrubAndTruncate(string text)
    {
        string redacted = RollingJsonLogProvider.RedactSecrets(text);
        return redacted.Length <= MaxStringLength ? redacted : redacted[..MaxStringLength];
    }

    private static void AddIfPresent(Dictionary<string, string> target, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            target[key] = value;
        }
    }
}
