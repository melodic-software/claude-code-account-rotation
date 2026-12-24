using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal sealed record LaneHistoryEntry(
    DateTimeOffset At,
    CiRole Role,
    string Half,
    string? Account,
    string? Previous,
    string Via)
{
    public const string TokenHalf = "token";

    public const string KeyHalf = "key";

    public string DeduplicationKey() => string.Create(
        CultureInfo.InvariantCulture,
        $"{At.UtcDateTime:O}|{Role.Scope}|{Role.Owner.ToUpperInvariant()}|{Role.Prefix.ToUpperInvariant()}|{(Role.TokenSecretOverride ?? string.Empty).ToUpperInvariant()}|{Half.ToLowerInvariant()}|{(Account ?? string.Empty).ToLowerInvariant()}|{(Previous ?? string.Empty).ToLowerInvariant()}|{Via.ToLowerInvariant()}");

    public JsonObject ToJson() => new()
    {
        ["at"] = At.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        ["role"] = CiRoleJson.Write(Role),
        ["half"] = Half,
        ["account"] = Account,
        ["previous"] = Previous,
        ["via"] = Via,
    };
}

internal static class LaneVia
{
    public const string Assign = "assign";

    public const string Push = "push";

    public const string Edit = "edit";

    public const string Delete = "delete";

    public const string AutoRotate = "auto-rotate";

    public static bool IsKnown(string? via) => via is Assign or Push or Edit or Delete or AutoRotate;
}

internal sealed record LaneHistoryBatch(
    IReadOnlyList<LaneHistoryEntry> Entries,
    DateTimeOffset? NextCursor,
    bool HasMore,
    int EstimatedBytes,
    string? NextAfterKey = null);

internal sealed partial class LaneHistoryFile : IDisposable
{
    public const string FileName = "lane-history.jsonl";

    public const string PreviousFileName = FileName + ".1";

    public const long MaxBytes = 1_048_576;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _path;
    private readonly string _previousPath;
    private readonly ILogger _logger;

    public LaneHistoryFile(string appDataDirectory, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        string directory = Path.GetFullPath(appDataDirectory);
        _path = Path.Combine(directory, FileName);
        _previousPath = Path.Combine(directory, PreviousFileName);
        _logger = logger ?? NullLogger.Instance;
    }

    public static IReadOnlyList<LaneHistoryEntry> Diff(Roster before, Roster after, DateTimeOffset at, string via)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentOutOfRangeException.ThrowIfEqual(LaneVia.IsKnown(via), false);
        List<LaneHistoryEntry> changes = [];
        foreach (CiRole role in Roles(after).Concat(Roles(before)).Distinct())
        {
            Compare(role, LaneHistoryEntry.TokenHalf, static assignment => assignment.HasToken);
            if (role.HasKeyHalf)
            {
                Compare(role, LaneHistoryEntry.KeyHalf, static assignment => assignment.HasKey);
            }
        }

        return changes;

