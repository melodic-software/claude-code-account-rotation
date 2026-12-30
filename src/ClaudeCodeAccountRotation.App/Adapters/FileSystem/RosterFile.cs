using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal sealed partial class RosterFile : IDisposable
{
    public const string FileName = "roster.json";

    private const string CiTokenDateFormat = "yyyy-MM-dd";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _observersLock = new();
    private readonly List<Action<Roster, Roster, bool>> _changeObservers = [];
    private readonly string _path;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly MachineId _localMachine;
    private readonly IPeerSyncNotifier? _syncTrigger;
    private IAppEventPublisher? _eventBus;

    public RosterFile(
        string appDataDirectory,
        TimeProvider? clock = null,
        ILogger<RosterFile>? logger = null,
        MachineId? localMachine = null,
        IPeerSyncNotifier? syncTrigger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        _path = Path.Combine(Path.GetFullPath(appDataDirectory), FileName);
        _clock = clock ?? TimeProvider.System;
        _logger = logger ?? NullLogger<RosterFile>.Instance;
        _localMachine = localMachine ?? MachineId.Local;
        _syncTrigger = syncTrigger;
        History = new LaneHistoryFile(appDataDirectory, _logger);
    }

    public LaneHistoryFile History { get; }

    public void AttachEventBus(IAppEventPublisher eventBus)
    {
        ArgumentNullException.ThrowIfNull(eventBus);
        Volatile.Write(ref _eventBus, eventBus);
    }

    public void RegisterChangeObserver(Action<Roster, Roster, bool> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        lock (_observersLock)
        {
            _changeObservers.Add(observer);
        }
    }

    public IDisposable SubscribeChanges(Action<Roster, Roster, bool> observer)
    {
        RegisterChangeObserver(observer);
        return new ChangeObserverHandle(this, observer);
    }

    public async Task<Roster> ReadAsync(CancellationToken cancellationToken) =>
        (await ReadWithProblemAsync(cancellationToken)).Snapshot.Roster;

    public async Task<Roster> ReadCompleteAsync(CancellationToken cancellationToken) =>
        Complete(await ReadWithProblemAsync(cancellationToken)).Roster;

    public async Task<RosterSnapshot> ReadSnapshotAsync(CancellationToken cancellationToken) =>
        (await ReadWithProblemAsync(cancellationToken)).Snapshot;

    public async Task<(RosterSnapshot Snapshot, string? Problem)> ReadWithProblemAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await ReadUnguardedAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<Roster> UpdateAsync(Func<Roster, Roster> change, CancellationToken cancellationToken, string via = LaneVia.Edit)
    {
        ArgumentNullException.ThrowIfNull(change);
        Roster? changedBefore = null;
        Roster? changedAfter = null;
        bool rolesChanged = false;
        Roster result;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            RosterSnapshot beforeSnapshot = Complete(await ReadUnguardedAsync(cancellationToken));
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
            IReadOnlyList<LaneHistoryEntry> diff = LaneHistoryFile.Diff(before, updated, now, via);
            try
            {
                await History.AppendAsync(diff, CancellationToken.None);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                LogHistoryAppendFailed(LaneHistoryFile.FileName, exception.GetType().Name);
            }

            _syncTrigger?.NotifyLocalMutation();
            changedBefore = before;
            changedAfter = updated;
            rolesChanged = diff.Count > 0 || RolesDiffer(before, updated);
            result = updated;
        }
        finally
        {
            _gate.Release();
        }

        if (changedBefore is not null && changedAfter is not null)
        {
            NotifyChanged(changedBefore, changedAfter, rolesChanged, source: "local", via);
        }

        return result;
    }

    public async Task<RosterMergeResult> MergeFromPeerAsync(RosterSnapshot remote, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(remote);
        Roster? changedBefore = null;
        Roster? changedAfter = null;
        bool rolesChanged = false;
        RosterMergeResult result;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            RosterSnapshot local = Complete(await ReadUnguardedAsync(cancellationToken));
            result = RosterCrDT.Merge(local, remote, _clock.GetUtcNow());
            if (!result.Changed)
            {
                return result;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            await AtomicJsonFile.WriteAsync(
                _path,
                ToJson(result.Merged.Roster, result.Merged.Metadata),
                cancellationToken);
            if (!local.Roster.Entries.SequenceEqual(result.Merged.Roster.Entries))
            {
                changedBefore = local.Roster;
                changedAfter = result.Merged.Roster;
                rolesChanged = RolesDiffer(local.Roster, result.Merged.Roster);
            }
        }
        finally
        {
            _gate.Release();
        }

        if (changedBefore is not null && changedAfter is not null)
        {
            NotifyChanged(changedBefore, changedAfter, rolesChanged, source: "peer_merge", via: null);
        }

        return result;
    }

    public void Dispose()
    {
        _gate.Dispose();
        History.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not append to {File}: {ExceptionType}")]
    private partial void LogHistoryAppendFailed(string file, string exceptionType);

    [LoggerMessage(Level = LogLevel.Error, Message = "Roster file {File} could not be parsed in full: {Reason}")]
    private partial void LogRosterUnreadable(string file, string reason);

    internal static JsonObject SerializeFleetSnapshot(RosterSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        JsonArray accounts = [];
        foreach (RosterEntry entry in snapshot.Roster.Entries)
        {
            JsonObject account = new()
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
            };
            if (entry.SubscriptionStatus != SubscriptionStatus.Active)
            {
                account["subscriptionStatus"] = SubscriptionStatuses.ToWire(entry.SubscriptionStatus);
            }

            accounts.Add(account);
        }

        return Envelope(accounts, snapshot.Metadata);
    }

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
            JsonObject account = new()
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
            };
            if (entry.AcknowledgeSharedBrowserProfile)
            {
                account["acknowledgeSharedBrowserProfile"] = true;
            }

            if (entry.SubscriptionStatus != SubscriptionStatus.Active)
            {
                account["subscriptionStatus"] = SubscriptionStatuses.ToWire(entry.SubscriptionStatus);
            }

            accounts.Add(account);
        }

        return Envelope(accounts, metadata);
    }

    private static JsonObject Envelope(JsonArray accounts, RosterSyncMetadata metadata)
    {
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
            AddStampIfNonZero(entryObj, "subscriptionStatus", meta.SubscriptionStatus);
            AddStampIfNonZero(entryObj, "notes", meta.Notes);
            AddStampIfNonZero(entryObj, "ciTokenGeneratedOn", meta.CiTokenGeneratedOn);
            AddStampIfNonZero(entryObj, "costSettingsConfirmedOn", meta.CostSettingsConfirmedOn);
            AddStampIfNonZero(entryObj, "apiCreditResetDay", meta.ApiCreditResetDay);
            AddStampIfNonZero(entryObj, "apiCreditExhaustedAt", meta.ApiCreditExhaustedAt);

            if (!meta.CiRoleHalves.IsEmpty)
            {
                JsonArray halves = [];
                foreach ((CiRoleHalfKey key, CiRoleHalfStamp halfStamp) in Ordered(meta.CiRoleHalves))
                {
                    JsonObject half = HalfToJson(key, halfStamp.Stamp);
                    half["deleted"] = halfStamp.IsDeleted;
                    halves.Add(half);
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
                foreach ((CiRoleHalfKey key, FieldStamp halfStamp) in Ordered(tombstone.DeletedCiRoleHalves))
                {
                    deletedHalves.Add(HalfToJson(key, halfStamp));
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

    private static IOrderedEnumerable<KeyValuePair<CiRoleHalfKey, T>> Ordered<T>(ImmutableDictionary<CiRoleHalfKey, T> halves) =>
        halves
            .OrderBy(static kv => kv.Key.Role.Owner, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static kv => kv.Key.Role.Scope)
            .ThenBy(static kv => kv.Key.Role.Prefix, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static kv => kv.Key.Role.TokenSecretOverride ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static kv => kv.Key.Half);

    private static JsonObject HalfToJson(CiRoleHalfKey key, FieldStamp stamp) => new()
    {
        ["role"] = CiRoleJson.Write(key.Role),
        ["half"] = key.Half == CiRoleHalf.Token ? LaneHistoryEntry.TokenHalf : LaneHistoryEntry.KeyHalf,
        ["at"] = stamp.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
        ["by"] = stamp.UpdatedBy.Value,
    };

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

        return new RosterSyncMetadata(EntriesFromJson(syncObj["entries"]), TombstonesFromJson(syncObj["tombstones"]));
    }

    private static ImmutableDictionary<AccountEmail, RosterEntrySyncMetadata> EntriesFromJson(JsonNode? node)
    {
        ImmutableDictionary<AccountEmail, RosterEntrySyncMetadata>.Builder entries =
            ImmutableDictionary.CreateBuilder<AccountEmail, RosterEntrySyncMetadata>();
        foreach ((string emailText, JsonNode? value) in node as JsonObject ?? [])
        {
            if (AccountEmail.Parse(emailText) is { IsSuccess: true } email && value is JsonObject entryObj)
            {
                entries[email.Value] = EntryMetadataFromJson(entryObj);
            }
        }

        return entries.ToImmutable();
    }

    private static ImmutableDictionary<AccountEmail, AccountTombstone> TombstonesFromJson(JsonNode? node)
    {
        ImmutableDictionary<AccountEmail, AccountTombstone>.Builder tombstones =
            ImmutableDictionary.CreateBuilder<AccountEmail, AccountTombstone>();
        foreach ((string emailText, JsonNode? value) in node as JsonObject ?? [])
        {
            if (AccountEmail.Parse(emailText) is { IsSuccess: true } email
                && StampFromJson(value) is FieldStamp deleted
                && !deleted.IsZero)
            {
                JsonNode? deletedHalves = (value as JsonObject)?["deletedCiRoleHalves"];
                tombstones[email.Value] = new AccountTombstone(email.Value, deleted, DeletedHalvesFromJson(deletedHalves));
            }
        }

        return tombstones.ToImmutable();
    }

    private static ImmutableDictionary<CiRoleHalfKey, FieldStamp> DeletedHalvesFromJson(JsonNode? node)
    {
        ImmutableDictionary<CiRoleHalfKey, FieldStamp>.Builder deletedHalves =
            ImmutableDictionary.CreateBuilder<CiRoleHalfKey, FieldStamp>();
        foreach (JsonNode? item in node as JsonArray ?? [])
        {
            if (TryParseRoleHalfStamp(item, out CiRoleHalfKey? key, out FieldStamp halfStamp))
            {
                deletedHalves[key!] = halfStamp;
            }
        }

        return deletedHalves.ToImmutable();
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
            SubscriptionStatus = StampFromJson(obj["subscriptionStatus"]) ?? FieldStamp.Zero,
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

        Result<CiRole, string> parsedRole = CiRoleJson.Read(roleObj);
        if (parsedRole.IsFailure)
        {
            return false;
        }

        CiRoleHalf? half = JsonText.NonBlank(halfObj, "half") switch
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

        string? atText = JsonText.NonBlank(obj, "at");
        string? byText = JsonText.NonBlank(obj, "by");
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
        JsonObject node = CiRoleJson.Write(assignment.Role);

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
        if (node is not JsonObject entry || JsonText.NonBlank(entry, "email") is not string address)
        {
            return null;
        }

        Result<AccountEmail, string> email = AccountEmail.Parse(address);
        if (email.IsFailure)
        {
            return null;
        }

        DateOnly? ciTokenGeneratedOn = ParseCiTokenDate(JsonText.NonBlank(entry, "ciTokenGeneratedOn"));
        return new RosterEntry(
            email.Value,
            JsonText.NonBlank(entry, "alias"),
            ParseBrowser(JsonText.NonBlank(entry, "browser")),
            JsonText.NonBlank(entry, "browserProfileDirectory"),
            entry["paused"] is JsonValue paused && paused.TryGetValue(out bool value) && value,
            JsonText.NonBlank(entry, "notes"),
            ciTokenGeneratedOn,
            entry["acknowledgeSharedBrowserProfile"] is JsonValue ack && ack.TryGetValue(out bool ackValue) && ackValue)
        {
            CiRoles = entry["ciRoles"] is JsonArray roles
                ? [.. roles.Select(RoleFromJson).OfType<CiRoleAssignment>().DistinctBy(static assignment => assignment.Role)]
                : [.. LegacyRole(entry["ciTokenSecret"], ciTokenGeneratedOn)],
            ConsoleApiKeySetOn = ParseCiTokenDate(JsonText.NonBlank(entry, "consoleApiKeySetOn")),
            AdminKeySetOn = ParseCiTokenDate(JsonText.NonBlank(entry, "adminKeySetOn")),
            CiTokenStoredOn = ParseCiTokenDate(JsonText.NonBlank(entry, "ciTokenStoredOn")),
            CostSettingsConfirmedOn = ParseCiTokenDate(JsonText.NonBlank(entry, "costSettingsConfirmedOn")),
            ApiCreditResetDay = ParseResetDay(entry["apiCreditResetDay"]),
            ApiCreditExhaustedAt = ParseInstant(JsonText.NonBlank(entry, "apiCreditExhaustedAt")),
            SubscriptionStatus = SubscriptionStatuses.ParseOrDefault(JsonText.NonBlank(entry, "subscriptionStatus")),
        };
    }

    private static int? ParseResetDay(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out int day) && ApiCreditPool.IsValidResetDay(day)
            ? day
            : null;

    private static IEnumerable<CiRoleAssignment> LegacyRole(JsonNode? node, DateOnly? tokenSetOn)
    {
        if (node is JsonObject secret && tokenSetOn is not null)
        {
            Result<CiTokenSecret, string> parsed = CiTokenSecret.Parse(JsonText.NonBlank(secret, "name"), JsonText.NonBlank(secret, "repository"), JsonText.NonBlank(secret, "organization"));
            if (parsed.IsSuccess)
            {
                yield return new CiRoleAssignment(CiRole.FromTokenSecret(parsed.Value), tokenSetOn);
            }
        }
    }

    private static CiRoleAssignment? RoleFromJson(JsonNode? node)
    {
        if (node is not JsonObject role)
        {
            return null;
        }

        Result<CiRole, string> parsed = CiRoleJson.Read(role);
        if (parsed.IsFailure)
        {
            return null;
        }

        DateOnly? tokenSetOn = ParseCiTokenDate(JsonText.NonBlank(role, "tokenSetOn"));
        DateOnly? keySetOn = parsed.Value.HasKeyHalf ? ParseCiTokenDate(JsonText.NonBlank(role, "keySetOn")) : null;
        if (tokenSetOn is null && keySetOn is null)
        {
            return null;
        }

        DateTimeOffset? tokenSetAt = tokenSetOn is null ? null : ParseInstant(JsonText.NonBlank(role, "tokenSetAt"));
        DateTimeOffset? keySetAt = keySetOn is null ? null : ParseInstant(JsonText.NonBlank(role, "keySetAt"));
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

    private static RosterSnapshot Complete((RosterSnapshot Snapshot, string? Problem) read) =>
        read.Problem is null ? read.Snapshot : throw new RosterUnreadableException(read.Problem);

    private async Task<(RosterSnapshot Snapshot, string? Problem)> ReadUnguardedAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
        {
            return (RosterSnapshot.Empty, null);
        }

        byte[] json = await SharedFileReader.ReadAllBytesAsync(_path, cancellationToken);
        if (!Utf8.IsValid(json))
        {
            return Unreadable(RosterSnapshot.Empty, "it is not valid UTF-8 text");
        }

        JsonNode? parsed;
        RosterSnapshot? read;
        try
        {
            parsed = ParseFile(json);
            read = DeserializeFleetSnapshot(parsed);
        }
        catch (JsonException exception)
        {
            return Unreadable(
                RosterSnapshot.Empty,
                exception.LineNumber is long line
                    ? "it is not valid JSON at line " + (line + 1).ToString(CultureInfo.InvariantCulture)
                    : "it names a field twice in one entry");
        }
        catch (InvalidOperationException)
        {
            return Unreadable(RosterSnapshot.Empty, "it holds an incomplete character escape");
        }

        if (read is not RosterSnapshot snapshot)
        {
            return Unreadable(RosterSnapshot.Empty, "it has no list of accounts");
        }

        List<RosterEntry?> accounts = [.. parsed!["accounts"]!.AsArray().Select(FromJson)];
        int invalid = accounts.FindIndex(static account => account is null);
        if (invalid >= 0)
        {
            return Unreadable(snapshot, "account " + (invalid + 1).ToString(CultureInfo.InvariantCulture) + " has no valid email address");
        }

        HashSet<AccountEmail> seen = [];
        int repeated = accounts.FindIndex(account => !seen.Add(account!.Email));
        return repeated < 0
            ? (snapshot, null)
            : Unreadable(snapshot, "account " + (repeated + 1).ToString(CultureInfo.InvariantCulture) + " has the same email address as an account before it");
    }

    private static JsonNode? ParseFile(ReadOnlySpan<byte> json) =>
        JsonNode.Parse(
            json.StartsWith(Encoding.UTF8.Preamble) ? json[Encoding.UTF8.Preamble.Length..] : json,
            documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });

    private (RosterSnapshot Snapshot, string? Problem) Unreadable(RosterSnapshot readable, string reason)
    {
        LogRosterUnreadable(FileName, reason);
        return (readable, FileName + " in the app data directory cannot be read in full: " + reason
            + ". Accounts can be missing here, and nothing is saved to the file as it is. Correct it, or move it away to start with an empty roster.");
    }

    private void NotifyChanged(Roster before, Roster after, bool rolesChanged, string source, string? via)
    {
        if (Volatile.Read(ref _eventBus) is IAppEventPublisher bus)
        {
            JsonObject payload = new()
            {
                ["rolesChanged"] = rolesChanged,
                ["source"] = source,
            };
            if (via is not null)
            {
                payload["via"] = via;
            }

            bus.PublishRosterChanged(payload);
        }

        Action<Roster, Roster, bool>[] observers;
        lock (_observersLock)
        {
            observers = _changeObservers.Count == 0 ? [] : [.. _changeObservers];
        }

        foreach (Action<Roster, Roster, bool> observer in observers)
        {
            try
            {
                observer(before, after, rolesChanged);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                LogChangeObserverFailed(exception.GetType().Name);
            }
        }
    }

    private void UnsubscribeChanges(Action<Roster, Roster, bool> observer)
    {
        lock (_observersLock)
        {
            _ = _changeObservers.Remove(observer);
        }
    }

    private static bool RolesDiffer(Roster before, Roster after)
    {
        HashSet<AccountEmail> emails =
        [
            .. before.Entries.Where(static e => e.BacksCiRole).Select(static e => e.Email),
            .. after.Entries.Where(static e => e.BacksCiRole).Select(static e => e.Email),
        ];

        foreach (AccountEmail email in emails)
        {
            ImmutableArray<CiRoleAssignment> left = before.Find(email)?.CiRoles ?? [];
            ImmutableArray<CiRoleAssignment> right = after.Find(email)?.CiRoles ?? [];
            if (!left.SequenceEqual(right))
            {
                return true;
            }
        }

        return false;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Roster change observer failed ({ExceptionType})")]
    private partial void LogChangeObserverFailed(string exceptionType);

    private sealed class ChangeObserverHandle(RosterFile owner, Action<Roster, Roster, bool> observer) : IDisposable
    {
        public void Dispose() => owner.UnsubscribeChanges(observer);
    }
}
