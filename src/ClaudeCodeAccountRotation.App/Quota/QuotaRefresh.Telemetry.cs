using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Routing;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Quota;

internal sealed partial class QuotaRefresh
{
    private CiSpareRules SpareRules => CiSpareRules.From(_fleetRuntimeConfig?.CiAutomation ?? new CiAutomationOptions());

    private async Task NotifySnapshotObservedAsync(AccountEmail account, UsageSnapshot snapshot)
    {
        if (_attribution is not null)
        {
            Roster roster = await _rosterFile.ReadAsync(CancellationToken.None);
            await _attribution.RecordUsageSnapshotAsync(account, snapshot, roster, CancellationToken.None);
        }

        if (_eventBus is not null)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (BurnOrderPlanner.IsBurnNow(snapshot.Limits, now, SpareRules.Burn))
            {
                _ = _eventBus.Publish(AppEventTypes.BurnNow, new JsonObject
                {
                    ["account"] = account.Value,
                });
            }

            _ = _eventBus.Publish(AppEventTypes.QuotaUpdated, new JsonObject
            {
                ["account"] = account.Value,
            });
        }
    }

    private void RecordOutcomeTelemetry(AccountEmail account, RefreshOutcome outcome)
    {
        _telemetry?.RecordRefreshOutcome(outcome);
        if (_eventBus is not null && outcome.Kind is RefreshOutcomeKind.LoginDead or RefreshOutcomeKind.TokenRefreshFailed or RefreshOutcomeKind.ReadFailed or RefreshOutcomeKind.RateLimited)
        {
            _ = _eventBus.Publish(AppEventTypes.RefreshFailed, new JsonObject
            {
                ["account"] = account.Value,
                ["reason"] = RefreshFailureReasons.ToWireCode(outcome.EffectiveFailureReason) ?? outcome.Kind.ToString(),
                ["message"] = outcome.Message,
            });
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "the live account {Account} was not read: a credential change held the gate past the pass's wait")]
    private partial void LogLiveRepairBusy(string account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the live account was not read: the check of its identity failed ({Failure})")]
    private partial void LogLiveRepairFailed(string failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the refresh pass could not be built ({Failure})")]
    private partial void LogPassFailed(string failure);

    [LoggerMessage(Level = LogLevel.Debug, Message = "the refresh pass could not be built")]
    private partial void LogPassFailedDetail(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the refresh of {Account} failed unexpectedly ({Failure})")]
    private partial void LogTurnFailed(string account, string failure);

    [LoggerMessage(Level = LogLevel.Debug, Message = "the refresh of {Account} failed unexpectedly")]
    private partial void LogTurnFailedDetail(string account, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "rotated the credential pair for {Folder} ({Previous} to {Rotated})")]
    private partial void LogRotated(string folder, string previous, string rotated);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the write-back for {Folder} was refused by the store: {Reason}")]
    private partial void LogWriteBackRefused(string folder, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "write-back attempt {Attempt} for {Folder} failed ({Failure})")]
    private partial void LogWriteBackRetried(string folder, int attempt, string failure);

    [LoggerMessage(Level = LogLevel.Debug, Message = "write-back attempt {Attempt} for {Folder} failed")]
    private partial void LogWriteBackRetriedDetail(string folder, int attempt, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the write-back for {Folder} failed unexpectedly and the rotated pair is being stranded ({Failure})")]
    private partial void LogWriteBackFailed(string folder, string failure);

    [LoggerMessage(Level = LogLevel.Debug, Message = "the write-back for {Folder} failed unexpectedly")]
    private partial void LogWriteBackFailedDetail(string folder, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "the rotated credential pair for {Folder} is lost (replacing {Previous}, rotated to {Rotated}); log that account in again")]
    private partial void LogLost(string folder, string previous, string rotated);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the token refresh for {Folder} failed ({Kind}): {Detail}")]
    private partial void LogTokenRefreshFailed(string folder, string kind, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the token refresh of {Account} in {Folder} was refused without invalid_grant: {Detail} ({Count} of {Limit} in a row before the login is treated as dead)")]
    private partial void LogRefreshBadRequest(string account, string folder, string detail, int count, int limit);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the login of {Account} in {Folder} is treated as dead after {Count} unexplained 400s in a row; its pair is tried again in {Hours} h unless it is logged in again first")]
    private partial void LogLoginPresumedDead(string account, string folder, int count, int hours);

    [LoggerMessage(Level = LogLevel.Information, Message = "the paused login of {Account} was retried before a switch and its refresh succeeded")]
    private partial void LogPausedRetrySucceeded(string account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the paused login of {Account} could not be retried before a switch: {Reason}")]
    private partial void LogPausedRetryNotSent(string account, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the login of {Account} in {Folder} is dead: {Detail}; no refresh is sent for it until it is logged in again")]
    private partial void LogLoginRejected(string account, string folder, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the token host is rate limiting; no refresh for {Seconds} s")]
    private partial void LogTokenHostRateLimited(int seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the usage host is rate limiting {Account}; no read for {Seconds} s")]
    private partial void LogRateLimited(string account, int seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the usage read for {Account} failed ({Kind}): {Detail}")]
    private partial void LogReadFailed(string account, string kind, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the usage response for {Account} did not parse: {Reason}")]
    private partial void LogReadUnparsable(string account, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the usage read of {Account} through {Side} could not be made: {Reason}")]
    private partial void LogRemoteUnreachable(string account, string side, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Side} did not read {Account}: {Reason}")]
    private partial void LogRemoteNotHeld(string account, string side, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "holder record for {Account} dropped: {Side} released it and is live on {Replacement}, so no family of it is left; log it in again")]
    private partial void LogReplacedHolderDropped(string account, string side, string replacement);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Side} is live on a second token family of {Account} ({Fingerprint}) made by its own CLI login; a switch of that side quarantines it")]
    private partial void LogSecondFamilyRecorded(string account, string side, string fingerprint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the parked pair of {Account} could not be read, so the login on {Side} was not recorded as a second family")]
    private partial void LogSecondFamilyNotRecorded(string account, string side, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "could not advance CI lane attribution watermarks after role change ({Failure})")]
    private partial void LogAttributionTransitionFailed(string failure);
}
