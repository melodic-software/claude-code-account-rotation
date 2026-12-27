using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed partial class WslSwitch
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "the {Side} side names {Named} as live, but its pair {Fingerprint} is the one this store handed it for {Holder}, which is taken as live there")]
    private partial void LogSideNameStale(string side, string named, string holder, string fingerprint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the {Side} side names {Named} as live, but that account's slot here still holds a parked pair and the side's pair {Fingerprint} matches no holder record; nothing can say which account would leave")]
    private partial void LogSideLiveAccountAmbiguous(string side, string named, string fingerprint);

    [LoggerMessage(Level = LogLevel.Information, Message = "claimed {Incoming} for {Side}; {Outgoing} is expected back")]
    private partial void LogClaimed(string side, string incoming, string outgoing);

    [LoggerMessage(Level = LogLevel.Information, Message = "the export gate passed: the exported pair reads {Fingerprint} natively on this volume ({Side})")]
    private partial void LogGatePassed(string side, string fingerprint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the export gate refused the switch of {Incoming} to {Side}: {Reason}; nothing was swapped")]
    private partial void LogGateRefused(string side, string incoming, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "switched {Side} to {Incoming}; {Outgoing} parked back into the store")]
    private partial void LogSwitched(string side, string incoming, string outgoing);

    [LoggerMessage(Level = LogLevel.Information, Message = "the claim of {Incoming} for {Side} was taken back; the slot holds its pair again")]
    private partial void LogUnclaimed(string side, string incoming);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the hand-off of {Incoming} to {Side} is waiting: {Reason}; the claim stands until that side answers")]
    private partial void LogHandOffStalled(string side, string incoming, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the commit of {Incoming} to {Side} did not answer ({Reason}); asking what happened rather than unclaiming")]
    private partial void LogCommitFailed(string side, string incoming, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Side} reports {Incoming} not imported: {Detail}")]
    private partial void LogNotImported(string side, string incoming, string detail);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Side} did not log out {Account}: {Detail}; its holder record stays")]
    private partial void LogNotLoggedOut(string side, string account, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Side} refused the abort of {Incoming} ({Reason}); the swap may have run, so nothing is unclaimed")]
    private partial void LogAbortRefused(string side, string incoming, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "the slot for {Outgoing} already holds the pair this hand-off was parking; only the journal was left to finish")]
    private partial void LogParkAlreadyDone(string outgoing);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the export for {Outgoing} could not be parked: {Reason}; it stays in the mailbox")]
    private partial void LogParkRefused(string outgoing, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the {Side} side is not answering: {Reason}")]
    private partial void LogSideUnreachable(string side, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the {Side} side is incompatible and was sent no import: {Reason}")]
    private partial void LogIncompatible(string side, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the {Side} side exported {Answered} where this hand-off planned to park {Planned}; the switch is refused rather than parking one account's pair in another's slot")]
    private partial void LogOutgoingChanged(string side, string planned, string answered);

    [LoggerMessage(Level = LogLevel.Information, Message = "an export for {Account} was in the mailbox with no journal; it is parked back in its slot")]
    private partial void LogOrphanParked(string account);

    [LoggerMessage(Level = LogLevel.Information, Message = "a claim of {Account} was in the mailbox with no journal and that side says it never imported it; it is back in its slot")]
    private partial void LogOrphanUnclaimed(string account);

    [LoggerMessage(Level = LogLevel.Information, Message = "switch of {Side} to {Target} refused: {Refusal}")]
    private partial void LogRefused(string side, string target, SwitchRefusal refusal);

    [LoggerMessage(Level = LogLevel.Information, Message = "release of the {Side} side refused: {Refusal}")]
    private partial void LogReleaseRefused(string side, SwitchRefusal refusal);

    [LoggerMessage(Level = LogLevel.Warning, Message = "a superseded family of {Outgoing} came back from {Side} and was quarantined at {Destination}; it is never promoted and never deleted")]
    private partial void LogFamilyQuarantined(string side, string outgoing, string destination);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Side} is live on {Outgoing} with a pair this store never handed out, and the pair parked here ({FamilyFingerprint}) is a login the token endpoint refused; it was quarantined at {Destination} and the pair on {Side} is parked in its place")]
    private partial void LogDeadLoginSetAside(string side, string outgoing, string familyFingerprint, string destination);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Side} is live on {Outgoing} and the dead login parked here ({FamilyFingerprint}) could not be quarantined: {Reason}")]
    private partial void LogDeadLoginNotSetAside(string side, string outgoing, string familyFingerprint, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "the superseded family of {Outgoing} is already quarantined at {Destination}; only the journal was left to finish")]
    private partial void LogQuarantineAlreadyDone(string outgoing, string destination);

    [LoggerMessage(Level = LogLevel.Information, Message = "the hand-off of {Incoming} to {Side} was cancelled by the operator: {Detail}")]
    private partial void LogCancelled(string side, string incoming, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "cancel refused for {Incoming}: the {Side} side did not answer ({Reason}); the claim stands")]
    private partial void LogCancelRefused(string side, string incoming, string reason);
}
