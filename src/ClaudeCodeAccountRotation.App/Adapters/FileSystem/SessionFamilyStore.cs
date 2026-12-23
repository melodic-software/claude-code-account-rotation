using System.Globalization;
using System.Text.Json;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

/// <summary>
/// Observed state of one on-disk session family slot for an account.
/// </summary>
internal sealed record SessionFamilySlotDetail(
    SessionFamilyId Id,
    string SlotPath,
    bool HasCredentials,
    SlotSnapshot? Snapshot,
    SlotState EffectiveState,
    SideName? HeldBy,
    bool Returning = false,
    MachineId? HeldByMachine = null)
{
    public SessionFamilySlot ToCoreSlot() => new(Id, EffectiveState, HeldBy, Returning, HeldByMachine);
}

/// <summary>
/// Backward-compatible on-disk layout for <c>1..N</c> independent single-holder
/// OAuth session families per account:
/// <list type="bullet">
/// <item><c>default</c>: <c>profiles/&lt;folder&gt;/.credentials.json</c> + <c>holder.json</c></item>
/// <item>secondary (<c>s2</c>, <c>s3</c>, ...): <c>profiles/&lt;folder&gt;/sessions/&lt;familyId&gt;/.credentials.json</c> + <c>holder.json</c></item>
/// </list>
/// Every move is an atomic same-volume rename; credentials are never copied.
/// </summary>
internal sealed class SessionFamilyStore
{
    public const string SessionsDirectoryName = "sessions";
    public const string LoginStagingDirectoryName = ".login-staging";
    public const char SlotKeySeparator = '~';

    private readonly string _profilesRoot;

