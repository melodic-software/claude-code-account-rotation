using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Quota;

internal sealed record CiLaneAttributionSummary(
    string Role,
    double DeltaPercent,
    double PctShare,
    int Runs7d);

internal sealed partial class CiLaneAttributionStore : IDisposable
{
    public const string FileName = "ci-lane-attribution.json";

    public const int RetentionDays = 30;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _stateLock = new();
    private readonly string _path;
    private readonly ILogger _logger;
    private readonly Dictionary<string, AccountWatermark> _watermarks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(DateOnly Day, string Role), DailyBucket> _buckets = [];
    private bool _loaded;
    private int _disposed;

    public CiLaneAttributionStore(string appDataDirectory, ILogger<CiLaneAttributionStore>? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        _path = Path.Combine(Path.GetFullPath(appDataDirectory), FileName);
        _logger = logger ?? NullLogger<CiLaneAttributionStore>.Instance;
    }

    public async Task RecordUsageSnapshotAsync(
        AccountEmail account,
        UsageSnapshot snapshot,
        Roster roster,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(roster);

        UsageLimit? weekly = snapshot.Limits.FirstOrDefault(limit =>
            limit.Kind == LimitKind.WeeklyAll && !limit.HasResetBy(snapshot.CapturedAt));
        if (weekly is null)
        {
            return;
        }

        await EnsureLoadedAsync(cancellationToken);

        RosterEntry? entry = roster.Find(account);
        List<string> roles = RolesOf(entry);

        bool changed = false;
        var day = DateOnly.FromDateTime(snapshot.CapturedAt.UtcDateTime);

        lock (_stateLock)
        {
            bool hasPrevious = _watermarks.TryGetValue(account.Value, out AccountWatermark? previous);
            bool rolesSwitchedAway = hasPrevious
                && previous!.Roles is { Count: > 0 } prevRoles
                && !RolesEqual(prevRoles, roles);
            if (hasPrevious
                && !rolesSwitchedAway
                && SameWindow(previous!.WeeklyResetsAt, weekly.ResetsAt)
                && weekly.Percent > previous.WeeklyPercent
                && roles.Count > 0)
            {
                AttributeDeltaLocked(day, weekly.Percent - previous.WeeklyPercent, roles);
                changed = true;
            }

            bool watermarkChanged = !hasPrevious
                || Math.Abs(previous!.WeeklyPercent - weekly.Percent) > 1e-6
                || !SameWindow(previous.WeeklyResetsAt, weekly.ResetsAt)
                || !RolesEqual(previous.Roles ?? [], roles);
            _watermarks[account.Value] = new AccountWatermark(weekly.Percent, weekly.ResetsAt, snapshot.CapturedAt, roles);
            changed |= watermarkChanged;
            changed |= PruneOldBucketsLocked(day);
        }

        if (changed)
        {
            await PersistAsync(cancellationToken);
        }
    }

    public async Task HandleRoleTransitionAsync(
        Roster before,
        Roster after,
        Func<AccountEmail, UsageSnapshot?> currentSnapshotFor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(currentSnapshotFor);

        HashSet<AccountEmail> candidates =
        [
            .. before.Entries.Where(static entry => entry.BacksCiRole).Select(static entry => entry.Email),
            .. after.Entries.Where(static entry => entry.BacksCiRole).Select(static entry => entry.Email),
        ];

        List<(AccountEmail Account, List<string> BeforeRoles, List<string> AfterRoles)> transitions = [];
        foreach (AccountEmail email in candidates)
        {
            List<string> beforeRoles = RolesOf(before.Find(email));
            List<string> afterRoles = RolesOf(after.Find(email));
            if (!RolesEqual(beforeRoles, afterRoles))
            {
                transitions.Add((email, beforeRoles, afterRoles));
            }
        }

        if (transitions.Count == 0)
        {
            return;
        }

        await EnsureLoadedAsync(cancellationToken);

        bool changed = false;
        lock (_stateLock)
        {
            foreach ((AccountEmail account, List<string> beforeRoles, List<string> afterRoles) in transitions)
            {
                UsageSnapshot? current = currentSnapshotFor(account);
                UsageLimit? weekly = current?.Limits.FirstOrDefault(limit =>
                    limit.Kind == LimitKind.WeeklyAll && !limit.HasResetBy(current.CapturedAt));

                if (current is not null && weekly is not null)
                {
                    var day = DateOnly.FromDateTime(current.CapturedAt.UtcDateTime);
                    if (beforeRoles.Count > 0
                        && _watermarks.TryGetValue(account.Value, out AccountWatermark? previous)
                        && SameWindow(previous.WeeklyResetsAt, weekly.ResetsAt)
                        && weekly.Percent > previous.WeeklyPercent
                        && (previous.Roles is null || previous.Roles.Count == 0 || RolesEqual(previous.Roles, beforeRoles)))
                    {
                        AttributeDeltaLocked(day, weekly.Percent - previous.WeeklyPercent, beforeRoles);
                    }

                    _watermarks[account.Value] = new AccountWatermark(weekly.Percent, weekly.ResetsAt, current.CapturedAt, afterRoles);
                    _ = PruneOldBucketsLocked(day);
                    changed = true;
                }
                else if (_watermarks.Remove(account.Value))
                {
                    changed = true;
                }
            }
        }

        if (changed)
        {
            await PersistAsync(cancellationToken);
        }
    }

