using System.Diagnostics;
using System.Globalization;

namespace ClaudeCodeAccountRotation.App.Observability;

internal sealed record LocalSpanEvent(
    DateTimeOffset Timestamp,
    string Name,
    IReadOnlyDictionary<string, string> Attributes);

internal sealed record LocalSpanRecord
{
    public required string TraceId { get; init; }

    public required string SpanId { get; init; }

    public string? ParentSpanId { get; init; }

    public required string Name { get; init; }

    public required string Kind { get; init; }

    public required DateTimeOffset StartTimeUtc { get; init; }

    public required double DurationMs { get; init; }

    public required string Status { get; init; }

    public string? StatusDescription { get; init; }

    public required IReadOnlyDictionary<string, string> Attributes { get; init; }

    public required IReadOnlyList<LocalSpanEvent> Events { get; init; }
}

internal sealed class LocalSpanRingBuffer
{
    public const int DefaultCapacity = 500;
    public const int MinCapacity = 16;
    public const int MaxCapacity = 2000;
    private const int DurationRoundingDigits = 3;

    private readonly Lock _mutex = new();
    private readonly LocalSpanRecord[] _buffer;
    private int _head;
    private int _count;
    private long _totalRecorded;

    public LocalSpanRingBuffer(int capacity = DefaultCapacity)
    {
        int bounded = Math.Clamp(capacity, MinCapacity, MaxCapacity);
        _buffer = new LocalSpanRecord[bounded];
    }

    public int Capacity => _buffer.Length;

    public long TotalRecorded
    {
        get
        {
            lock (_mutex)
            {
                return _totalRecorded;
            }
        }
    }

    public void Record(Activity activity)
    {
        ArgumentNullException.ThrowIfNull(activity);
        if (activity.TraceId == default || activity.SpanId == default)
        {
            return;
        }

        DateTime utcStart = activity.StartTimeUtc.Kind == DateTimeKind.Utc
            ? activity.StartTimeUtc
            : DateTime.SpecifyKind(activity.StartTimeUtc, DateTimeKind.Utc);

        LocalSpanRecord record = new()
        {
            TraceId = activity.TraceId.ToString(),
            SpanId = activity.SpanId.ToString(),
            ParentSpanId = activity.ParentSpanId == default ? null : activity.ParentSpanId.ToString(),
            Name = RollingJsonLogProvider.RedactSecrets(activity.DisplayName),
            Kind = activity.Kind.ToString().ToLowerInvariant(),
            StartTimeUtc = new DateTimeOffset(utcStart),
            DurationMs = Math.Round(Math.Max(0.0, activity.Duration.TotalMilliseconds), DurationRoundingDigits),
            Status = activity.Status.ToString().ToLowerInvariant(),
            StatusDescription = string.IsNullOrWhiteSpace(activity.StatusDescription)
                ? null
                : RollingJsonLogProvider.RedactSecrets(activity.StatusDescription),
            Attributes = ScrubTagObjects(activity.TagObjects),
            Events = ScrubEvents(activity.Events),
        };

        Store(record);
    }

    public void Record(LocalSpanRecord span)
    {
        ArgumentNullException.ThrowIfNull(span);
        LocalSpanRecord scrubbed = span with
        {
            Name = RollingJsonLogProvider.RedactSecrets(span.Name),
            StatusDescription = span.StatusDescription is null
                ? null
                : RollingJsonLogProvider.RedactSecrets(span.StatusDescription),
            Attributes = ScrubStringDictionary(span.Attributes),
            Events = ScrubEventRecords(span.Events),
        };

        Store(scrubbed);
    }

    public IReadOnlyList<LocalSpanRecord> Snapshot(int? limit = null, string? traceId = null)
    {
        string? normalizedTraceId = string.IsNullOrWhiteSpace(traceId) ? null : traceId.Trim();
        lock (_mutex)
        {
            int maxItems = limit is int requested && requested > 0
                ? Math.Min(requested, _count)
                : _count;
            List<LocalSpanRecord> result = new(maxItems);

            for (int index = 0; index < _count && result.Count < maxItems; index++)
            {
                int slot = (_head - 1 - index + _buffer.Length) % _buffer.Length;
                LocalSpanRecord item = _buffer[slot];
                if (normalizedTraceId is not null
                    && !string.Equals(item.TraceId, normalizedTraceId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                result.Add(item);
            }

            return result;
        }
    }

    private void Store(LocalSpanRecord record)
    {
        lock (_mutex)
        {
            _buffer[_head] = record;
            _head = (_head + 1) % _buffer.Length;
            if (_count < _buffer.Length)
            {
                _count++;
            }

            _totalRecorded++;
        }
    }

    internal static Dictionary<string, string> ScrubTagObjects(IEnumerable<KeyValuePair<string, object?>> tags)
    {
        Dictionary<string, string> result = new(StringComparer.Ordinal);
        foreach ((string key, object? value) in tags)
        {
            if (value is null || OtlpJsonExporter.IsSensitiveAttributeKey(key))
            {
                continue;
            }

            string raw = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            result[key] = RollingJsonLogProvider.RedactSecrets(raw);
        }

        return result;
    }

    private static Dictionary<string, string> ScrubStringDictionary(IReadOnlyDictionary<string, string> attributes)
    {
        Dictionary<string, string> result = new(StringComparer.Ordinal);
        foreach ((string key, string value) in attributes)
        {
            if (OtlpJsonExporter.IsSensitiveAttributeKey(key))
            {
                continue;
            }

            result[key] = RollingJsonLogProvider.RedactSecrets(value);
        }

        return result;
    }

    private static List<LocalSpanEvent> ScrubEvents(IEnumerable<ActivityEvent> events)
    {
        List<LocalSpanEvent> result = [];
        foreach (ActivityEvent evt in events)
        {
            result.Add(new LocalSpanEvent(
                evt.Timestamp,
                RollingJsonLogProvider.RedactSecrets(evt.Name),
                ScrubTagObjects(evt.Tags)));
        }

        return result;
    }

    private static List<LocalSpanEvent> ScrubEventRecords(IReadOnlyList<LocalSpanEvent> events)
    {
        List<LocalSpanEvent> result = new(events.Count);
        foreach (LocalSpanEvent evt in events)
        {
            result.Add(new LocalSpanEvent(
                evt.Timestamp,
                RollingJsonLogProvider.RedactSecrets(evt.Name),
                ScrubStringDictionary(evt.Attributes)));
        }

        return result;
    }
}
