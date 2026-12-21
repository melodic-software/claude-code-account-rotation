using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

/// <summary>
/// <c>roster.json</c> under app data: the accounts the operator put on this
/// machine. Written through <see cref="AtomicJsonFile"/>, so a reader sees the
/// old list or the new one and never a torn file. An absent file is an empty
/// roster, and an entry whose e-mail no longer parses is dropped rather than
/// failing every read.
/// </summary>
internal sealed partial class RosterFile : IDisposable
{
    public const string FileName = "roster.json";

    private const string CiTokenDateFormat = "yyyy-MM-dd";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _path;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly MachineId _localMachine;
    private readonly PeerSyncTrigger? _syncTrigger;

    public RosterFile(
        string appDataDirectory,
        TimeProvider? clock = null,
        ILogger<RosterFile>? logger = null,
        MachineId? localMachine = null,
        PeerSyncTrigger? syncTrigger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        _path = Path.Combine(Path.GetFullPath(appDataDirectory), FileName);
        _clock = clock ?? TimeProvider.System;
        _logger = logger ?? NullLogger<RosterFile>.Instance;
        _localMachine = localMachine ?? MachineId.Local;
        _syncTrigger = syncTrigger;
        History = new LaneHistoryFile(appDataDirectory, _logger);
    }

    /// <summary>The record of which account backed which role half, appended to by every update.</summary>
    public LaneHistoryFile History { get; }

