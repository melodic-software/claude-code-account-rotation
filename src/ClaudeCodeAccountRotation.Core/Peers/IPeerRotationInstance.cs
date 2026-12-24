using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.Core.Peers;

public sealed record ImportRequest(
    AccountEmail Email,
    string? ClaimedPath,
    RefreshTokenFingerprint Fingerprint,
    JsonObject? Account,
    string ExportPath)
{
    public bool IsRelease => ClaimedPath is null;
}

public sealed record ImportAnswer(
    RefreshTokenFingerprint? ExportedFingerprint,
    AccountEmail? Outgoing,
    bool AlreadyImported,
    ImportResult? Result);

public sealed record ImportResult(
    AccountEmail? Outgoing,
    RefreshTokenFingerprint? OutgoingFingerprint,
    JsonObject? OutgoingAccount,
    bool AlreadyImported);

public sealed record ImportStatus(
    bool Imported,
    ImportStep? JournalStep,
    RefreshTokenFingerprint? LiveFingerprint,
    OAuthAccountBlock? LiveAccount,
    string Detail,
    DateTimeOffset? LoginExpiresAt = null,
    bool LiveLoginDead = false);

public sealed record LogOutAnswer(bool LoggedOut, string Detail);

public sealed record PeerDashboard(
    SideName Side,
    AccountEmail? LiveAccount,
    RefreshTokenFingerprint? LiveFingerprint,
    ImportStep? ImportJournalStep,
    string? Version,
    JsonObject? LiveAccountBlock = null,
    StatuslineSnapshot? Tee = null,
    DateTimeOffset? LoginExpiresAt = null,
    bool LiveLoginDead = false)
{
    public int? ProtocolVersion { get; init; }

    public ProtocolVersion EffectiveProtocolVersion => Fleet.ProtocolVersion.FromWire(ProtocolVersion);
}

public enum PeerUsageOutcome
{
    Read,

    SessionWillRefresh,

    NotHeld,

    RateLimited,

    Failed,
}

public sealed record PeerUsageRead(
    PeerUsageOutcome Outcome,
    JsonObject? Body,
    TimeSpan? RetryAfter,
    string Detail,
    DateTimeOffset? CapturedAt = null)
{
    public static string NotOwnedDetail(AccountEmail email) => "this side's live pair is not " + email.Value + "'s and this side released it";
}

public interface IPeerRotationInstance
{
    SideName Side { get; }

    Task<Result<PeerDashboard, string>> ReadDashboardAsync(CancellationToken cancellationToken);

    Task<Result<ImportAnswer, string>> ImportAsync(ImportRequest request, CancellationToken cancellationToken);

    Task<Result<ImportResult, string>> CommitImportAsync(AccountEmail email, CancellationToken cancellationToken);

    Task<Result<Unit, string>> AbortImportAsync(AccountEmail email, CancellationToken cancellationToken);

    Task<Result<ImportStatus, string>> ImportStatusAsync(AccountEmail email, CancellationToken cancellationToken);

    Task<Result<string, string>> ShutdownAsync(CancellationToken cancellationToken);

    Task<Result<LogOutAnswer, string>> LogOutAsync(AccountEmail email, CancellationToken cancellationToken);

    Task<Result<PeerUsageRead, string>> ReadUsageAsync(AccountEmail email, RefreshTokenFingerprint? expected, CancellationToken cancellationToken);
}
