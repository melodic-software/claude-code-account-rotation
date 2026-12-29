using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Quota.State;

internal sealed record ParkedCredentials(ICredentialPairStore Pairs, ProfileFolderStore Profiles);

internal sealed partial class RecoveryFiles
{
    public const string DirectoryName = "recovery";
    public const string StaleDirectoryName = "stale";
    private const string FileSuffix = ".credentials.json";

    private static readonly StringComparison _folderComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly ICredentialPairStore _pairs;
    private readonly ProfileFolderStore _profiles;
    private readonly QuotaState _state;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<RecoveryFiles> _logger;
    private readonly string _directory;
    private readonly string _staleDirectory;

    public RecoveryFiles(
        string appDataDirectory,
        ParkedCredentials parked,
        QuotaState state,
        ILogger<RecoveryFiles> logger,
        TimeProvider timeProvider)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        ArgumentNullException.ThrowIfNull(parked);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _pairs = parked.Pairs;
        _profiles = parked.Profiles;
        _state = state;
        _logger = logger;
        _timeProvider = timeProvider;
        _directory = Path.Combine(Path.GetFullPath(appDataDirectory), DirectoryName);
        _staleDirectory = Path.Combine(_directory, StaleDirectoryName);
    }

    public bool HasRecoveryFor(string folderPath) => File.Exists(PathFor(folderPath));

    public async Task<bool> WriteAsync(
        string folderPath,
        RefreshTokenFingerprint expected,
        CredentialPair pair,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pair);
        try
        {
            Directory.CreateDirectory(_directory);
            JsonObject envelope = new()
            {
                ["folder"] = folderPath,
                ["expectedFingerprint"] = expected.Sha256Hex,
                ["pair"] = pair.Raw.DeepClone(),
            };
            await AtomicJsonFile.WriteAsync(PathFor(folderPath), envelope, cancellationToken);
            LogStranded(FolderName(folderPath), expected.Sha256Hex[..12], pair.Fingerprint.Sha256Hex[..12]);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            string folder = FolderName(folderPath);
            LogRecoveryWriteFailed(folder, exception.GetType().Name);
            LogRecoveryWriteFailedDetail(folder, exception);
            return false;
        }
    }

    public async Task<bool> RestoreAsync(string folderPath, CancellationToken cancellationToken)
    {
        string path = PathFor(folderPath);
        if (!File.Exists(path))
        {
            return true;
        }

        await RestoreFileAsync(path, cancellationToken);
        return !File.Exists(path);
    }

    public async Task RestoreAllAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(_directory))
        {
            return;
        }

        foreach (string path in Directory.EnumerateFiles(_directory, "*" + FileSuffix))
        {
            await RestoreFileAsync(path, cancellationToken);
        }
    }

    private string FolderName(string folderPath) =>
        SessionFamilyStore.SlotKey(_profiles.ProfilesRoot, folderPath);

    private string PathFor(string folderPath) =>
        Path.Combine(_directory, FolderName(folderPath) + FileSuffix);

    private static string FolderKeyFor(string recoveryFilePath) =>
        Path.GetFileName(recoveryFilePath)[..^FileSuffix.Length];

    private async Task RestoreFileAsync(string path, CancellationToken cancellationToken)
    {
        string folder = FolderKeyFor(path);
        try
        {
            if (await ReadEnvelopeAsync(path, cancellationToken) is not Envelope envelope)
            {
                MoveAside(path);
                _state.WarnRecovery(folder, RefreshMessages.RestoreUnreadable);
                return;
            }

            if (!string.Equals(FolderName(envelope.Folder), folder, _folderComparison))
            {
                MoveAside(path);
                _state.WarnRecovery(folder, RefreshMessages.RestoreMisfiled);
                return;
            }

            AccountEmail? account = await AccountInAsync(envelope.Folder, cancellationToken);
            CredentialPair? current = await _pairs.ReadParkedAsync(envelope.Folder, cancellationToken);
            if (current is null)
            {
                _state.WarnRecovery(folder, Warning(account, RefreshMessages.RestoreNeedsLogin, RefreshMessages.RestoreKept));
                return;
            }

            if (current.Fingerprint != envelope.Expected)
            {
                MoveAside(path);
                _state.WarnRecovery(folder, Warning(account, RefreshMessages.RestoreStale, RefreshMessages.RestoreUnreadable));
                return;
            }

            Result<Unit, string> written = await _pairs.WriteParkedAsync(envelope.Folder, envelope.Pair, envelope.Expected, cancellationToken);
            if (written.IsFailure)
            {
                LogRestoreRefused(FolderName(envelope.Folder), written.Error);
                _state.WarnRecovery(folder, Warning(account, RefreshMessages.RestoreRefused, RefreshMessages.RestoreKept));
                return;
            }

            File.Delete(path);
            _state.ClearRecoveryWarning(folder);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                LogRestored(folder, envelope.Expected.Sha256Hex[..12], envelope.Pair.Fingerprint.Sha256Hex[..12]);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or JsonException)
        {
            KeptForLater(folder, exception);
        }
    }

    private static string Warning(AccountEmail? account, Func<AccountEmail, string> named, string anonymous) =>
        account is AccountEmail known ? named(known) : anonymous;

    private void KeptForLater(string folder, Exception exception)
    {
        LogRestoreFailed(folder, exception.GetType().Name);
        LogRestoreFailedDetail(folder, exception);
        _state.WarnRecovery(folder, RefreshMessages.RestoreKept);
    }

    private async Task<AccountEmail?> AccountInAsync(string folderPath, CancellationToken cancellationToken)
    {
        try
        {
            return (await _profiles.ReadAccountAsync(SessionFamilyStore.AccountFolderFor(_profiles.ProfilesRoot, folderPath), cancellationToken))?.Email;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private void MoveAside(string path)
    {
        Directory.CreateDirectory(_staleDirectory);
        string stamped = FolderKeyFor(path)
            + "."
            + _timeProvider.GetUtcNow().UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture)
            + FileSuffix;
        File.Move(path, Path.Combine(_staleDirectory, stamped), overwrite: false);
    }

    private static async Task<Envelope?> ReadEnvelopeAsync(string path, CancellationToken cancellationToken)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(await SharedFileReader.ReadAllBytesAsync(path, cancellationToken));
        }
        catch (JsonException)
        {
            return null;
        }

        if (parsed is not JsonObject envelope
            || Text(envelope, "folder") is not string folder
            || Text(envelope, "expectedFingerprint") is not string fingerprint
            || envelope["pair"] is not JsonObject raw)
        {
            return null;
        }

        Result<CredentialPair, string> pair = CredentialPair.FromJson(raw);
        return pair.IsFailure ? null : new Envelope(folder, new RefreshTokenFingerprint(fingerprint), pair.Value);
    }

    private static string? Text(JsonObject envelope, string key) =>
        envelope[key] is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) ? text : null;

    private sealed record Envelope(string Folder, RefreshTokenFingerprint Expected, CredentialPair Pair);

    [LoggerMessage(Level = LogLevel.Warning, Message = "credential pair for {Folder} stranded in recovery (replacing {Expected}, rotated to {Rotated})")]
    private partial void LogStranded(string folder, string expected, string rotated);

    [LoggerMessage(Level = LogLevel.Error, Message = "the rotated credential pair for {Folder} could not be written to recovery and is lost ({Failure})")]
    private partial void LogRecoveryWriteFailed(string folder, string failure);

    [LoggerMessage(Level = LogLevel.Debug, Message = "the recovery write for {Folder} failed")]
    private partial void LogRecoveryWriteFailedDetail(string folder, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "recovery restored the credential pair for {Folder} ({Expected} to {Rotated})")]
    private partial void LogRestored(string folder, string expected, string rotated);

    [LoggerMessage(Level = LogLevel.Warning, Message = "recovery for {Folder} was refused by the store: {Reason}")]
    private partial void LogRestoreRefused(string folder, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the recovery file for {Folder} could not be applied and was kept ({Failure})")]
    private partial void LogRestoreFailed(string folder, string failure);

    [LoggerMessage(Level = LogLevel.Debug, Message = "the recovery file for {Folder} could not be applied")]
    private partial void LogRestoreFailedDetail(string folder, Exception exception);
}
