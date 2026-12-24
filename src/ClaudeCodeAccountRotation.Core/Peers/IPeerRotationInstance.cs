using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.Core.Peers;

/// <summary>
/// What the leader asks the follower to take, and what it asks it to give up.
/// No token crosses the wire: identity is the SHA-256 fingerprint and the pair
/// itself is read from <see cref="ClaimedPath"/>, a file on the store's own
/// volume that the leader renamed into the mailbox before asking. Both paths
/// are spelled in the <b>peer's</b> namespace, which is what
/// <c>storePathFromPeer</c> is for.
/// <para>
/// A <b>release</b> is this same request with its incoming half empty, and it
/// is deliberately not a second contract: the follower's journal, its crash
/// table, its two-call export gate, its commit budget and its refresh-lock
/// heartbeat are the same machinery whichever way the pair is moving.
/// </para>
/// </summary>
/// <param name="Email">
/// The account this transaction is about, and the key <c>commit</c>,
/// <c>abort</c> and <c>import-status</c> answer on. For an import it is the
/// account arriving; for a release it is the one leaving, because that is the
/// only account a release names.
/// </param>
/// <param name="Fingerprint">
/// The pair this transaction is about, as the leader last read it. For an
/// import it is what the stage must read back as. For a release it is the
/// pair the leader last saw live on that side. A side that has since
/// switched to another account refuses before exporting. A side whose live
/// pair has rotated exports the pair it holds, and the answer names that
/// fingerprint so the leader parks it.
/// </param>
public sealed record ImportRequest(
    AccountEmail Email,
    string? ClaimedPath,
    RefreshTokenFingerprint Fingerprint,
    JsonObject? Account,
    string ExportPath)
{
    /// <summary>
    /// Whether nothing arrives on that side: the park-back of its live pair
    /// into the store, with no incoming pair to put in its place. Read off the
    /// absent <see cref="ClaimedPath"/>, which is the one thing an import
    /// cannot be without — a release has no claimed file because the leader
    /// claimed nothing.
    /// </summary>
    public bool IsRelease => ClaimedPath is null;
}

/// <summary>
/// The answer to the first call: the import has run F1 to F4 and stopped.
/// <see cref="ExportedFingerprint"/> is the outgoing pair the leader must now
/// read natively and verify before it may commit, or null when that side held
/// nothing and there is nothing to verify.
/// </summary>
public sealed record ImportAnswer(
    RefreshTokenFingerprint? ExportedFingerprint,
    AccountEmail? Outgoing,
    bool AlreadyImported,
    ImportResult? Result);

/// <summary>What the commit hands back: which account left that side, and its block for the leader's park.</summary>
public sealed record ImportResult(
    AccountEmail? Outgoing,
    RefreshTokenFingerprint? OutgoingFingerprint,
    JsonObject? OutgoingAccount,
    bool AlreadyImported);

/// <summary>
/// What the follower believes about the import the leader is asking after,
/// decided from the files and not only from its journal. A cleared journal is
/// never "nothing happened". <see cref="LiveAccount"/> is read in the same
/// snapshot as <see cref="LiveFingerprint"/>, so the two never name different
/// accounts.
/// </summary>
/// <param name="LoginExpiresAt">
/// When the login behind that side's live pair runs out, read in the same
/// snapshot as the fingerprint beside it. One family per account means one
/// expiry per card, and for an account this side holds there is no local file
/// to read it from, so this is the only source (design 12). Null when that side
/// holds nothing or its pair carries no such instant.
/// </param>
/// <param name="LiveLoginDead">
/// Whether that side's live file parses and holds no login: the file the CLI
/// leaves behind a logout, with the state file possibly still naming the
/// account. Read in the same snapshot as the fingerprint, which is then null.
/// </param>
public sealed record ImportStatus(
    bool Imported,
    ImportStep? JournalStep,
    RefreshTokenFingerprint? LiveFingerprint,
    OAuthAccountBlock? LiveAccount,
    string Detail,
    DateTimeOffset? LoginExpiresAt = null,
    bool LiveLoginDead = false);

/// <summary>
/// The answer to a logout of a dead login. <see cref="LoggedOut"/> is false
/// only when that side holds a live pair again, which is a definite "no": the
/// login is not dead any more and nothing was removed.
/// </summary>
public sealed record LogOutAnswer(bool LoggedOut, string Detail);

/// <summary>
/// What the follower's dashboard tells the leader's L1 about that side.
/// <see cref="Version"/> is what the version check refuses on: the two
/// processes share a journal vocabulary and a request shape, so a follower
/// built from different sources is refused the import before anything moves,
/// rather than after a rename it cannot finish.
/// </summary>
/// <remarks>
/// <see cref="LiveAccountBlock"/> is that side's <c>oauthAccount</c> block, the
/// same identity its slot's <c>profile.json</c> would carry. It rides along
/// because the leader has to journal it at the claim: after the swap the other
/// side's state file names the <i>incoming</i> account, so a leader that died
/// between the commit and its own journal write could never learn it again,
/// and would park the outgoing pair into a folder with no identity — a slot
/// the roster skips and a later switch refuses. No token is in it.
/// </remarks>
/// <param name="Tee">
/// That side's own rate-limits observation, the free tier of the refresh
/// contract as its live sessions wrote it. Between Refresh clicks, which read a
/// held account through <see cref="IPeerRotationInstance.ReadUsageAsync"/>
/// (design 12), this is where a held account's newest figures on the Windows
/// page come from. Null when that side has no snapshot or none it could
/// attribute.
/// </param>
/// <param name="LiveLoginDead">
/// That side's live file is a logout rather than a pair. <see cref="LiveAccount"/>
/// may still name the account the CLI logged out of, and there is no
/// fingerprint: nothing is left to verify or to lose.
/// </param>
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
    /// <summary>
    /// Wire protocol version reported by the peer, or null when omitted by a
    /// peer predating protocol-version negotiation.
    /// </summary>
    public int? ProtocolVersion { get; init; }

    /// <summary>
    /// Effective protocol version, mapping an absent <see cref="ProtocolVersion"/>
    /// to <see cref="Fleet.ProtocolVersion.LegacyDefault"/>.
    /// </summary>
    public ProtocolVersion EffectiveProtocolVersion => Fleet.ProtocolVersion.FromWire(ProtocolVersion);
}

