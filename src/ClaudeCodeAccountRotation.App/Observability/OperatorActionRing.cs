using System.Diagnostics;
using System.Globalization;

namespace ClaudeCodeAccountRotation.App.Observability;

internal sealed record OperatorActionEntry
{
    public string ActionId { get; init; } = string.Empty;

    public required DateTimeOffset Timestamp { get; init; }

    public string? TraceId { get; init; }

    public required string Actor { get; init; }

    public required string Action { get; init; }

    public required string Method { get; init; }

    public required string Path { get; init; }

    public required int StatusCode { get; init; }

    public required double DurationMs { get; init; }

    public required string Outcome { get; init; }

    public required string Summary { get; init; }
}

internal sealed class OperatorActionRing
{
    public const int DefaultCapacity = 300;
    public const int MinCapacity = 16;
    public const int MaxCapacity = 2000;
    private const int DurationRoundingDigits = 2;

    private static readonly HashSet<string> _allowedActors = new(StringComparer.OrdinalIgnoreCase)
    {
        "ui",
        "mcp",
        "cli",
        "peer",
        "auto",
    };

    private readonly Lock _mutex = new();
    private readonly OperatorActionEntry[] _buffer;
    private int _head;
    private int _count;
    private long _totalRecorded;

    public OperatorActionRing(int capacity = DefaultCapacity)
    {
        int bounded = Math.Clamp(capacity, MinCapacity, MaxCapacity);
        _buffer = new OperatorActionEntry[bounded];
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

    public static string NormalizeActor(string? actor)
    {
        if (string.IsNullOrWhiteSpace(actor))
        {
            return "auto";
        }

        string trimmed = actor.Trim().ToLowerInvariant();
        return _allowedActors.Contains(trimmed) ? trimmed : "auto";
    }

    public OperatorActionEntry Record(OperatorActionEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        string? traceId = ResolveTraceId(entry.TraceId);

        lock (_mutex)
        {
            long nextId = _totalRecorded + 1;
            string actionId = string.IsNullOrWhiteSpace(entry.ActionId)
                ? "act-" + nextId.ToString(CultureInfo.InvariantCulture)
                : RollingJsonLogProvider.RedactSecrets(entry.ActionId.Trim());

            OperatorActionEntry scrubbed = entry with
            {
                ActionId = actionId,
                TraceId = traceId,
                Actor = NormalizeActor(entry.Actor),
                Action = RollingJsonLogProvider.RedactSecrets(entry.Action),
                Method = entry.Method.Trim().ToUpperInvariant(),
                Path = RollingJsonLogProvider.RedactSecrets(entry.Path),
                DurationMs = Math.Round(Math.Max(0.0, entry.DurationMs), DurationRoundingDigits),
                Outcome = RollingJsonLogProvider.RedactSecrets(entry.Outcome),
                Summary = RollingJsonLogProvider.RedactSecrets(entry.Summary),
            };

            _buffer[_head] = scrubbed;
            _head = (_head + 1) % _buffer.Length;
            if (_count < _buffer.Length)
            {
                _count++;
            }

            _totalRecorded = nextId;
            return scrubbed;
        }
    }

    public IReadOnlyList<OperatorActionEntry> Snapshot(int? limit = null, string? traceId = null)
    {
        string? normalizedTraceId = string.IsNullOrWhiteSpace(traceId) ? null : traceId.Trim();
        lock (_mutex)
        {
            int maxItems = limit is int requested && requested > 0
                ? Math.Min(requested, _count)
                : _count;
            List<OperatorActionEntry> result = new(maxItems);

            for (int index = 0; index < _count && result.Count < maxItems; index++)
            {
                int slot = (_head - 1 - index + _buffer.Length) % _buffer.Length;
                OperatorActionEntry item = _buffer[slot];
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

    private static string? ResolveTraceId(string? supplied)
    {
        if (!string.IsNullOrWhiteSpace(supplied))
        {
            return supplied.Trim();
        }

        Activity? current = Activity.Current;
        return current is not null && current.TraceId != default
            ? current.TraceId.ToString()
            : null;
    }
}
