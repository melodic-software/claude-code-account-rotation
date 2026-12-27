using System.Globalization;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.App.Quota.State;

internal static class RefreshOutcomeTelemetryExtensions
{
    public static void RecordRefreshOutcome(this AppTelemetry telemetry, RefreshOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(telemetry);
        ArgumentNullException.ThrowIfNull(outcome);
        string kind = outcome.Kind.ToString();
        string? failureReason = outcome.Kind == RefreshOutcomeKind.Read
            ? null
            : RefreshFailureReasons.ToWireCode(outcome.EffectiveFailureReason) ?? kind;
        telemetry.RecordRefreshAttempt(kind, outcome.Kind == RefreshOutcomeKind.RateLimited, failureReason);
    }
}

internal enum RefreshOutcomeKind
{
    Read,

    SessionWillRefresh,

    RateLimited,

    BudgetRefused,

    Skipped,

    NeedsLogin,

    HeldElsewhere,

    Stranded,

    Lost,

    TokenRefreshFailed,

    ReadFailed,

    LoginDead,
}

internal sealed record RefreshOutcome(
    RefreshOutcomeKind Kind,
    string Message,
    DateTimeOffset? RetryAt,
    DateTimeOffset RecordedAt,
    RefreshFailureReason? FailureReason = null,
    string? RecoveryHint = null)
{
    public RefreshFailureReason EffectiveFailureReason =>
        FailureReason ?? DeriveFailureReason(Kind, Message);

    public string? EffectiveRecoveryHint =>
        RecoveryHint ?? RefreshMessages.RecoveryHintFor(EffectiveFailureReason);

    internal static RefreshFailureReason DeriveFailureReason(RefreshOutcomeKind kind, string message) => kind switch
    {
        RefreshOutcomeKind.Read => RefreshFailureReason.None,
        RefreshOutcomeKind.SessionWillRefresh => RefreshFailureReason.SessionWillRefresh,
        RefreshOutcomeKind.HeldElsewhere => RefreshFailureReason.HeldElsewhere,
        RefreshOutcomeKind.LoginDead => message is RefreshMessages.LoginPresumedDead or RefreshMessages.LoginPausedOnRoster
            ? RefreshFailureReason.LoginPresumedDead
            : RefreshFailureReason.LoginDead,
        RefreshOutcomeKind.RateLimited => RefreshFailureReason.RateLimited,
        RefreshOutcomeKind.Skipped => message == RefreshMessages.Paused
            ? RefreshFailureReason.Paused
            : RefreshFailureReason.Skipped,
        RefreshOutcomeKind.NeedsLogin => RefreshFailureReason.NeedsLogin,
        RefreshOutcomeKind.BudgetRefused => RefreshFailureReason.BudgetRefused,
        RefreshOutcomeKind.Stranded => RefreshFailureReason.Stranded,
        RefreshOutcomeKind.Lost => RefreshFailureReason.Lost,
        RefreshOutcomeKind.TokenRefreshFailed => RefreshFailureReason.TokenRefreshFailed,
        RefreshOutcomeKind.ReadFailed => RefreshFailureReason.ReadFailed,
        _ => RefreshFailureReason.Skipped,
    };
}

internal static class RefreshMessages
{
    public const string MutationInProgress = "another credential change is in progress";
    public const string LoginInProgress = "a login is in progress";
    public const string PairChanged = "the pair changed underneath the refresh";
    public const string LiveIdentityUnverified = "live identity unverified";
    public const string LiveIdentityBusy = "a credential change was running; refresh again";
    public const string SessionWillRefresh = "session will refresh";
    public const string NeedsLogin = "no credentials on this machine; log in again";
    public const string CliLoggedOut = "the CLI logged out of this account; log in again";
    public const string HeldElsewhere = "in use by the other side of this machine";
    public const string InTransit = "a hand-off is in flight; refresh again when it lands";
    public const string Read = "read just now";
    public const string TokenRefreshFailed = "the token endpoint did not answer with new credentials";
    public const string LoginDead = "Anthropic rejected this login; click Log in again";
    public const string LoginPausedOnRoster = "the token endpoint refused this login 3 times in a row, and this account is paused, so Switch does not retry it; resume it or click Log in again";
    public const string LoginPresumedDead = "the token endpoint refused this login 3 times in a row; Switch retries the login first, or click Log in again";
    public const string Stranded = "credentials stranded in recovery";
    public const string Lost = "credentials lost; log in again";
    public const string ReadFailedTransport = "the usage endpoint could not be read";
    public const string ReadFailedUnauthorized = "the refreshed credentials were rejected; log this account in again";
    public const string ReadFailedMalformed = "the usage endpoint answered something this build could not read";
    public const string Paused = "paused";
    private const string ReadRecentlyPrefix = "read ";