    public SessionFamilyStore(string profilesRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profilesRoot);
        _profilesRoot = Path.GetFullPath(profilesRoot);
    }

    public string ProfilesRoot => _profilesRoot;

    /// <summary>Slot directory for <paramref name="email"/> and <paramref name="familyId"/>.</summary>
    public string SlotPathFor(AccountEmail email, SessionFamilyId familyId) =>
        SlotPathFor(Path.Combine(_profilesRoot, ProfileFolderName.FromEmail(email)), familyId);

    /// <summary>Slot directory inside <paramref name="accountFolder"/> for <paramref name="familyId"/>.</summary>
    public static string SlotPathFor(string accountFolder, SessionFamilyId familyId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountFolder);
        string root = Path.GetFullPath(accountFolder);
        return familyId.IsDefault
            ? root
            : Path.Combine(root, SessionsDirectoryName, familyId.Value);
    }

    /// <summary>
    /// Maps a slot path (either <c>profiles/&lt;folder&gt;</c> or
    /// <c>profiles/&lt;folder&gt;/sessions/&lt;familyId&gt;</c>) back to its
    /// owning account root folder (<c>profiles/&lt;folder&gt;</c>).
    /// </summary>
    public string AccountFolderFor(string slotPath) => AccountFolderFor(_profilesRoot, slotPath);

    /// <inheritdoc cref="AccountFolderFor(string)"/>
    public static string AccountFolderFor(string profilesRoot, string slotPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profilesRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(slotPath);
        string fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profilesRoot));
        string fullSlot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(slotPath));
        string relative = Path.GetRelativePath(fullRoot, fullSlot);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) || relative == ".")
        {
            return fullSlot;
        }

        string[] segments = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 1 ? Path.Combine(fullRoot, segments[0]) : fullSlot;
    }

    /// <summary>Derives the <see cref="SessionFamilyId"/> from a validated slot path.</summary>
    public SessionFamilyId FamilyIdFor(string slotPath) => FamilyIdFor(_profilesRoot, slotPath);

    /// <inheritdoc cref="FamilyIdFor(string)"/>
    public static SessionFamilyId FamilyIdFor(string profilesRoot, string slotPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profilesRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(slotPath);
        string fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profilesRoot));
        string fullSlot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(slotPath));
        string relative = Path.GetRelativePath(fullRoot, fullSlot);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) || relative == ".")
        {
            return SessionFamilyId.Default;
        }

        string[] segments = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 3
            && string.Equals(segments[1], SessionsDirectoryName, StringComparison.Ordinal)
            && SessionFamilyId.Parse(segments[2]) is { IsSuccess: true } parsed)
        {
            return parsed.Value;
        }

        return SessionFamilyId.Default;
    }

    /// <summary>
    /// Unique, collision-free mailbox key for a slot under <paramref name="profilesRoot"/>:
    /// <c>&lt;accountFolder&gt;</c> for <c>default</c>, and
    /// <c>&lt;accountFolder&gt;~&lt;familyId&gt;</c> for secondary families.
    /// </summary>
    public static string SlotKey(string profilesRoot, string slotPath)
    {
        string accountFolderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(AccountFolderFor(profilesRoot, slotPath)));
        SessionFamilyId family = FamilyIdFor(profilesRoot, slotPath);
        return family.IsDefault ? accountFolderName : accountFolderName + SlotKeySeparator + family.Value;
    }

    /// <summary>
    /// Parses a mailbox file name back into its target slot path, account email,
    /// and direction (claim vs returning export).
    /// </summary>
    public static bool TryResolveMailboxSlot(
        string profilesRoot,
        string mailboxFileName,
        out string slotPath,
        out AccountEmail email,
        out bool isExport)
    {
        slotPath = string.Empty;
        email = default;
        isExport = mailboxFileName.EndsWith(FileSystemCredentialPairStore.IncomingSuffix, StringComparison.Ordinal);
        string claimName = isExport
            ? mailboxFileName[..^FileSystemCredentialPairStore.IncomingSuffix.Length]
            : mailboxFileName;
        if (!claimName.EndsWith(FileSystemCredentialPairStore.FileName, StringComparison.Ordinal))
        {
            return false;
        }

        string key = claimName[..^FileSystemCredentialPairStore.FileName.Length];
        if (key.Length == 0)
        {
            return false;
        }

        int separator = key.IndexOf(SlotKeySeparator, StringComparison.Ordinal);
        if (separator < 0)
        {
            Result<AccountEmail, string> parsedEmail = AccountEmail.Parse(key);
            if (parsedEmail.IsFailure)
            {
                return false;
            }

            email = parsedEmail.Value;
            slotPath = Path.Combine(Path.GetFullPath(profilesRoot), key);
            return true;
        }

        string folderName = key[..separator];
        string familyText = key[(separator + 1)..];
        Result<AccountEmail, string> account = AccountEmail.Parse(folderName);
        Result<SessionFamilyId, string> family = SessionFamilyId.Parse(familyText);
        if (account.IsFailure || family.IsFailure || family.Value.IsDefault)
        {
            return false;
        }

        email = account.Value;
        slotPath = Path.Combine(Path.GetFullPath(profilesRoot), folderName, SessionsDirectoryName, family.Value.Value);
        return true;
    }

    /// <summary>
    /// Lists all session family identifiers on disk for <paramref name="accountFolder"/>,
    /// always starting with <see cref="SessionFamilyId.Default"/> followed by any
    /// discovered non-link secondary directories under <c>sessions/</c>.
    /// </summary>
    public static IReadOnlyList<SessionFamilyId> ListFamilyIds(string accountFolder)
    {
        List<SessionFamilyId> families = [SessionFamilyId.Default];
        string sessionsRoot = Path.Combine(Path.GetFullPath(accountFolder), SessionsDirectoryName);
        if (!Directory.Exists(sessionsRoot) || DirectoryLinks.ItselfALink(sessionsRoot))
        {
            return families;
        }

        List<SessionFamilyId> secondary = [];
        foreach (string directory in Directory.EnumerateDirectories(sessionsRoot))
        {
            if (DirectoryLinks.ItselfALink(directory))
            {
                continue;
            }

            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
            if (SessionFamilyId.Parse(name) is { IsSuccess: true } parsed && !parsed.Value.IsDefault)
            {
                secondary.Add(parsed.Value);
            }
        }

        secondary.Sort(static (left, right) => string.CompareOrdinal(left.Value, right.Value));
        families.AddRange(secondary);
        return families;
    }

    /// <summary>All slot paths (default + secondary) for <paramref name="accountFolder"/>.</summary>
    public static IReadOnlyList<string> AllSlotPaths(string accountFolder) =>
        [.. ListFamilyIds(accountFolder).Select(id => SlotPathFor(accountFolder, id))];

    /// <summary>Reads every family slot for an account using <see cref="SharedStoreSlots"/> when enabled.</summary>
    public static async Task<IReadOnlyList<SessionFamilySlotDetail>> ReadSlotsAsync(
        AccountEmail email,
        string accountFolder,
        WindowsHold live,
        SharedStoreSlots slots,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(slots);
        List<SessionFamilySlotDetail> results = [];
        foreach (SessionFamilyId familyId in ListFamilyIds(accountFolder))
        {
            string slotPath = SlotPathFor(accountFolder, familyId);
            bool hasCredentials = File.Exists(Path.Combine(slotPath, FileSystemCredentialPairStore.FileName));
            SlotSnapshot? snapshot = await slots.ReadAsync(email, slotPath, hasCredentials, live, cancellationToken, familyId);
            (SlotState state, SideName? heldBy, bool returning) = ResolveEffectiveState(email, familyId, hasCredentials, live, snapshot);
            MachineId? heldByMachine = snapshot?.Record is HolderRecord record
                && state is SlotState.HeldElsewhere or SlotState.InTransit
                && !SlotStateRule.IsLocalMachine(record, slots.LocalMachine)
                ? record.Machine
                : null;
            results.Add(new SessionFamilySlotDetail(familyId, slotPath, hasCredentials, snapshot, state, heldBy, returning, heldByMachine));
        }

        return results;
    }

    /// <summary>
    /// Finds the slot path of <paramref name="accountFolder"/> currently held by
    /// <paramref name="side"/> (matching <paramref name="fingerprint"/> first,
    /// then any empty slot whose <c>holder.json</c> names <paramref name="side"/>).
    /// </summary>
    public static async Task<string?> FindHeldSlotForSideAsync(
        string accountFolder,
        SideName side,
        RefreshTokenFingerprint? fingerprint,
        CancellationToken cancellationToken,
        MachineId? localMachine = null)
    {
        string? sideOnlyMatch = null;
        foreach (SessionFamilyId familyId in ListFamilyIds(accountFolder))
        {
            string slotPath = SlotPathFor(accountFolder, familyId);
            if (File.Exists(Path.Combine(slotPath, FileSystemCredentialPairStore.FileName)))
            {
                continue;
            }

            HolderRecord? record = await HolderRecordFile.ReadAsync(slotPath, cancellationToken);
            if (!SlotStateRule.IsHeldBy(record, side, localMachine))
            {
                continue;
            }

            if (fingerprint is RefreshTokenFingerprint expected && record.Fingerprint == expected)
            {
                return slotPath;
            }

            sideOnlyMatch ??= slotPath;
        }

        return sideOnlyMatch;
    }

    /// <summary>
    /// Finds the slot path currently held by <paramref name="side"/>, or else
    /// any slot carrying a <c>superseded.json</c> record for <paramref name="side"/>
    /// (matching <paramref name="fingerprint"/> first).
    /// </summary>
    public static async Task<string?> FindHeldOrSupersededSlotForSideAsync(
        string accountFolder,
        SideName side,
        RefreshTokenFingerprint? fingerprint,
        CancellationToken cancellationToken,
        MachineId? localMachine = null)
    {
        if (await FindHeldSlotForSideAsync(accountFolder, side, fingerprint, cancellationToken, localMachine) is string held)
        {
            return held;
        }

        string? sideOnlyMatch = null;
        foreach (SessionFamilyId familyId in ListFamilyIds(accountFolder))
        {
            string slotPath = SlotPathFor(accountFolder, familyId);
            HolderRecord? superseded = await SupersededFamilyFile.ReadAsync(slotPath, cancellationToken);
            if (!SlotStateRule.IsHeldBy(superseded, side, localMachine))
            {
                continue;
            }

            if (fingerprint is RefreshTokenFingerprint expected && superseded.Fingerprint == expected)
            {
                return slotPath;
            }

            sideOnlyMatch ??= slotPath;
        }

        return sideOnlyMatch;
    }

    /// <summary>
    /// Whether any transit mailbox file (claim or returning export) exists on
    /// disk for <paramref name="slotPath"/>, checked unconditionally regardless
    /// of whether shared-store coordination is enabled.
    /// </summary>
    public bool HasTransitFile(string slotPath) => MailboxHolds(_profilesRoot, slotPath, "*");

    internal static bool MailboxHolds(string profilesRoot, string slotPath, string suffix)
    {
        string transitRoot = Path.Combine(profilesRoot, FileSystemCredentialPairStore.TransitDirectoryName);
        if (!Directory.Exists(transitRoot))
        {
            return false;
        }

        string claimed = FileSystemCredentialPairStore.ClaimedFileName(SlotKey(profilesRoot, slotPath));
        return Directory.EnumerateFiles(transitRoot, claimed + suffix, SearchOption.AllDirectories).Any();
    }

    /// <summary>
    /// Collects every refresh-token fingerprint known for <paramref name="email"/>
    /// (plus the current live pair if present) across all session family slots,
    /// holder records, <c>superseded.json</c> files, and transit mailboxes.
    /// </summary>
    public async Task<HashSet<RefreshTokenFingerprint>> CollectKnownFingerprintsAsync(
        AccountEmail email,
        CredentialPair? livePair,
        ICredentialPairStore? pairs,
        CancellationToken cancellationToken)
    {
        HashSet<RefreshTokenFingerprint> known = [];
        if (livePair is not null)
        {
            known.Add(livePair.Fingerprint);
        }

        string accountFolder = SlotPathFor(email, SessionFamilyId.Default);
        if (Directory.Exists(accountFolder))
        {
            foreach (string slotPath in AllSlotPaths(accountFolder))
            {
                if (await HolderRecordFile.ReadAsync(slotPath, cancellationToken) is HolderRecord holder)
                {
                    known.Add(holder.Fingerprint);
                }

                if (await SupersededFamilyFile.ReadAsync(slotPath, cancellationToken) is HolderRecord superseded)
                {
                    known.Add(superseded.Fingerprint);
                }

                CredentialPair? parked = await TryReadSlotPairAsync(slotPath, pairs, cancellationToken);
                if (parked is not null)
                {
                    known.Add(parked.Fingerprint);
                }
            }
        }

        await CollectTransitFingerprintsAsync(email, known, cancellationToken);
        return known;
    }

    /// <summary>
    /// Sweeps orphaned folders left under <c>profiles/.login-staging/</c> by a
    /// crashed secondary login: any folder holding <c>.credentials.json</c> has
    /// its credential pair atomically moved into <paramref name="quarantineRoot"/>
    /// before the staging directory is removed; credential-free folders are
    /// removed directly.
    /// </summary>
    public async Task<(int Swept, int Quarantined)> ReconcileOrphanedStagingAsync(
        string quarantineRoot,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(quarantineRoot);
        string stagingRoot = Path.Combine(_profilesRoot, LoginStagingDirectoryName);
        if (!Directory.Exists(stagingRoot) || DirectoryLinks.ItselfALink(stagingRoot))
        {
            return (0, 0);
        }

        int swept = 0;
        int quarantined = 0;
        string stamp = now.UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
        foreach (string entry in Directory.EnumerateDirectories(stagingRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DirectoryLinks.ItselfALink(entry))
            {
                continue;
            }

            string credentialsPath = Path.Combine(entry, FileSystemCredentialPairStore.FileName);
            if (File.Exists(credentialsPath))
            {
                string entryName = Path.GetFileName(Path.TrimEndingDirectorySeparator(entry));
                string destinationDirectory = Path.Combine(Path.GetFullPath(quarantineRoot), "login-staging-" + stamp + "-" + entryName);
                Directory.CreateDirectory(destinationDirectory);
                string destinationPath = Path.Combine(destinationDirectory, FileSystemCredentialPairStore.FileName);
                Result<string, string> moved = await MoveCredentialFileAsync(credentialsPath, destinationPath, entryName, cancellationToken);
                if (moved.IsFailure)
                {
                    continue;
                }

                quarantined++;
            }

            Directory.Delete(entry, recursive: true);
            swept++;
        }

        return (swept, quarantined);
    }

    /// <summary>
    /// Creates an isolated staging directory on the same volume as the profiles
    /// root for minting an additional independent session family.
    /// </summary>
    public string CreateLoginStagingFolder(AccountEmail email, SessionFamilyId familyId, LoginSessionId sessionId)
    {
        string stagingRoot = Path.Combine(_profilesRoot, LoginStagingDirectoryName);
        string folderName = ProfileFolderName.FromEmail(email) + "-" + familyId.Value + "-" + sessionId.Value;
        string path = Path.Combine(stagingRoot, folderName);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>
    /// Atomically moves a freshly minted credential pair from its isolated
    /// staging folder into <c>sessions/&lt;familyId&gt;/.credentials.json</c> via
    /// same-volume rename, never copying credentials.
    /// </summary>
    public async Task<Result<string, string>> MoveStagedCredentialToFamilyAsync(
        string stagingFolder,
        string accountFolder,
        SessionFamilyId familyId,
        CancellationToken cancellationToken)
    {
        if (familyId.IsDefault)
        {
            return Result<string, string>.Failure("Cannot stage into the default session family.");
        }

        string destinationFolder = SlotPathFor(accountFolder, familyId);
        Result<string, string> validated = DirectoryLinks.ProfileOrSessionSlot(_profilesRoot, destinationFolder);
        if (validated.IsFailure)
        {
            return Result<string, string>.Failure(validated.Error);
        }

        string sourcePath = Path.Combine(Path.GetFullPath(stagingFolder), FileSystemCredentialPairStore.FileName);
        string destinationPath = Path.Combine(validated.Value, FileSystemCredentialPairStore.FileName);
        if (!File.Exists(sourcePath))
        {
            return Result<string, string>.Failure("No staged credential pair to promote.");
        }

        if (File.Exists(destinationPath))
        {
            return Result<string, string>.Failure("Session family " + familyId.Value + " already holds a credential pair.");
        }

        if (File.Exists(HolderRecordFile.PathIn(validated.Value)))
        {
            return Result<string, string>.Failure("Session family " + familyId.Value + " is currently held by a target.");
        }

        if (HasTransitFile(validated.Value))
        {
            return Result<string, string>.Failure("Session family " + familyId.Value + " has a credential hand-off in transit.");
        }

        Directory.CreateDirectory(validated.Value);
        return await MoveCredentialFileAsync(sourcePath, destinationPath, "session " + familyId.Value, cancellationToken);
    }

    /// <summary>Deletes an idle secondary session family directory under this store.</summary>
    public Result<Unit, string> DeleteIdleFamily(string accountFolder, SessionFamilyId familyId)
    {
        if (familyId.IsDefault)
        {
            return Result<Unit, string>.Failure("The primary session family cannot be removed here.");
        }

        string slotPath = SlotPathFor(accountFolder, familyId);
        Result<string, string> validated = DirectoryLinks.ProfileOrSessionSlot(_profilesRoot, slotPath);
        if (validated.IsFailure)
        {
            return Result<Unit, string>.Failure(validated.Error);
        }

        if (!Directory.Exists(validated.Value))
        {
            return Result<Unit, string>.Failure("No session family " + familyId.Value + " exists.");
        }

        if (File.Exists(HolderRecordFile.PathIn(validated.Value)))
        {
            return Result<Unit, string>.Failure("Session family " + familyId.Value + " is currently held by a target.");
        }

        if (HasTransitFile(validated.Value))
        {
            return Result<Unit, string>.Failure("Session family " + familyId.Value + " has a credential hand-off in transit.");
        }

        Directory.Delete(validated.Value, recursive: true);
        return Result<Unit, string>.Success(Unit.Value);
    }

    /// <summary>User-facing target label matching the UI segment buttons (<c>Win</c>, <c>Mac</c>, <c>Linux</c>, <c>WSL</c>).</summary>
    public static string HolderDisplayLabel(SideName side)
    {
        string raw = side.Value;
        if (string.Equals(raw, SideName.Windows.Value, StringComparison.OrdinalIgnoreCase))
        {
            return "Win";
        }

        if (string.Equals(raw, SideName.Wsl.Value, StringComparison.OrdinalIgnoreCase))
        {
            return "WSL";
        }

        if (string.Equals(raw, "macos", StringComparison.OrdinalIgnoreCase))
        {
            return "Mac";
        }

        if (string.Equals(raw, "linux", StringComparison.OrdinalIgnoreCase))
        {
            return "Linux";
        }

        if (string.Equals(raw, "local", StringComparison.OrdinalIgnoreCase))
        {
            return "Local";
        }

        return raw.Length <= 3
            ? raw.ToUpperInvariant()
            : char.ToUpperInvariant(raw[0]) + raw[1..];
    }

    private static (SlotState State, SideName? HeldBy, bool Returning) ResolveEffectiveState(
        AccountEmail email,
        SessionFamilyId familyId,
        bool hasCredentials,
        WindowsHold live,
        SlotSnapshot? snapshot)
    {
        if (snapshot is not null)
        {
            SideName? heldBy = snapshot.State switch
            {
                SlotState.HeldHere => SideName.Windows,
                SlotState.HeldElsewhere => snapshot.Record?.Side,
                SlotState.InTransit => snapshot.Record?.Side,
                _ => null,
            };
            return (snapshot.State, heldBy, snapshot.Returning);
        }

        if (live.Account == email && live.EffectiveSessionFamily == familyId)
        {
            return (SlotState.HeldHere, SideName.Windows, false);
        }

        return hasCredentials
            ? (SlotState.Parked, null, false)
            : (SlotState.NeverLoggedIn, null, false);
    }

    private async Task CollectTransitFingerprintsAsync(
        AccountEmail email,
        HashSet<RefreshTokenFingerprint> known,
        CancellationToken cancellationToken)
    {
        string transitRoot = Path.Combine(_profilesRoot, FileSystemCredentialPairStore.TransitDirectoryName);
        if (!Directory.Exists(transitRoot))
        {
            return;
        }

        foreach (string file in Directory.EnumerateFiles(transitRoot, "*", SearchOption.AllDirectories))
        {
            if (DirectoryLinks.ItselfALink(file))
            {
                continue;
            }

            string fileName = Path.GetFileName(file);
            if (!TryResolveMailboxSlot(_profilesRoot, fileName, out _, out AccountEmail mailboxEmail, out _)
                || mailboxEmail != email)
            {
                continue;
            }

            if (await TryReadPairFileAsync(file, cancellationToken) is CredentialPair transitPair)
            {
                known.Add(transitPair.Fingerprint);
            }
        }
    }

    private static async Task<CredentialPair?> TryReadSlotPairAsync(
        string slotPath,
        ICredentialPairStore? pairs,
        CancellationToken cancellationToken)
    {
        if (pairs is not null)
        {
            try
            {
                return await pairs.ReadParkedAsync(slotPath, cancellationToken);
            }
            catch (Exception exception) when (exception is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        return await TryReadPairFileAsync(Path.Combine(slotPath, FileSystemCredentialPairStore.FileName), cancellationToken);
    }

    private static async Task<CredentialPair?> TryReadPairFileAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            byte[] bytes = await SharedFileReader.ReadAllBytesAsync(path, cancellationToken);
            return System.Text.Json.Nodes.JsonNode.Parse(bytes) is System.Text.Json.Nodes.JsonObject raw
                && CredentialPair.FromJson(raw) is { IsSuccess: true } parsed
                ? parsed.Value
                : null;
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task<Result<string, string>> MoveCredentialFileAsync(
        string sourcePath,
        string destinationPath,
        string destinationLabel,
        CancellationToken cancellationToken)
    {
        if (!SameVolume.OnOneVolume(sourcePath, destinationPath, SameVolume.DeviceId))
        {
            return Result<string, string>.Failure("Staged credential pair and " + destinationLabel + " are on different volumes; refusing to copy.");
        }

        if (OperatingSystem.IsWindows())
        {
            await AtomicBytesFile.MoveIntoPlaceWithRetryAsync(sourcePath, destinationPath, cancellationToken);
            return Result<string, string>.Success(destinationPath);
        }

        int renamed = SameVolume.MoveByRename(sourcePath, destinationPath, rename: null);
        return renamed == 0
            ? Result<string, string>.Success(destinationPath)
            : Result<string, string>.Failure(
                "Could not move staged credential pair into " + destinationLabel + " (errno " + renamed.ToString(CultureInfo.InvariantCulture) + ").");
    }
}
