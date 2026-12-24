using System.Globalization;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Quota;

/// <summary>
/// What one account's turn in a refresh pass came to. Ordered as the pass
/// decides them: the two that mean numbers landed or are about to, the three
/// refusals that cost the endpoint nothing, then the four ways a credential
/// operation ended badly and the read failure that is none of those, and last
/// the login the token endpoint refused.
/// </summary>
internal enum RefreshOutcomeKind
{
    /// <summary>The usage endpoint answered and the card has fresh numbers.</summary>
    Read,

    /// <summary>
    /// The live pair's access token is expired or was rejected. This tool never
    /// refreshes the live pair: the running CLI session owns that lineage and
    /// renews it itself, usually within the minute.
    /// </summary>
    SessionWillRefresh,

    /// <summary>A 429 from one of the two hosts; <see cref="RefreshOutcome.RetryAt"/> says when the lockout lifts.</summary>
    RateLimited,

    /// <summary>The tool's own budget refused the read; nothing was sent.</summary>
    BudgetRefused,

    /// <summary>Another credential operation owned the folder or the gate, so the turn was passed over.</summary>
    Skipped,

    /// <summary>No credential pair exists for this account yet.</summary>
    NeedsLogin,

    /// <summary>
    /// The other side of this machine holds this account's pair, or a hand-off
    /// for it is in flight. There is no pair here to read with and nothing to
    /// ask the endpoint, so the turn costs no request at all.
    /// </summary>
    HeldElsewhere,

    /// <summary>
    /// The token endpoint rotated the pair and the write-back could not land it,
    /// so the rotated pair is in the recovery directory and the file in the folder
    /// is dead. A restart or a per-card refresh clears it.
    /// </summary>
    Stranded,

    /// <summary>The rotated pair could not even reach the recovery directory: the lineage is gone.</summary>
    Lost,

    /// <summary>The token endpoint did not answer with new credentials; the old pair is untouched.</summary>
    TokenRefreshFailed,

    /// <summary>The usage endpoint did not answer with numbers this build could read.</summary>
    ReadFailed,

    /// <summary>
    /// The token endpoint refused the parked pair's refresh token, so the login
    /// behind it is dead. Nothing is sent for that pair again until a new login
    /// replaces it; the card offers the login.
    /// </summary>
    LoginDead,
}

/// <summary>
/// One account's outcome from one pass: flat, the shape every result in this
/// codebase takes. <paramref name="Message"/> is what the card renders, so it is
/// always a curated constant or built from an account e-mail and a count of
/// seconds; a string from the credential store never becomes one, because those
/// carry the file's path. <paramref name="RetryAt"/> is set only when something
/// external says when to come back.
/// </summary>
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

/// <summary>
/// Every sentence a card can show for a refresh. They live together so the set
/// is auditable in one read: nothing here interpolates a path, a token, or a
/// message from a lower layer.
/// </summary>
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

    /// <summary>"rate limited, retry in N s", the countdown clamped at zero.</summary>
    public static string RateLimited(TimeSpan remaining) =>
        "rate limited, retry in " + Seconds(remaining) + " s";

    /// <summary>
    /// "read N s ago", which is what a budget refusal owes the operator: the
    /// refusal is only meaningful next to how recently the numbers on the card
    /// were taken. Measured from the snapshot the card is showing rather than
    /// from the budget, which counts reservations and has no notion of when an
    /// account's numbers were last seen.
    /// </summary>
    public static string ReadRecently(TimeSpan sinceLastRead) =>
        ReadRecentlyPrefix + Seconds(sinceLastRead) + " s ago";

    public static bool IsReadRecently(string? message) =>
        message?.StartsWith(ReadRecentlyPrefix, StringComparison.Ordinal) == true;

    /// <summary>A read another side made for the leader, with its own live access token.</summary>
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

    /// <summary>The other side's live access token is expired or was rejected; its session renews it.</summary>
    public static string SessionWillRefreshOn(SideName side) => "the session on " + side.Value + " will refresh; refresh again after it does";

    /// <summary>
    /// A rejected login parked here for an account the named side is live on
    /// through a login made there: no login is offered here, and the next
    /// hand-off sets the rejected pair aside.
    /// </summary>
    public static string LoginDeadLiveOn(string side) =>
        "Anthropic rejected the login parked here; " + side + " is live on this account, and its next switch sets this pair aside";

    /// <summary>
    /// A paused login parked here for an account the named side is live on: no
    /// login is offered here, and the pause is not a rejection, so no hand-off
    /// sets the pair aside either.
    /// </summary>
    public static string LoginPausedLiveOn(string side) =>
        "the token endpoint refused the login parked here 3 times in a row; " + side + " is live on this account, so no login is offered here";

    /// <summary>The side the holder record names did not answer.</summary>
    public static string SideUnreachable(SideName side) => "in use by " + side.Value + ", which did not answer; start it and refresh again";

    /// <summary>The side the holder record names answered that it does not hold this account.</summary>
    public static string NotHeldBy(SideName side) => "in use by " + side.Value + ", which does not hold it now; refresh again after the hand-off settles";

    /// <summary>The refusal for an account that spent its window rather than its gap.</summary>
    public const string BudgetSpent = "the read budget for this account is spent for now";

    /// <summary>The recovery warning for a folder whose parked pair is gone: only the account is named, never the folder.</summary>
    public static string RestoreNeedsLogin(AccountEmail account) =>
        "The rotated credentials for " + account.Value + " are held in the recovery directory and no parked pair is there to replace; log that account in again.";

    /// <summary>
    /// The recovery warning for a file the store refused to apply although the
    /// folder does still hold a pair. Its own sentence rather than the one above,
    /// which says there is nothing in the folder to replace and would be false
    /// here.
    /// </summary>
    public static string RestoreRefused(AccountEmail account) =>
        "The rotated credentials for " + account.Value + " could not be written back and are kept in the recovery directory; the next start, or that card's Refresh, tries again.";

    /// <summary>The recovery warning for a file whose folder was legitimately rewritten since.</summary>
    public static string RestoreStale(AccountEmail account) =>
        "A recovery file for " + account.Value + " no longer matches that account's parked credentials and was moved aside; the parked pair on disk is the current one.";

    /// <summary>The recovery warning for a file that could not be read at all.</summary>
    public const string RestoreUnreadable =
        "A recovery file could not be read and was moved aside; if an account reports needing a login, log it in again.";

    /// <summary>
    /// The recovery warning for a file whose envelope names a different folder
    /// than the file is filed under. The file name is what the sweep trusts when
    /// it decides which folder to rewrite, so a file that disagrees with itself
    /// is moved aside rather than applied to either.
    /// </summary>
    public const string RestoreMisfiled =
        "A recovery file did not name the account folder it was filed under and was moved aside; if an account reports needing a login, log it in again.";

    /// <summary>
    /// The recovery warning for a file still sitting in the recovery directory,
    /// waiting for a start or a refresh that can apply it. Distinct from the
    /// sentence above because nothing moved anywhere: sending the operator to the
    /// stale directory for a file that is not there is the sort of message this
    /// catalogue exists to prevent.
    /// </summary>
    public const string RestoreKept =
        "A recovery file could not be applied yet and was kept; if an account reports needing a login, log it in again.";

    private static string Seconds(TimeSpan span) =>
        Math.Max(0, (int)Math.Ceiling(span.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
}
