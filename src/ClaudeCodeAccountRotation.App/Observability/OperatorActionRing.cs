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

    private static readonly HashSet<string> _allowedActors =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "ui",
        "mcp",
        "cli",
        "peer",
        "auto",
    ];

    private readonly Lock _mutex = new();
    private readonly RingBuffer<OperatorActionEntry> _entries;

    public OperatorActionRing(int capacity = DefaultCapacity)
    {
        int bounded = Math.Clamp(capacity, MinCapacity, MaxCapacity);
        _entries = new RingBuffer<OperatorActionEntry>(bounded);
    }

    public int Capacity => _entries.Capacity;

    public long TotalRecorded
    {
        get
        {
            lock (_mutex)
            {
                return _entries.TotalAdded;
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
        bool needsId = string.IsNullOrWhiteSpace(entry.ActionId);
        OperatorActionEntry scrubbed = entry with
        {
            ActionId = needsId ? string.Empty : RollingJsonLogProvider.RedactSecrets(entry.ActionId.Trim()),
            TraceId = ActivityIds.ResolveTraceId(entry.TraceId, Activity.Current),
            Actor = NormalizeActor(entry.Actor),
            Action = RollingJsonLogProvider.RedactSecrets(entry.Action),
            Method = entry.Method.Trim().ToUpperInvariant(),
            Path = RollingJsonLogProvider.RedactSecrets(entry.Path),
            DurationMs = Math.Round(Math.Max(0.0, entry.DurationMs), DurationRoundingDigits),
            Outcome = RollingJsonLogProvider.RedactSecrets(entry.Outcome),
            Summary = RollingJsonLogProvider.RedactSecrets(entry.Summary),
        };

        lock (_mutex)
        {
            if (needsId)
            {
                long nextId = _entries.TotalAdded + 1;
                scrubbed = scrubbed with { ActionId = "act-" + nextId.ToString(CultureInfo.InvariantCulture) };
            }

            _entries.Add(scrubbed);
            return scrubbed;
        }
    }

    public IReadOnlyList<OperatorActionEntry> Snapshot(int? limit = null, string? traceId = null)
    {
        string? wanted = string.IsNullOrWhiteSpace(traceId) ? null : traceId.Trim();
        lock (_mutex)
        {
            return _entries.Newest(
                limit,
                wanted is null ? null : item => string.Equals(item.TraceId, wanted, StringComparison.OrdinalIgnoreCase));
        }
    }
}