/// <summary>How a usage read the leader asked another side to make came out.</summary>
public enum PeerUsageOutcome
{
    /// <summary>The usage endpoint answered; <see cref="PeerUsageRead.Body"/> is its answer.</summary>
    Read,

    /// <summary>
    /// That side's live access token is expired or was rejected. The session
    /// there owns the lineage and renews it; no side refreshes it for a read.
    /// </summary>
    SessionWillRefresh,

    /// <summary>That side does not hold this account's pair, holds nothing, or is mid hand-off.</summary>
    NotHeld,

    /// <summary>The usage host answered 429; <see cref="PeerUsageRead.RetryAfter"/> is its wait, when it gave one.</summary>
    RateLimited,

    /// <summary>The usage endpoint could not be read for any other reason.</summary>
    Failed,
}

/// <summary>
/// The answer to <see cref="IPeerRotationInstance.ReadUsageAsync"/>.
/// <paramref name="Body"/> is the usage endpoint's own JSON answer, passed
/// through for the leader to parse with the same parser its own reads use; it
/// holds percentages and reset instants and no token. <paramref name="Detail"/>
/// is a sentence the leader logs, never a token or a path.
/// </summary>
public sealed record PeerUsageRead(
    PeerUsageOutcome Outcome,
    JsonObject? Body,
    TimeSpan? RetryAfter,
    string Detail,
    DateTimeOffset? CapturedAt = null)
{
    /// <summary>
    /// The <see cref="PeerUsageOutcome.NotHeld"/> detail a side gives only when
    /// its live pair is another account's and no owner record there still names
    /// <paramref name="email"/>: that side released the account, so the leader
    /// may drop its holder record for it. Every other <c>NotHeld</c> detail
    /// leaves the record standing.
    /// </summary>
    public static string NotOwnedDetail(AccountEmail email) => "this side's live pair is not " + email.Value + "'s and this side released it";
}

/// <summary>
/// The other side of this machine, as the leader's coordinator talks to it:
/// one dashboard read, the two-call export gate of design 9.2, and the stop
/// request the leader's own stop sends first. Every method
/// answers a failure rather than throwing, because an unreachable side is an
/// ordinary state — the distro may be off — and never a fault.
/// </summary>
public interface IPeerRotationInstance
{
    /// <summary>Which side this is, and the base address a failure message names.</summary>
    SideName Side { get; }

    /// <summary>L1: is that side online, and what does it hold?</summary>
    Task<Result<PeerDashboard, string>> ReadDashboardAsync(CancellationToken cancellationToken);

    /// <summary>L3a: F1 to F4, stopping at the export.</summary>
    Task<Result<ImportAnswer, string>> ImportAsync(ImportRequest request, CancellationToken cancellationToken);

    /// <summary>L3c: F5 to F8, and only after the leader's native read has passed.</summary>
    Task<Result<ImportResult, string>> CommitImportAsync(AccountEmail email, CancellationToken cancellationToken);

    /// <summary>The gate's refusal path: unwind the import and leave that side's live pair where it is.</summary>
    Task<Result<Unit, string>> AbortImportAsync(AccountEmail email, CancellationToken cancellationToken);

    /// <summary>The leader's crash table: what happened to this account's import, from the files.</summary>
    Task<Result<ImportStatus, string>> ImportStatusAsync(AccountEmail email, CancellationToken cancellationToken);

    /// <summary>
    /// Asks that side to stop through its own shutdown route. The failure is
    /// that side's refusal (a switch or import in flight there) and nothing
    /// else. A side that does not answer, or answers anything but a refusal,
    /// is a success whose sentence says it did not stop: there is nothing to
    /// drain there, so the caller may stop.
    /// </summary>
    Task<Result<string, string>> ShutdownAsync(CancellationToken cancellationToken);

    /// <summary>A release of a dead login: remove that side's logged-out live file and forget the account.</summary>
    Task<Result<LogOutAnswer, string>> LogOutAsync(AccountEmail email, CancellationToken cancellationToken);

    /// <summary>
    /// One usage read of <paramref name="email"/>, made by that side with its
    /// own live access token, because the leader does not hold that pair. That
    /// side never refreshes a token for it. <paramref name="expected"/> is the
    /// fingerprint the leader's holder record names; that side also accepts its
    /// own record of the owner, since its CLI rotates the pair after a hand-off.
    /// The failure is an unreachable side.
    /// </summary>
    Task<Result<PeerUsageRead, string>> ReadUsageAsync(AccountEmail email, RefreshTokenFingerprint? expected, CancellationToken cancellationToken);
}