        void Compare(CiRole role, string half, Func<CiRoleAssignment, bool> isSet)
        {
            string? previous = Holder(before, role, isSet);
            string? account = Holder(after, role, isSet);
            if (!string.Equals(previous, account, StringComparison.OrdinalIgnoreCase))
            {
                changes.Add(new LaneHistoryEntry(at, role, half, account, previous, via));
            }
        }
    }

    public async Task AppendAsync(IReadOnlyList<LaneHistoryEntry> entries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await AppendUnguardedAsync(entries, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<LaneHistoryEntry>> ReadAsync(DateTimeOffset? since, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await ReadUnguardedAsync(since, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LaneHistoryBatch> ReadSinceAsync(
        DateTimeOffset? since,
        int maxBytes,
        CancellationToken cancellationToken,
        string? afterKey = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            IReadOnlyList<LaneHistoryEntry> raw = await ReadUnguardedAsync(since, cancellationToken);
            List<(LaneHistoryEntry Entry, string Key)> ordered = OrderedAfter(raw, since, afterKey);
            List<LaneHistoryEntry> batch = [];
            int usedBytes = 2;
            bool hasMore = false;
            DateTimeOffset? nextCursor = since;
            string? nextAfterKey = afterKey;
            string? lastKey = null;

            foreach ((LaneHistoryEntry entry, string key) in ordered)
            {
                int entryBytes = Encoding.UTF8.GetByteCount(entry.ToJson().ToJsonString()) + (batch.Count > 0 ? 1 : 0);
                if (usedBytes + entryBytes > maxBytes)
                {
                    hasMore = true;
                    if (batch.Count > 0)
                    {
                        DateTimeOffset lastAt = batch[^1].At;
                        if (entry.At > lastAt)
                        {
                            nextCursor = entry.At;
                            nextAfterKey = null;
                        }
                        else
                        {
                            nextCursor = lastAt;
                            nextAfterKey = lastKey;
                        }
                    }
                    else
                    {
                        nextCursor = entry.At;
                        nextAfterKey = key;
                        LogOversizedEntrySkipped(entryBytes, maxBytes);
                    }

                    break;
                }

                batch.Add(entry);
                lastKey = key;
                usedBytes += entryBytes;
            }

            if (!hasMore && batch.Count > 0)
            {
                DateTimeOffset lastAt = batch[^1].At;
                if (lastAt < DateTimeOffset.MaxValue)
                {
                    nextCursor = lastAt.AddTicks(1);
                    nextAfterKey = null;
                }
                else
                {
                    nextCursor = DateTimeOffset.MaxValue;
                    nextAfterKey = lastKey;
                }
            }

            int estimatedBytes = batch.Count == 0 ? 0 : usedBytes;
            return new LaneHistoryBatch(batch, nextCursor, hasMore, estimatedBytes, nextAfterKey);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static List<(LaneHistoryEntry Entry, string Key)> OrderedAfter(
        IReadOnlyList<LaneHistoryEntry> entries,
        DateTimeOffset? since,
        string? afterKey)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        List<(LaneHistoryEntry Entry, string Key)> ordered = [];
        foreach (LaneHistoryEntry entry in entries)
        {
            string key = entry.DeduplicationKey();
            bool alreadySent = afterKey is not null && entry.At == since && string.CompareOrdinal(key, afterKey) <= 0;
            if (seen.Add(key) && !alreadySent)
            {
                ordered.Add((entry, key));
            }
        }

        ordered.Sort(static (left, right) =>
        {
            int atCompare = left.Entry.At.CompareTo(right.Entry.At);
            return atCompare == 0
                ? string.CompareOrdinal(left.Key, right.Key)
                : atCompare;
        });
        return ordered;
    }

    public async Task<int> MergeEntriesAsync(
        IReadOnlyList<LaneHistoryEntry> incoming,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        if (incoming.Count == 0)
        {
            return 0;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            IReadOnlyList<LaneHistoryEntry> existing = await ReadUnguardedAsync(incoming.Min(static entry => entry.At), cancellationToken);
            HashSet<string> existingKeys = new(existing.Select(static item => item.DeduplicationKey()), StringComparer.Ordinal);
            List<LaneHistoryEntry> toAdd = [];

            foreach (LaneHistoryEntry entry in incoming)
            {
                if (entry.Half is not (LaneHistoryEntry.TokenHalf or LaneHistoryEntry.KeyHalf)
                    || !LaneVia.IsKnown(entry.Via))
                {
                    continue;
                }

                if (existingKeys.Add(entry.DeduplicationKey()))
                {
                    toAdd.Add(entry);
                }
            }

            if (toAdd.Count == 0)
            {
                return 0;
            }

            toAdd.Sort(static (left, right) => left.At.CompareTo(right.At));
            await AppendUnguardedAsync(toAdd, cancellationToken);
            return toAdd.Count;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    internal static LaneHistoryEntry? ParseJson(JsonNode? node)
    {
        if (node is not JsonObject entry || entry["role"] is not JsonObject role)
        {
            return null;
        }

        string? half = JsonText.NonBlank(entry, "half");
        string? via = JsonText.NonBlank(entry, "via");
        if (half is not (LaneHistoryEntry.TokenHalf or LaneHistoryEntry.KeyHalf)
            || !LaneVia.IsKnown(via)
            || !DateTimeOffset.TryParse(JsonText.NonBlank(entry, "at"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset at))
        {
            return null;
        }

        Result<CiRole, string> parsed = CiRoleJson.Read(role);
        return parsed.IsFailure
            ? null
            : new LaneHistoryEntry(at, parsed.Value, half, JsonText.NonBlank(entry, "account"), JsonText.NonBlank(entry, "previous"), via!);
    }

    private async Task AppendUnguardedAsync(IReadOnlyList<LaneHistoryEntry> entries, CancellationToken cancellationToken)
    {
        StringBuilder text = new();
        foreach (LaneHistoryEntry entry in entries)
        {
            text.Append(entry.ToJson().ToJsonString()).Append('\n');
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        RotateIfFull();
        FileStream stream = new(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 1, useAsync: true);
        await using (stream)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text.ToString());
            if (stream.Length > 0)
            {
                stream.Seek(-1, SeekOrigin.End);
                if (stream.ReadByte() != '\n')
                {
                    bytes = [(byte)'\n', .. bytes];
                }
            }

            stream.Seek(0, SeekOrigin.End);
            await stream.WriteAsync(bytes, cancellationToken);
        }
    }

    private async Task<IReadOnlyList<LaneHistoryEntry>> ReadUnguardedAsync(DateTimeOffset? since, CancellationToken cancellationToken)
    {
        List<LaneHistoryEntry> entries = [];
        foreach (string path in new[] { _previousPath, _path })
        {
            if (!File.Exists(path))
            {
                continue;
            }

            byte[] bytes;
            try
            {
                bytes = await SharedFileReader.ReadAllBytesAsync(path, cancellationToken);
            }
            catch (FileNotFoundException)
            {
                continue;
            }

            foreach (string line in Encoding.UTF8.GetString(bytes).Split('\n'))
            {
                if (Parse(line) is LaneHistoryEntry entry && (since is null || entry.At >= since))
                {
                    entries.Add(entry);
                }
            }
        }

        return entries;
    }

    private void RotateIfFull()
    {
        FileInfo current = new(_path);
        if (!current.Exists || current.Length < MaxBytes)
        {
            return;
        }

        try
        {
            File.Move(_path, _previousPath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogRotateFailed(FileName, PreviousFileName, exception.GetType().Name);
            LogRotateFailedDetail(FileName, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipped oversized lane-history entry ({EntryBytes} bytes > {MaxBytes} byte batch cap) to preserve sync cursor progress")]
    private partial void LogOversizedEntrySkipped(int entryBytes, int maxBytes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not rotate {File} to {Previous}: {ExceptionType}")]
    private partial void LogRotateFailed(string file, string previous, string exceptionType);

    [LoggerMessage(Level = LogLevel.Debug, Message = "the rotation of {File} failed")]
    private partial void LogRotateFailedDetail(string file, Exception exception);

    private static IEnumerable<CiRole> Roles(Roster roster) =>
        roster.Entries.SelectMany(static entry => entry.CiRoles).Select(static assignment => assignment.Role);

    private static string? Holder(Roster roster, CiRole role, Func<CiRoleAssignment, bool> isSet) =>
        roster.Entries
            .FirstOrDefault(entry => entry.CiRoles.Any(assignment => assignment.Role.Equals(role) && isSet(assignment)))
            ?.Email.Value;

    private static LaneHistoryEntry? Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        try
        {
            return ParseJson(JsonNode.Parse(line));
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