    public static string RateLimited(TimeSpan remaining) =>
        "rate limited, retry in " + Seconds(remaining) + " s";

    public static string ReadRecently(TimeSpan sinceLastRead) =>
        ReadRecentlyPrefix + Seconds(sinceLastRead) + " s ago";

    public static bool IsReadRecently(string? message) =>
        message?.StartsWith(ReadRecentlyPrefix, StringComparison.Ordinal) == true;

    public static string ReadBy(SideName side) => "read just now through " + side.Value;

    public static string ReadByRemotePeer(string peerLabel) => "read just now through " + peerLabel;

    public static string RemotePeerUnreachable(string peerLabel) => "held on " + peerLabel + ", which could not be reached for refresh";

    public static string RemotePeerDetail(string peerLabel, string detail) => "on " + peerLabel + ": " + detail;

    public static string? RecoveryHintFor(RefreshFailureReason reason) => reason switch
    {
        RefreshFailureReason.None => null,
        RefreshFailureReason.SessionWillRefresh => "Run a quick Claude Code command on the active side or click Refresh once its session renews the token.",
        RefreshFailureReason.HeldElsewhere => "Ensure the machine or side holding this account is online, then retry Refresh.",
        RefreshFailureReason.LoginDead => "Click Log in again to re-authenticate this account.",
        RefreshFailureReason.LoginPresumedDead => "Click Switch to retry the paused login once, or click Log in again.",
        RefreshFailureReason.RateLimited => "Wait until the rate-limit lockout clears before refreshing again.",
        RefreshFailureReason.Paused => "Resume this account on the roster to include it in automatic and manual refreshes.",
        RefreshFailureReason.NeedsLogin => "Click Log in to sign this account in on this machine.",
        RefreshFailureReason.BudgetRefused => "Wait for the per-account refresh gap to pass before refreshing again.",
        RefreshFailureReason.Stranded => "Click Refresh on this card or restart the tool to restore the stranded credentials.",
        RefreshFailureReason.Lost => "Click Log in again to replace the lost credential pair.",
        RefreshFailureReason.TokenRefreshFailed => "Retry Refresh in a minute; if this repeats, click Log in again.",
        RefreshFailureReason.ReadFailed => "Check connectivity and retry Refresh.",
        RefreshFailureReason.Skipped => "Wait for the in-progress credential operation to finish, then retry Refresh.",
        _ => null,
    };

    public static string SessionWillRefreshOn(SideName side) => "the session on " + side.Value + " will refresh; refresh again after it does";

    public static string LoginDeadLiveOn(string side) =>
        "Anthropic rejected the login parked here; " + side + " is live on this account, and its next switch sets this pair aside";

    public static string LoginPausedLiveOn(string side) =>
        "the token endpoint refused the login parked here 3 times in a row; " + side + " is live on this account, so no login is offered here";

    public static string SideUnreachable(SideName side) => "in use by " + side.Value + ", which did not answer; start it and refresh again";

    public static string NotHeldBy(SideName side) => "in use by " + side.Value + ", which does not hold it now; refresh again after the hand-off settles";

    public const string BudgetSpent = "the read budget for this account is spent for now";

    public static string RestoreNeedsLogin(AccountEmail account) =>
        "The rotated credentials for " + account.Value + " are held in the recovery directory and no parked pair is there to replace; log that account in again.";

    public static string RestoreRefused(AccountEmail account) =>
        "The rotated credentials for " + account.Value + " could not be written back and are kept in the recovery directory; the next start, or that card's Refresh, tries again.";

    public static string RestoreStale(AccountEmail account) =>
        "A recovery file for " + account.Value + " no longer matches that account's parked credentials and was moved aside; the parked pair on disk is the current one.";

    public const string RestoreUnreadable =
        "A recovery file could not be read and was moved aside; if an account reports needing a login, log it in again.";

    public const string RestoreMisfiled =
        "A recovery file did not name the account folder it was filed under and was moved aside; if an account reports needing a login, log it in again.";

    public const string RestoreKept =
        "A recovery file could not be applied yet and was kept; if an account reports needing a login, log it in again.";

    private static string Seconds(TimeSpan span) =>
        Math.Max(0, (int)Math.Ceiling(span.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
}
