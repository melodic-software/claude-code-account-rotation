using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

/// <summary>
/// One change of which account backs one half of a CI role. <see cref="Account"/>
/// is null when the half now has no account, <see cref="Previous"/> when it had
/// none. Names and dates only: no secret value reaches this type.
/// </summary>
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

    public JsonObject ToJson()
    {
        JsonObject role = new()
        {
            ["prefix"] = Role.Prefix,
            [Role.Scope == CiSecretScope.Repository ? "repository" : "organization"] = Role.Owner,
        };
        if (Role.TokenSecretOverride is not null)
        {
            role["tokenSecret"] = Role.TokenSecretOverride;
        }

        return new JsonObject
        {
            ["at"] = At.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["role"] = role,
            ["half"] = Half,
            ["account"] = Account,
            ["previous"] = Previous,
            ["via"] = Via,
        };
    }
}

/// <summary>The routes a role half can change by; a line naming any other is skipped on read.</summary>
internal static class LaneVia
{
    /// <summary>Generate CI token or Assign to role recorded a token or key half.</summary>
    public const string Assign = "assign";

    /// <summary>Push API key recorded a key half.</summary>
    public const string Push = "push";

    /// <summary>An edit of the roster entry.</summary>
    public const string Edit = "edit";

    /// <summary>The account left the roster.</summary>
    public const string Delete = "delete";

    /// <summary>Unattended API key auto-rotation moved a key half.</summary>
    public const string AutoRotate = "auto-rotate";

    public static bool IsKnown(string? via) => via is Assign or Push or Edit or Delete or AutoRotate;
}

/// <summary>
/// <c>lane-history.jsonl</c> under app data: an append-only record of which
/// account backed which half of which role, and when. One JSON object per line.
/// A missing file reads as empty and a line that does not parse is skipped, so
/// a write cut short costs that line and no other.
/// <para>
/// Bounded at two files: an append that finds the file at <see cref="MaxBytes"/>
/// or more first renames it to <see cref="PreviousFileName"/>, replacing the one
/// before, and reads cover both, oldest first.
/// </para>
/// </summary>
internal sealed partial class LaneHistoryFile
{
    public const string FileName = "lane-history.jsonl";

    public const string PreviousFileName = FileName + ".1";

    /// <summary>The same 1 MiB the follower-log wrapper caps <c>follower.log</c> generations at.</summary>
    public const long MaxBytes = 1_048_576;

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

    /// <summary>
    /// One entry per role half whose account differs between the two rosters.
    /// The account of a half is the entry that has it set; a role the new
    /// roster lacks has none.
    /// </summary>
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

    /// <summary>The entries at or after <paramref name="since"/> (all when null), oldest first.</summary>
    public async Task<IReadOnlyList<LaneHistoryEntry>> ReadAsync(DateTimeOffset? since, CancellationToken cancellationToken)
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

    /// <summary>
    /// A rename that fails leaves the file where it is, so the entries still land
    /// and the next append tries again: history outranks the size bound.
    /// </summary>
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
            if (JsonNode.Parse(line) is not JsonObject entry || entry["role"] is not JsonObject role)
            {
                return null;
            }

            string? half = Text(entry, "half");
            string? via = Text(entry, "via");
            if (half is not (LaneHistoryEntry.TokenHalf or LaneHistoryEntry.KeyHalf)
                || !LaneVia.IsKnown(via)
                || !DateTimeOffset.TryParse(Text(entry, "at"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset at))
            {
                return null;
            }

            Result<CiRole, string> parsed = CiRole.Parse(Text(role, "prefix") ?? string.Empty, Text(role, "tokenSecret"), Text(role, "repository"), Text(role, "organization"));
            return parsed.IsFailure
                ? null
                : new LaneHistoryEntry(at, parsed.Value, half, Text(entry, "account"), Text(entry, "previous"), via!);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonObject node, string key) =>
        node[key] is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) ? text : null;
}
