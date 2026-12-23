using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal sealed class FileSystemCredentialPairStore : ICredentialPairStore
{
    public const string FileName = ".credentials.json";

    public const string TransitDirectoryName = ".transit";

    public const string IncomingSuffix = ".incoming";

    private const string DaemonLockFileName = "daemon.lock";

    private readonly string _liveConfigDirectory;
    private readonly string _livePath;
    private readonly string _profilesRoot;
    private readonly TimeProvider _timeProvider;
    private readonly OAuthRefreshLock _refreshLock;
    private readonly Func<string, long?> _deviceId;
    private readonly Func<string, string, int>? _rename;
    private readonly CliLogoutMonitor? _cliLogout;

    public FileSystemCredentialPairStore(
        string liveConfigDirectory,
        string profilesRoot,
        TimeProvider timeProvider,
        Func<string, long?>? deviceId = null,
        Func<string, string, int>? rename = null,
        CliLogoutMonitor? cliLogout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(liveConfigDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(profilesRoot);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _liveConfigDirectory = Path.GetFullPath(liveConfigDirectory);
        _livePath = Path.Combine(_liveConfigDirectory, FileName);
        _profilesRoot = Path.GetFullPath(profilesRoot);
        _timeProvider = timeProvider;
        _refreshLock = new OAuthRefreshLock(_liveConfigDirectory, timeProvider);
        _deviceId = deviceId ?? SameVolume.DeviceId;
        _rename = rename;
        _cliLogout = cliLogout;
    }

    public async Task<CredentialPair?> ReadLiveAsync(CancellationToken cancellationToken)
    {
        try
        {
            CredentialPair? pair = await ReadPairAsync(_livePath, cancellationToken);
            if (pair is not null)
            {
                _cliLogout?.ObservePair();
            }

            return pair;
        }
        catch (InvalidDataException exception) when (CliLogoutMonitor.IsTokenAbsence(exception))
        {
            if (_cliLogout is not null)
            {
                await _cliLogout.ObserveTokenAbsenceAsync(cancellationToken);
            }

            throw;
        }
    }

    public Task<CredentialPair?> ReadParkedAsync(string folderPath, CancellationToken cancellationToken) =>
        ReadPairAsync(Path.Combine(ProfileFolder(folderPath), FileName), cancellationToken);

    public Task MoveLiveToParkedAsync(string folderPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string folder = ProfileFolder(folderPath);
        Directory.CreateDirectory(folder);
        Rename(_livePath, Path.Combine(folder, FileName));
        return Task.CompletedTask;
    }

    public Task MoveParkedToLiveAsync(string folderPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Rename(Path.Combine(ProfileFolder(folderPath), FileName), _livePath);
        File.SetLastWriteTimeUtc(_livePath, _timeProvider.GetUtcNow().UtcDateTime);
        return Task.CompletedTask;
    }

    public Task<string> ClaimToMailboxAsync(string folderPath, SideName side, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string folder = ProfileFolder(folderPath);
        string mailbox = MailboxFor(side);
        Directory.CreateDirectory(mailbox);
        string destination = Path.Combine(mailbox, ClaimedName(folder));
        Rename(Path.Combine(folder, FileName), destination);
        return Task.FromResult(destination);
    }

    public void EnsureMailbox(SideName side) => Directory.CreateDirectory(MailboxFor(side));

    public Task UnclaimFromMailboxAsync(string folderPath, SideName side, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string folder = ProfileFolder(folderPath);
        Directory.CreateDirectory(folder);
        Rename(ClaimedPathFor(folderPath, side), Path.Combine(folder, FileName));
        return Task.CompletedTask;
    }

    // Read again here, on the store's own volume: the other side's read over its 9P mount can come from the mount's cache:
    // https://docs.kernel.org/filesystems/9p.html
    public async Task<Result<RefreshTokenFingerprint, string>> ReadExportedFingerprintAsync(
        string folderPath,
        SideName side,
        CancellationToken cancellationToken)
    {
        string folder = ProfileFolder(folderPath);
        string export = ExportPathFor(folderPath, side);
        CredentialPair? exported;
        try
        {
            exported = await ReadPairAsync(export, cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException)
        {
            return Result<RefreshTokenFingerprint, string>.Failure("the exported pair for " + Path.GetFileName(folder) + " could not be read");
        }

        return exported is null
            ? Result<RefreshTokenFingerprint, string>.Failure("no exported pair for " + Path.GetFileName(folder))
            : Result<RefreshTokenFingerprint, string>.Success(exported.Fingerprint);
    }

    public async Task<Result<Unit, string>> PromoteFromMailboxAsync(
        string folderPath,
        SideName side,
        RefreshTokenFingerprint expected,
        CancellationToken cancellationToken)
    {
        string folder = ProfileFolder(folderPath);
        Result<RefreshTokenFingerprint, string> exported = await ReadExportedFingerprintAsync(folderPath, side, cancellationToken);
        if (exported.IsFailure)
        {
            return Result<Unit, string>.Failure(exported.Error);
        }

        if (exported.Value != expected)
        {
            return Result<Unit, string>.Failure("the exported pair for " + Path.GetFileName(folder) + " is not the one that was verified (fingerprint " + exported.Value.Sha256Hex[..12] + " vs expected " + expected.Sha256Hex[..12] + ")");
        }

        Directory.CreateDirectory(folder);
        try
        {
            Rename(ExportPathFor(folderPath, side), Path.Combine(folder, FileName));
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException)
        {
            return Result<Unit, string>.Failure("the exported pair for " + Path.GetFileName(folder) + " could not be moved into its slot: " + exception.Message);
        }

        return Result<Unit, string>.Success(Unit.Value);
    }

    public Task<Result<string, string>> MoveExportToQuarantineAsync(
        string folderPath,
        SideName side,
        string destinationDirectory,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        string folder = ProfileFolder(folderPath);
        string destination = Path.Combine(Path.GetFullPath(destinationDirectory), FileName);
        try
        {
            Directory.CreateDirectory(Path.GetFullPath(destinationDirectory));
            Rename(ExportPathFor(folderPath, side), destination);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException)
        {
            return Task.FromResult(Result<string, string>.Failure(
                "the exported pair for " + Path.GetFileName(folder) + " could not be quarantined: " + exception.Message));
        }

        return Task.FromResult(Result<string, string>.Success(destination));
    }

    public Task MoveParkedToQuarantineAsync(string folderPath, string destinationDirectory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        string destination = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(destination);
        Rename(Path.Combine(ProfileFolder(folderPath), FileName), Path.Combine(destination, FileName));
        return Task.CompletedTask;
    }

    public async Task<Result<Unit, string>> WriteParkedAsync(
        string folderPath,
        CredentialPair pair,
        RefreshTokenFingerprint expected,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pair);
        string path = Path.Combine(ProfileFolder(folderPath), FileName);
        CredentialPair? current = await ReadPairAsync(path, cancellationToken);
        if (current is null)
        {
            return Result<Unit, string>.Failure("no parked pair at " + path + "; nothing to replace");
        }

        if (current.Fingerprint != expected)
        {
            return Result<Unit, string>.Failure("the parked pair at " + path + " is no longer the one being replaced (fingerprint " + current.Fingerprint.Sha256Hex[..12] + " vs expected " + expected.Sha256Hex[..12] + ")");
        }

        await AtomicJsonFile.WriteAsync(path, pair.Raw, cancellationToken);
        return Result<Unit, string>.Success(Unit.Value);
    }

    public Task<Result<IAsyncDisposable, string>> AcquireRefreshLockAsync(TimeSpan waitBound, CancellationToken cancellationToken) =>
        _refreshLock.AcquireAsync(waitBound, cancellationToken);

    public string? FreshLockFileName(TimeSpan maxAge)
    {
        if (!Directory.Exists(_liveConfigDirectory))
        {
            return null;
        }

        DateTime threshold = _timeProvider.GetUtcNow().UtcDateTime - maxAge;
        foreach (string path in Directory.EnumerateFiles(_liveConfigDirectory, "*.lock"))
        {
            string name = Path.GetFileName(path);
            if (string.Equals(name, DaemonLockFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (File.GetLastWriteTimeUtc(path) >= threshold)
            {
                return name;
            }
        }

        return null;
    }

    public static string MailboxPath(string profilesRoot, SideName side) =>
        Path.Combine(Path.GetFullPath(profilesRoot), TransitDirectoryName, side.Value);

    public static string ClaimedFileName(string folderName) => folderName + FileName;

    public string ClaimedPathFor(string folderPath, SideName side) =>
        Path.Combine(MailboxFor(side), ClaimedName(ProfileFolder(folderPath)));

    public string ExportPathFor(string folderPath, SideName side) =>
        ClaimedPathFor(folderPath, side) + IncomingSuffix;

    private string MailboxFor(SideName side) => MailboxPath(_profilesRoot, side);

    private string ClaimedName(string folder) => ClaimedFileName(SessionFamilyStore.SlotKey(_profilesRoot, folder));

    private static async Task<CredentialPair?> ReadPairAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        byte[] bytes = await SharedFileReader.ReadAllBytesAsync(path, cancellationToken);
        var node = JsonNode.Parse(bytes);
        if (node is not JsonObject raw)
        {
            throw new InvalidDataException("The credential file at " + path + " is not a JSON object.");
        }

        return CredentialPair.FromJson(raw).Match(
            static pair => pair,
            reason => throw new InvalidDataException("The credential file at " + path + " is unreadable: " + reason));
    }

    private void Rename(string sourcePath, string destinationPath)
    {
        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException("No credential pair to move.", sourcePath);
        }

        if (File.Exists(destinationPath))
        {
            throw new InvalidOperationException("Refusing to move " + sourcePath + ": " + destinationPath + " already holds a credential pair, and a second holder is never created.");
        }

        if (!SameVolume.OnOneVolume(sourcePath, destinationPath, _deviceId))
        {
            throw new InvalidOperationException("Refusing to move " + sourcePath + " to " + destinationPath + ": the paths are on different volumes and a move must be a rename, never a copy.");
        }

        int renamed = SameVolume.MoveByRename(sourcePath, destinationPath, _rename);
        if (renamed == SameVolume.CrossDeviceError)
        {
            throw new InvalidOperationException("Refusing to move " + sourcePath + " to " + destinationPath + ": the paths are on different volumes and a move must be a rename, never a copy.");
        }

        if (renamed != 0)
        {
            throw new IOException("Refusing to move " + sourcePath + " to " + destinationPath + ": rename returned " + renamed + ".");
        }
    }

    private string ProfileFolder(string folderPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        Result<string, string> child = DirectoryLinks.ProfileOrSessionSlot(_profilesRoot, folderPath);
        if (child.IsFailure)
        {
            throw new ArgumentException(child.Error, nameof(folderPath));
        }

        return child.Value;
    }
}
