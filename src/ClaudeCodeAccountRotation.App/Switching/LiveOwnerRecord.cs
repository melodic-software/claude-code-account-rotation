using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core.Identity;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed partial class LiveOwnerRecord
{
    public const string FileName = "live-owner.json";

    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;

    public LiveOwnerRecord(string appDataDirectory, TimeProvider timeProvider, ILogger logger)
        : this(timeProvider, logger, PathUnder(appDataDirectory))
    {
    }

    private LiveOwnerRecord(TimeProvider timeProvider, ILogger logger, string path)
    {
        Path = path;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public static LiveOwnerRecord At(string path, TimeProvider timeProvider, ILogger logger) => new(timeProvider, logger, path);

    public string Path { get; }

    public static string PathUnder(string appDataDirectory) =>
        System.IO.Path.Combine(System.IO.Path.GetFullPath(appDataDirectory), "state", FileName);

    public async Task WriteAsync(
        RefreshTokenFingerprint fingerprint,
        AccountEmail owner,
        OAuthAccountBlock? account,
        CancellationToken cancellationToken,
        SessionFamilyId? sessionFamily = null)
    {
        JsonObject? kept = account?.Raw;
        SessionFamilyId? keptFamily = sessionFamily;
        if (await ReadAsync(cancellationToken) is { } existing && existing.Email == owner)
        {
            kept ??= existing.Account?.Raw;
            keptFamily ??= existing.SessionFamily;
        }

        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        JsonObject record = new()
        {
            ["fingerprint"] = fingerprint.Sha256Hex,
            ["email"] = owner.Value,
            ["at"] = _timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture),
        };
        if (kept is not null)
        {
            record["account"] = kept.DeepClone();
        }

        if (keptFamily is SessionFamilyId family && !family.IsDefault)
        {
            record["sessionFamily"] = family.Value;
        }

        await AtomicJsonFile.WriteAsync(Path, record, cancellationToken);
    }

    public Task DeleteAsync(CancellationToken cancellationToken) =>
        AtomicBytesFile.DeleteWithRetryAsync(Path, cancellationToken);

    public async Task<LiveOwner?> ResolveAsync(RefreshTokenFingerprint? liveFingerprint, OAuthAccountBlock? named, CancellationToken cancellationToken)
    {
        if (liveFingerprint is not RefreshTokenFingerprint live || await ReadAsync(cancellationToken) is not { } record)
        {
            return null;
        }

        if (record.Fingerprint == live)
        {
            return new LiveOwner(record.Email, record.Account, FingerprintMatched: true, record.SessionFamily);
        }

        if (named?.Email == record.Email)
        {
            await WriteAsync(live, record.Email, named, cancellationToken, record.SessionFamily);
            LogOwnerRebound(record.Email.Value, live.Sha256Hex[..12]);
            return new LiveOwner(record.Email, named, FingerprintMatched: true, record.SessionFamily);
        }

        if (named?.ProfileFetchedAt is DateTimeOffset fetchedAt && record.RecordedAt is DateTimeOffset writtenAt && fetchedAt > writtenAt)
        {
            LogOwnerReleased(record.Email.Value, named.Email?.Value ?? "(none)");
            await DeleteAsync(cancellationToken);
            return null;
        }

        LogOwnerStale(record.Email.Value, named?.Email?.Value ?? "(none)");
        return new LiveOwner(record.Email, record.Account, FingerprintMatched: false, record.SessionFamily);
    }

    public async Task<bool> NamesOwnerAsync(AccountEmail owner, RefreshTokenFingerprint liveFingerprint, OAuthAccountBlock? named, CancellationToken cancellationToken) =>
        await ReadAsync(cancellationToken) is { } record
        && record.Email == owner
        && (record.Fingerprint == liveFingerprint || named?.Email == owner);

    public async Task<bool> ReleasedAsync(AccountEmail owner, CancellationToken cancellationToken) =>
        !File.Exists(Path) || (await ReadAsync(cancellationToken) is { } record && record.Email != owner);

    private async Task<Recorded?> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(Path))
        {
            return null;
        }

        JsonObject? record;
        try
        {
            record = JsonNode.Parse(await SharedFileReader.ReadAllBytesAsync(Path, cancellationToken)) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }

        string? fingerprint = Text(record, "fingerprint");
        string? email = Text(record, "email");
        if (fingerprint is null || email is null)
        {
            return null;
        }

        DateTimeOffset? at = Text(record, "at") is string stamp
            && DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsed)
            ? parsed
            : null;
        OAuthAccountBlock? account = record?["account"] is JsonObject block ? OAuthAccountBlock.FromJson((JsonObject)block.DeepClone()) : null;
        SessionFamilyId? sessionFamily = Text(record, "sessionFamily") is string familyText
            && SessionFamilyId.Parse(familyText) is { IsSuccess: true } parsedFamily
            ? parsedFamily.Value
            : null;
        return new Recorded(new RefreshTokenFingerprint(fingerprint), new AccountEmail(email), at, account?.Email == new AccountEmail(email) ? account : null, sessionFamily);
    }

    private static string? Text(JsonObject? record, string name) =>
        record?[name] is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private sealed record Recorded(
        RefreshTokenFingerprint Fingerprint,
        AccountEmail Email,
        DateTimeOffset? RecordedAt,
        OAuthAccountBlock? Account,
        SessionFamilyId? SessionFamily = null);

    [LoggerMessage(Level = LogLevel.Information, Message = "live owner record re-bound to the rotated pair {Fingerprint} for {Owner}")]
    private partial void LogOwnerRebound(string owner, string fingerprint);

    [LoggerMessage(Level = LogLevel.Information, Message = "live owner record for {Owner} released: the CLI stamped a login as {Named} after it was written")]
    private partial void LogOwnerReleased(string owner, string named);

    [LoggerMessage(Level = LogLevel.Warning, Message = "live owner record for {Owner} disagrees with the state file, which names {Named} from before the record")]
    private partial void LogOwnerStale(string owner, string named);
}

internal sealed record LiveOwner(
    AccountEmail Email,
    OAuthAccountBlock? Account,
    bool FingerprintMatched,
    SessionFamilyId? SessionFamily = null)
{
    public SessionFamilyId EffectiveSessionFamily => SessionFamily ?? SessionFamilyId.Default;
}