    public async Task<Roster> ReadAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return (await ReadSnapshotUnguardedAsync(cancellationToken)).Roster;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Reads the roster together with its per-field LWW sync metadata and deletion tombstones.</summary>
    public async Task<RosterSnapshot> ReadSnapshotAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await ReadSnapshotUnguardedAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Applies <paramref name="change"/> to the stored roster and writes the result back,
    /// recording per-field LWW stamps for this machine and then appending to the lane
    /// history one line per role half whose account changed, tagged <paramref name="via"/>.
    /// A change that hands back the roster it was given writes nothing, so a refused edit
    /// leaves the file as it found it, even one that does not parse.
    /// </summary>
    public async Task<Roster> UpdateAsync(Func<Roster, Roster> change, CancellationToken cancellationToken, string via = LaneVia.Edit)
    {
        ArgumentNullException.ThrowIfNull(change);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            RosterSnapshot beforeSnapshot = await ReadSnapshotUnguardedAsync(cancellationToken);
            Roster before = beforeSnapshot.Roster;
            Roster updated = change(before);
            if (ReferenceEquals(updated, before))
            {
                return updated;
            }

            DateTimeOffset now = _clock.GetUtcNow();
            RosterSyncMetadata updatedMeta = RosterCrDT.RecordLocalMutation(
                before,
                beforeSnapshot.Metadata,
                updated,
                new FieldStamp(now, _localMachine));

            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            await AtomicJsonFile.WriteAsync(_path, ToJson(updated, updatedMeta), cancellationToken);
            try
            {
                await History.AppendAsync(LaneHistoryFile.Diff(before, updated, now, via), CancellationToken.None);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                LogHistoryAppendFailed(LaneHistoryFile.FileName, exception.GetType().Name);
            }

            _syncTrigger?.NotifyLocalMutation();
            return updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Silent peer-sync merge write path: merges <paramref name="remote"/> into the local
    /// roster via <see cref="RosterCrDT.Merge"/> and persists the merged result atomically
    /// WITHOUT calling <see cref="LaneHistoryFile.Diff"/> so peer sync never emits duplicate
    /// synthetic lane-history lines (history syncs independently via cursor batches).
    /// </summary>
    public async Task<RosterMergeResult> MergeFromPeerAsync(RosterSnapshot remote, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(remote);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            RosterSnapshot local = await ReadSnapshotUnguardedAsync(cancellationToken);
            RosterMergeResult result = RosterCrDT.Merge(local, remote, _clock.GetUtcNow());
            if (!result.Changed)
            {
                return result;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            await AtomicJsonFile.WriteAsync(
                _path,
                ToJson(result.Merged.Roster, result.Merged.Metadata),
                cancellationToken);
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _gate.Dispose();
        History.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not append to {File}: {ExceptionType}")]
    private partial void LogHistoryAppendFailed(string file, string exceptionType);

    /// <summary>
    /// Serializes only fleet-shared roster fields plus per-field LWW metadata and
    /// deletion tombstones for peer sync. Machine-local fields (browser paths and
    /// OS keychain timestamps) are omitted on the wire.
    /// </summary>
    internal static JsonObject SerializeFleetSnapshot(RosterSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        JsonArray accounts = [];
        foreach (RosterEntry entry in snapshot.Roster.Entries)
        {
            accounts.Add(new JsonObject
            {
                ["email"] = entry.Email.Value,
                ["alias"] = entry.Alias,
                ["paused"] = entry.Paused,
                ["notes"] = entry.Notes,
                ["ciTokenGeneratedOn"] = DateText(entry.CiTokenGeneratedOn),
                ["ciTokenSecret"] = SecretToJson(entry.CiTokenSecret),
                ["costSettingsConfirmedOn"] = DateText(entry.CostSettingsConfirmedOn),
                ["apiCreditResetDay"] = entry.ApiCreditResetDay,
                ["apiCreditExhaustedAt"] = InstantText(entry.ApiCreditExhaustedAt),
                ["ciRoles"] = new JsonArray([.. entry.CiRoles.Select(RoleToJson)]),
            });
        }

        JsonObject root = new() { ["accounts"] = accounts };
        if (!snapshot.Metadata.IsEmpty)
        {
            root["sync"] = SyncMetadataToJson(snapshot.Metadata);
        }

        return root;
    }

    /// <summary>Parses a fleet-shared roster snapshot received from a peer.</summary>
    internal static RosterSnapshot? DeserializeFleetSnapshot(JsonNode? node)
    {
        if (node is not JsonObject root || root["accounts"] is not JsonArray accounts)
        {
            return null;
        }

        Roster roster = new(accounts.Select(FromJson).OfType<RosterEntry>());
        RosterSyncMetadata metadata = SyncMetadataFromJson(root["sync"]);
        return new RosterSnapshot(roster, metadata);
    }

    private static JsonObject ToJson(Roster roster, RosterSyncMetadata metadata)
    {
        JsonArray accounts = [];
        foreach (RosterEntry entry in roster.Entries)
        {
            accounts.Add(new JsonObject
            {
                ["email"] = entry.Email.Value,
                ["alias"] = entry.Alias,
                ["browser"] = entry.Browser?.ToString().ToLowerInvariant(),
                ["browserProfileDirectory"] = entry.BrowserProfileDirectory,
                ["paused"] = entry.Paused,
                ["notes"] = entry.Notes,
                ["ciTokenGeneratedOn"] = DateText(entry.CiTokenGeneratedOn),

                ["ciTokenSecret"] = SecretToJson(entry.CiTokenSecret),
                ["consoleApiKeySetOn"] = DateText(entry.ConsoleApiKeySetOn),
                ["adminKeySetOn"] = DateText(entry.AdminKeySetOn),
                ["ciTokenStoredOn"] = DateText(entry.CiTokenStoredOn),
                ["costSettingsConfirmedOn"] = DateText(entry.CostSettingsConfirmedOn),
                ["apiCreditResetDay"] = entry.ApiCreditResetDay,
                ["apiCreditExhaustedAt"] = InstantText(entry.ApiCreditExhaustedAt),
                ["ciRoles"] = new JsonArray([.. entry.CiRoles.Select(RoleToJson)]),
            });
        }

        JsonObject root = new() { ["accounts"] = accounts };
        if (!metadata.IsEmpty)
        {
            root["sync"] = SyncMetadataToJson(metadata);
        }

        return root;
    }

    private static JsonObject SyncMetadataToJson(RosterSyncMetadata metadata)
    {
        JsonObject entries = [];
        foreach ((AccountEmail email, RosterEntrySyncMetadata meta) in metadata.Entries.OrderBy(static kv => kv.Key.Value, StringComparer.Ordinal))
        {
            JsonObject entryObj = [];
            AddStampIfNonZero(entryObj, "createdAt", meta.CreatedAt);
            AddStampIfNonZero(entryObj, "deletedBefore", meta.DeletedBefore);
            AddStampIfNonZero(entryObj, "alias", meta.Alias);
            AddStampIfNonZero(entryObj, "paused", meta.Paused);
            AddStampIfNonZero(entryObj, "notes", meta.Notes);
            AddStampIfNonZero(entryObj, "ciTokenGeneratedOn", meta.CiTokenGeneratedOn);
            AddStampIfNonZero(entryObj, "costSettingsConfirmedOn", meta.CostSettingsConfirmedOn);
            AddStampIfNonZero(entryObj, "apiCreditResetDay", meta.ApiCreditResetDay);
            AddStampIfNonZero(entryObj, "apiCreditExhaustedAt", meta.ApiCreditExhaustedAt);

            if (!meta.CiRoleHalves.IsEmpty)
            {
                JsonArray halves = [];
                foreach ((CiRoleHalfKey key, CiRoleHalfStamp halfStamp) in meta.CiRoleHalves
                    .OrderBy(static kv => kv.Key.Role.Owner, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(static kv => kv.Key.Role.Scope)
                    .ThenBy(static kv => kv.Key.Role.Prefix, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(static kv => kv.Key.Role.TokenSecretOverride ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(static kv => kv.Key.Half))
                {
                    JsonObject roleObj = new()
                    {
                        ["prefix"] = key.Role.Prefix,
                        [key.Role.Scope == CiSecretScope.Repository ? "repository" : "organization"] = key.Role.Owner,
                    };
                    if (key.Role.TokenSecretOverride is not null)
                    {
                        roleObj["tokenSecret"] = key.Role.TokenSecretOverride;
                    }

                    halves.Add(new JsonObject
                    {
                        ["role"] = roleObj,
                        ["half"] = key.Half == CiRoleHalf.Token ? LaneHistoryEntry.TokenHalf : LaneHistoryEntry.KeyHalf,
                        ["at"] = halfStamp.Stamp.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
                        ["by"] = halfStamp.Stamp.UpdatedBy.Value,
                        ["deleted"] = halfStamp.IsDeleted,
                    });
                }

                entryObj["ciRoleHalves"] = halves;
            }

            if (entryObj.Count > 0)
            {
                entries[email.Value] = entryObj;
            }
        }

        JsonObject tombstones = [];
        foreach ((AccountEmail email, AccountTombstone tombstone) in metadata.Tombstones.OrderBy(static kv => kv.Key.Value, StringComparer.Ordinal))
        {
            JsonObject tombstoneObj = StampToJson(tombstone.Deleted);
            if (!tombstone.DeletedCiRoleHalves.IsEmpty)
            {
                JsonArray deletedHalves = [];
                foreach ((CiRoleHalfKey key, FieldStamp halfStamp) in tombstone.DeletedCiRoleHalves
                    .OrderBy(static kv => kv.Key.Role.Owner, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(static kv => kv.Key.Role.Scope)
                    .ThenBy(static kv => kv.Key.Role.Prefix, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(static kv => kv.Key.Role.TokenSecretOverride ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(static kv => kv.Key.Half))
                {
                    JsonObject roleObj = new()
                    {
                        ["prefix"] = key.Role.Prefix,
                        [key.Role.Scope == CiSecretScope.Repository ? "repository" : "organization"] = key.Role.Owner,
                    };
                    if (key.Role.TokenSecretOverride is not null)
                    {
                        roleObj["tokenSecret"] = key.Role.TokenSecretOverride;
                    }

                    deletedHalves.Add(new JsonObject
                    {
                        ["role"] = roleObj,
                        ["half"] = key.Half == CiRoleHalf.Token ? LaneHistoryEntry.TokenHalf : LaneHistoryEntry.KeyHalf,
                        ["at"] = halfStamp.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
                        ["by"] = halfStamp.UpdatedBy.Value,
                    });
                }

                tombstoneObj["deletedCiRoleHalves"] = deletedHalves;
            }

            tombstones[email.Value] = tombstoneObj;
        }

        return new JsonObject
        {
            ["entries"] = entries,
            ["tombstones"] = tombstones,
        };
    }

    private static void AddStampIfNonZero(JsonObject target, string propertyName, FieldStamp stamp)
    {
        if (!stamp.IsZero)
        {
            target[propertyName] = StampToJson(stamp);
        }
    }

    private static JsonObject StampToJson(FieldStamp stamp) => new()
    {
        ["at"] = stamp.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
        ["by"] = stamp.UpdatedBy.Value,
    };

    private static RosterSyncMetadata SyncMetadataFromJson(JsonNode? node)
    {
        if (node is not JsonObject syncObj)
        {
            return RosterSyncMetadata.Empty;
        }

        ImmutableDictionary<AccountEmail, RosterEntrySyncMetadata>.Builder entries =
            ImmutableDictionary.CreateBuilder<AccountEmail, RosterEntrySyncMetadata>();
        if (syncObj["entries"] is JsonObject entriesObj)
        {
            foreach ((string emailText, JsonNode? value) in entriesObj)
            {
                if (AccountEmail.Parse(emailText) is { IsSuccess: true } email && value is JsonObject entryObj)
                {
                    entries[email.Value] = EntryMetadataFromJson(entryObj);
                }
            }
        }

        ImmutableDictionary<AccountEmail, AccountTombstone>.Builder tombstones =
            ImmutableDictionary.CreateBuilder<AccountEmail, AccountTombstone>();
        if (syncObj["tombstones"] is JsonObject tombstonesObj)
        {
            foreach ((string emailText, JsonNode? value) in tombstonesObj)
            {
                if (AccountEmail.Parse(emailText) is { IsSuccess: true } email
                    && StampFromJson(value) is FieldStamp deleted
                    && !deleted.IsZero)
                {
                    ImmutableDictionary<CiRoleHalfKey, FieldStamp>.Builder deletedHalves =
                        ImmutableDictionary.CreateBuilder<CiRoleHalfKey, FieldStamp>();
                    if (value is JsonObject tombstoneObj && tombstoneObj["deletedCiRoleHalves"] is JsonArray deletedHalvesArray)
                    {
                        foreach (JsonNode? item in deletedHalvesArray)
                        {
                            if (TryParseRoleHalfStamp(item, out CiRoleHalfKey? key, out FieldStamp halfStamp))
                            {
                                deletedHalves[key!] = halfStamp;
                            }
                        }
                    }

                    tombstones[email.Value] = new AccountTombstone(email.Value, deleted, deletedHalves.ToImmutable());
                }
            }
        }

        return new RosterSyncMetadata(entries.ToImmutable(), tombstones.ToImmutable());
    }

    private static RosterEntrySyncMetadata EntryMetadataFromJson(JsonObject obj)
    {
        ImmutableDictionary<CiRoleHalfKey, CiRoleHalfStamp>.Builder halves =
            ImmutableDictionary.CreateBuilder<CiRoleHalfKey, CiRoleHalfStamp>();
        if (obj["ciRoleHalves"] is JsonArray halvesArray)
        {
            foreach (JsonNode? item in halvesArray)
            {
                if (item is JsonObject halfObj && TryParseRoleHalfStamp(halfObj, out CiRoleHalfKey? key, out FieldStamp stamp))
                {
                    bool deleted = halfObj["deleted"] is JsonValue delVal && delVal.TryGetValue(out bool isDel) && isDel;
                    halves[key!] = new CiRoleHalfStamp(stamp, deleted);
                }
            }
        }

        return new RosterEntrySyncMetadata(
            CreatedAt: StampFromJson(obj["createdAt"]) ?? FieldStamp.Zero,
            Alias: StampFromJson(obj["alias"]) ?? FieldStamp.Zero,
            Paused: StampFromJson(obj["paused"]) ?? FieldStamp.Zero,
            Notes: StampFromJson(obj["notes"]) ?? FieldStamp.Zero,
            CiTokenGeneratedOn: StampFromJson(obj["ciTokenGeneratedOn"]) ?? FieldStamp.Zero,
            CostSettingsConfirmedOn: StampFromJson(obj["costSettingsConfirmedOn"]) ?? FieldStamp.Zero,
            ApiCreditResetDay: StampFromJson(obj["apiCreditResetDay"]) ?? FieldStamp.Zero,
            ApiCreditExhaustedAt: StampFromJson(obj["apiCreditExhaustedAt"]) ?? FieldStamp.Zero,
            CiRoleHalves: halves.ToImmutable())
        {
            DeletedBefore = StampFromJson(obj["deletedBefore"]) ?? FieldStamp.Zero,
        };
    }

    private static bool TryParseRoleHalfStamp(JsonNode? item, out CiRoleHalfKey? key, out FieldStamp stamp)
    {
        key = null;
        stamp = FieldStamp.Zero;
        if (item is not JsonObject halfObj || halfObj["role"] is not JsonObject roleObj)
        {
            return false;
        }

        string? prefix = roleObj["prefix"] is JsonValue pv && pv.TryGetValue(out string? pText) ? pText : string.Empty;
        Result<CiRole, string> parsedRole = CiRole.Parse(
            prefix,
            Text(roleObj, "tokenSecret"),
            Text(roleObj, "repository"),
            Text(roleObj, "organization"));
        if (parsedRole.IsFailure)
        {
            return false;
        }

        CiRoleHalf? half = Text(halfObj, "half") switch
        {
            LaneHistoryEntry.TokenHalf => CiRoleHalf.Token,
            LaneHistoryEntry.KeyHalf => CiRoleHalf.Key,
            _ => null,
        };
        if (half is null)
        {
            return false;
        }

        FieldStamp? parsedStamp = StampFromJson(halfObj);
        if (parsedStamp is null)
        {
            return false;
        }

        key = new CiRoleHalfKey(parsedRole.Value, half.Value);
        stamp = parsedStamp.Value;
        return true;
    }

    private static FieldStamp? StampFromJson(JsonNode? node)
    {
        if (node is not JsonObject obj)
        {
            return null;
        }

        string? atText = Text(obj, "at");
        string? byText = Text(obj, "by");
        if (atText is null
            || byText is null
            || !DateTimeOffset.TryParse(atText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset at))
        {
            return null;
        }

        Result<MachineId, string> machine = MachineId.Parse(byText);
        return machine.IsSuccess ? new FieldStamp(at, machine.Value) : null;
    }

    private static JsonObject? SecretToJson(CiTokenSecret? secret)
    {
        if (secret is null)
        {
            return null;
        }

        return new JsonObject
        {
            ["name"] = secret.Name,
            [secret.Scope == CiSecretScope.Repository ? "repository" : "organization"] = secret.Owner,
        };
    }

    private static JsonNode RoleToJson(CiRoleAssignment assignment)
    {
        CiRole role = assignment.Role;
        JsonObject node = new()
        {
            ["prefix"] = role.Prefix,
            [role.Scope == CiSecretScope.Repository ? "repository" : "organization"] = role.Owner,
        };
        if (role.TokenSecretOverride is not null)
        {
            node["tokenSecret"] = role.TokenSecretOverride;
        }

        node["tokenSetOn"] = DateText(assignment.TokenSetOn);
        node["tokenSetAt"] = InstantText(assignment.TokenSetAt);
        node["keySetOn"] = DateText(assignment.KeySetOn);
        node["keySetAt"] = InstantText(assignment.KeySetAt);
        return node;
    }

    private static string? DateText(DateOnly? value) => value?.ToString(CiTokenDateFormat, CultureInfo.InvariantCulture);

    private static string? InstantText(DateTimeOffset? value) => value?.ToString("O", CultureInfo.InvariantCulture);

    private static RosterEntry? FromJson(JsonNode? node)
    {
        if (node is not JsonObject entry || Text(entry, "email") is not string address)
        {
            return null;
        }

        Result<AccountEmail, string> email = AccountEmail.Parse(address);
        if (email.IsFailure)
        {
            return null;
        }

        DateOnly? ciTokenGeneratedOn = ParseCiTokenDate(Text(entry, "ciTokenGeneratedOn"));
        return new RosterEntry(
            email.Value,
            Text(entry, "alias"),
            ParseBrowser(Text(entry, "browser")),
            Text(entry, "browserProfileDirectory"),
            entry["paused"] is JsonValue paused && paused.TryGetValue(out bool value) && value,
            Text(entry, "notes"),
            ciTokenGeneratedOn)
        {
            CiRoles = entry["ciRoles"] is JsonArray roles
                ? [.. roles.Select(RoleFromJson).OfType<CiRoleAssignment>().DistinctBy(static assignment => assignment.Role)]
                : [.. LegacyRole(entry["ciTokenSecret"], ciTokenGeneratedOn)],
            ConsoleApiKeySetOn = ParseCiTokenDate(Text(entry, "consoleApiKeySetOn")),
            AdminKeySetOn = ParseCiTokenDate(Text(entry, "adminKeySetOn")),
            CiTokenStoredOn = ParseCiTokenDate(Text(entry, "ciTokenStoredOn")),
            CostSettingsConfirmedOn = ParseCiTokenDate(Text(entry, "costSettingsConfirmedOn")),
            ApiCreditResetDay = ParseResetDay(entry["apiCreditResetDay"]),
            ApiCreditExhaustedAt = ParseInstant(Text(entry, "apiCreditExhaustedAt")),
        };
    }

    private static int? ParseResetDay(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out int day) && ApiCreditPool.IsValidResetDay(day)
            ? day
            : null;

    /// <summary>
    /// The one role an earlier release's <c>ciTokenSecret</c> names, with its
    /// token half set on <c>ciTokenGeneratedOn</c>. None for an entry with no
    /// such key or no date, or one hand-edited past the rules
    /// <see cref="CiTokenSecret.Parse"/> holds a new one to.
    /// </summary>
    private static IEnumerable<CiRoleAssignment> LegacyRole(JsonNode? node, DateOnly? tokenSetOn)
    {
        if (node is JsonObject secret && tokenSetOn is not null)
        {
            Result<CiTokenSecret, string> parsed = CiTokenSecret.Parse(Text(secret, "name"), Text(secret, "repository"), Text(secret, "organization"));
            if (parsed.IsSuccess)
            {
                yield return new CiRoleAssignment(CiRole.FromTokenSecret(parsed.Value), tokenSetOn);
            }
        }
    }

    /// <summary>
    /// One recorded role, or null for one that fails <see cref="CiRole.Parse"/>
    /// or has neither half set. A key half on a token-only role is not kept.
    /// </summary>
    private static CiRoleAssignment? RoleFromJson(JsonNode? node)
    {
        if (node is not JsonObject role)
        {
            return null;
        }

        string? prefix = role["prefix"] is JsonValue value && value.TryGetValue(out string? text) ? text : null;
        Result<CiRole, string> parsed = CiRole.Parse(prefix, Text(role, "tokenSecret"), Text(role, "repository"), Text(role, "organization"));
        if (parsed.IsFailure)
        {
            return null;
        }

        DateOnly? tokenSetOn = ParseCiTokenDate(Text(role, "tokenSetOn"));
        DateOnly? keySetOn = parsed.Value.HasKeyHalf ? ParseCiTokenDate(Text(role, "keySetOn")) : null;
        if (tokenSetOn is null && keySetOn is null)
        {
            return null;
        }

        DateTimeOffset? tokenSetAt = tokenSetOn is null ? null : ParseInstant(Text(role, "tokenSetAt"));
        DateTimeOffset? keySetAt = keySetOn is null ? null : ParseInstant(Text(role, "keySetAt"));
        return new CiRoleAssignment(parsed.Value, tokenSetOn, tokenSetAt, keySetOn, keySetAt);
    }

    private static DateOnly? ParseCiTokenDate(string? value) =>
        value is not null && DateOnly.TryParseExact(value, CiTokenDateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly parsed)
            ? parsed
            : null;

    private static DateTimeOffset? ParseInstant(string? value) =>
        value is not null && DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset parsed)
            ? parsed
            : null;

    private static BrowserFamily? ParseBrowser(string? value) =>
        Enum.TryParse(value, ignoreCase: true, out BrowserFamily browser) ? browser : null;

    private static string? Text(JsonObject entry, string key) =>
        entry[key] is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) ? text : null;

    private async Task<RosterSnapshot> ReadSnapshotUnguardedAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
        {
            return RosterSnapshot.Empty;
        }

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(await SharedFileReader.ReadAllBytesAsync(_path, cancellationToken));
        }
        catch (JsonException)
        {
            return RosterSnapshot.Empty;
        }

        if (parsed is not JsonObject root || root["accounts"] is not JsonArray accounts)
        {
            return RosterSnapshot.Empty;
        }

        Roster roster = new(accounts.Select(FromJson).OfType<RosterEntry>());
        RosterSyncMetadata metadata = SyncMetadataFromJson(root["sync"]);
        return new RosterSnapshot(roster, metadata);
    }
}
