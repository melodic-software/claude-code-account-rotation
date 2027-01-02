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
    private readonly RingBuffer<LocalSpanRecord> _spans;

    public LocalSpanRingBuffer(int capacity = DefaultCapacity)
    {
        int bounded = Math.Clamp(capacity, MinCapacity, MaxCapacity);
        _spans = new RingBuffer<LocalSpanRecord>(bounded);
    }

    public int Capacity => _spans.Capacity;

    public long TotalRecorded
    {
        get
        {
            lock (_mutex)
            {
                return _spans.TotalAdded;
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

        Record(new LocalSpanRecord
        {
            TraceId = activity.TraceId.ToString(),
            SpanId = activity.SpanId.ToString(),
            ParentSpanId = activity.ParentSpanId == default ? null : activity.ParentSpanId.ToString(),
            Name = activity.DisplayName,
            Kind = activity.Kind.ToString().ToLowerInvariant(),
            StartTimeUtc = new DateTimeOffset(utcStart),
            DurationMs = Math.Round(Math.Max(0.0, activity.Duration.TotalMilliseconds), DurationRoundingDigits),
            Status = activity.Status.ToString().ToLowerInvariant(),
            StatusDescription = string.IsNullOrWhiteSpace(activity.StatusDescription) ? null : activity.StatusDescription,
            Attributes = ToStringAttributes(activity.TagObjects),
            Events =
            [
                .. activity.Events.Select(static evt =>
                    new LocalSpanEvent(evt.Timestamp, evt.Name, ToStringAttributes(evt.Tags))),
            ],
        });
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
            Attributes = ScrubAttributes(span.Attributes),
            Events = ScrubEvents(span.Events),
        };

        lock (_mutex)
        {
            _spans.Add(scrubbed);
        }
    }

    public IReadOnlyList<LocalSpanRecord> Snapshot(int? limit = null, string? traceId = null)
    {
        string? wanted = string.IsNullOrWhiteSpace(traceId) ? null : traceId.Trim();
        lock (_mutex)
        {
            return _spans.Newest(
                limit,
                wanted is null ? null : item => string.Equals(item.TraceId, wanted, StringComparison.OrdinalIgnoreCase));
        }
    }

    private static Dictionary<string, string> ToStringAttributes(IEnumerable<KeyValuePair<string, object?>> tags)
    {
        Dictionary<string, string> result = [with(StringComparer.Ordinal)];
        foreach ((string key, object? value) in tags)
        {
            if (value is not null)
            {
                result[key] = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            }
        }

        return result;
    }

    private static Dictionary<string, string> ScrubAttributes(IReadOnlyDictionary<string, string> attributes)
    {
        Dictionary<string, string> result = [with(StringComparer.Ordinal)];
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

    private static List<LocalSpanEvent> ScrubEvents(IReadOnlyList<LocalSpanEvent> events)
    {
        List<LocalSpanEvent> result = [with(events.Count)];
        foreach (LocalSpanEvent evt in events)
        {
            result.Add(new LocalSpanEvent(
                evt.Timestamp,
                RollingJsonLogProvider.RedactSecrets(evt.Name),
                ScrubAttributes(evt.Attributes)));
        }

        return result;
    }
}