    public async Task RecordCiRunsAsync(string role, int runs, DateTimeOffset at, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(role) || runs <= 0)
        {
            return;
        }

        await EnsureLoadedAsync(cancellationToken);
        var day = DateOnly.FromDateTime(at.UtcDateTime);
        string normalized = NormalizeRole(role);

        lock (_stateLock)
        {
            (DateOnly, string) key = (day, normalized);
            DailyBucket current = _buckets.GetValueOrDefault(key) ?? new DailyBucket(0.0, 0);
            _buckets[key] = current with { Runs = current.Runs + runs };
            _ = PruneOldBucketsLocked(day);
        }

        await PersistAsync(cancellationToken);
    }

    public IReadOnlyList<CiLaneAttributionSummary> GetSummary(TimeSpan window, DateTimeOffset now)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return [];
        }

        EnsureLoadedSync();
        if (Volatile.Read(ref _disposed) != 0)
        {
            return [];
        }

        int days = Math.Max(1, (int)Math.Ceiling(window.TotalDays));
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        DateOnly cutoff = today.AddDays(-(days - 1));

        Dictionary<string, (double Delta, int Runs)> totals = new(StringComparer.OrdinalIgnoreCase);
        lock (_stateLock)
        {
            foreach (((DateOnly day, string role), DailyBucket bucket) in _buckets)
            {
                if (day < cutoff || day > today)
                {
                    continue;
                }

                (double delta, int runs) = totals.GetValueOrDefault(role);
                totals[role] = (delta + bucket.DeltaPercent, runs + bucket.Runs);
            }
        }

        if (totals.Count == 0)
        {
            return [];
        }

        double grandTotal = totals.Values.Sum(static item => item.Delta);
        return
        [
            .. totals
                .OrderByDescending(static pair => pair.Value.Delta)
                .ThenBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => new CiLaneAttributionSummary(
                    pair.Key,
                    Math.Round(pair.Value.Delta, 2),
                    grandTotal > 0 ? Math.Round((pair.Value.Delta / grandTotal) * 100.0, 1) : 0.0,
                    pair.Value.Runs)),
        ];
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _gate.Dispose();
    }

    private async Task EnsureLoadedAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _loaded))
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_loaded)
            {
                return;
            }

            if (File.Exists(_path))
            {
                byte[] bytes = await SharedFileReader.ReadAllBytesAsync(_path, cancellationToken);
                ParseDocument(bytes);
            }

            Volatile.Write(ref _loaded, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            LogLoadFailed(exception.GetType().Name);
            Volatile.Write(ref _loaded, true);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void EnsureLoadedSync()
    {
        if (Volatile.Read(ref _loaded) || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            _gate.Wait();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (_loaded || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (File.Exists(_path))
            {
                ParseDocument(File.ReadAllBytes(_path));
            }

            Volatile.Write(ref _loaded, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            LogLoadFailed(exception.GetType().Name);
            Volatile.Write(ref _loaded, true);
        }
        finally
        {
            try
            {
                _gate.Release();
            }
            catch (ObjectDisposedException exception)
            {
                _ = exception;
            }
        }
    }

    private void ParseDocument(byte[] bytes)
    {
        if (JsonNode.Parse(bytes) is not JsonObject root)
        {
            return;
        }

        lock (_stateLock)
        {
            if (root["buckets"] is JsonArray buckets)
            {
                foreach (JsonObject item in buckets.OfType<JsonObject>())
                {
                    if (item["day"]?.GetValue<string>() is string dayText
                        && DateOnly.TryParseExact(dayText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day)
                        && item["role"]?.GetValue<string>() is string role
                        && !string.IsNullOrWhiteSpace(role))
                    {
                        double delta = item["deltaPercent"]?.GetValue<double>() ?? 0.0;
                        int runs = item["runs"]?.GetValue<int>() ?? 0;
                        _buckets[(day, NormalizeRole(role))] = new DailyBucket(delta, runs);
                    }
                }
            }

            if (root["watermarks"] is JsonObject marks)
            {
                foreach ((string email, JsonNode? node) in marks)
                {
                    if (node is not JsonObject mark)
                    {
                        continue;
                    }

                    double percent = mark["weeklyPercent"]?.GetValue<double>() ?? 0.0;
                    DateTimeOffset? resetsAt = ParseInstant(mark["weeklyResetsAt"]?.GetValue<string>());
                    DateTimeOffset capturedAt = ParseInstant(mark["capturedAt"]?.GetValue<string>()) ?? DateTimeOffset.MinValue;
                    IReadOnlyList<string>? roles = mark["roles"] is JsonArray rolesArray
                        ? [.. rolesArray.Select(static n => n?.GetValue<string>()).Where(static r => !string.IsNullOrWhiteSpace(r)).Select(static r => NormalizeRole(r!))]
                        : null;
                    _watermarks[email] = new AccountWatermark(percent, resetsAt, capturedAt, roles);
                }
            }
        }
    }

    private async Task PersistAsync(CancellationToken cancellationToken)
    {
        JsonObject doc = BuildDocument();
        await _gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            await AtomicJsonFile.WriteAsync(_path, doc, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogPersistFailed(exception.GetType().Name);
        }
        finally
        {
            _gate.Release();
        }
    }

    private JsonObject BuildDocument()
    {
        JsonArray buckets = [];
        JsonObject marks = [];

        lock (_stateLock)
        {
            foreach (((DateOnly day, string role), DailyBucket bucket) in _buckets
                .OrderBy(static pair => pair.Key.Day)
                .ThenBy(static pair => pair.Key.Role, StringComparer.OrdinalIgnoreCase))
            {
                buckets.Add(new JsonObject
                {
                    ["day"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["role"] = role,
                    ["deltaPercent"] = Math.Round(bucket.DeltaPercent, 4),
                    ["runs"] = bucket.Runs,
                });
            }

            foreach ((string email, AccountWatermark mark) in _watermarks.OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                JsonObject markObj = new()
                {
                    ["weeklyPercent"] = mark.WeeklyPercent,
                    ["weeklyResetsAt"] = mark.WeeklyResetsAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                    ["capturedAt"] = mark.CapturedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                };
                if (mark.Roles is not null)
                {
                    markObj["roles"] = new JsonArray([.. mark.Roles.Select(static r => (JsonNode)r)]);
                }

                marks[email] = markObj;
            }
        }

        return new JsonObject
        {
            ["buckets"] = buckets,
            ["watermarks"] = marks,
        };
    }

    private bool PruneOldBucketsLocked(DateOnly today)
    {
        DateOnly cutoff = today.AddDays(-RetentionDays);
        List<(DateOnly, string)> expired = [.. _buckets.Keys.Where(key => key.Day < cutoff)];
        foreach ((DateOnly, string) key in expired)
        {
            _buckets.Remove(key);
        }

        return expired.Count > 0;
    }

    private static bool SameWindow(DateTimeOffset? left, DateTimeOffset? right)
    {
        if (left is null && right is null)
        {
            return true;
        }

        if (left is not DateTimeOffset l || right is not DateTimeOffset r)
        {
            return false;
        }

        return Math.Abs((l - r).TotalMinutes) <= 15.0;
    }

    private void AttributeDeltaLocked(DateOnly day, double delta, List<string> roles)
    {
        double perRole = delta / roles.Count;
        foreach (string role in roles)
        {
            (DateOnly, string) key = (day, NormalizeRole(role));
            DailyBucket current = _buckets.GetValueOrDefault(key) ?? new DailyBucket(0.0, 0);
            _buckets[key] = current with { DeltaPercent = current.DeltaPercent + perRole };
        }
    }

    private static List<string> RolesOf(RosterEntry? entry) => entry is null
        ? []
        : [.. entry.CiRoles.Select(static assignment => RoleKeyOf(assignment.Role)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];

    private static string RoleKeyOf(CiRole role)
    {
        if (!string.IsNullOrWhiteSpace(role.Prefix))
        {
            return NormalizeRole(role.Prefix);
        }

        return !string.IsNullOrWhiteSpace(role.TokenSecretOverride)
            ? NormalizeRole(role.TokenSecretOverride)
            : "legacy";
    }

    private static bool RolesEqual(IReadOnlyList<string> left, List<string> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        if (left.Count == 0)
        {
            return true;
        }

        HashSet<string> leftSet = new(left.Select(NormalizeRole), StringComparer.OrdinalIgnoreCase);
        return right.All(role => leftSet.Contains(NormalizeRole(role)));
    }

    private static string NormalizeRole(string role) => role.Trim().ToLowerInvariant();

    private static DateTimeOffset? ParseInstant(string? text) =>
        !string.IsNullOrWhiteSpace(text)
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsed)
            ? parsed
            : null;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not load CI lane attribution store ({ExceptionType})")]
    private partial void LogLoadFailed(string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not persist CI lane attribution store ({ExceptionType})")]
    private partial void LogPersistFailed(string exceptionType);

    private sealed record AccountWatermark(
        double WeeklyPercent,
        DateTimeOffset? WeeklyResetsAt,
        DateTimeOffset CapturedAt,
        IReadOnlyList<string>? Roles = null);

    private sealed record DailyBucket(double DeltaPercent, int Runs);
}
