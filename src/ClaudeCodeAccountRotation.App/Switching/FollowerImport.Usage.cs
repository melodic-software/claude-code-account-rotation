using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed partial class FollowerImport
{
    public async Task<PeerUsageRead> ReadUsageAsync(
        AccountEmail email,
        RefreshTokenFingerprint? expected,
        IUsageEndpointClient usage,
        ILiveUsageReader? cli,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(usage);
        await ReconcileOnceAsync(cancellationToken);
        CredentialPair? live;
        bool tokenExpired;
        bool trackingExpiredRenewal = false;
        await _sync.WaitAsync(cancellationToken);
        try
        {
            if (_hold is not null || await _journal.ReadOpenAsync(cancellationToken) is not null)
            {
                return new PeerUsageRead(PeerUsageOutcome.NotHeld, null, null, "a hand-off is in flight on this side");
            }

            live = await _pairs.ReadLiveAsync(cancellationToken);
            if (live is null)
            {
                return new PeerUsageRead(PeerUsageOutcome.NotHeld, null, null, "this side holds no live pair");
            }

            if (await NotOwnedReasonAsync(email, live.Fingerprint, expected, cancellationToken) is string notOwned)
            {
                return new PeerUsageRead(PeerUsageOutcome.NotHeld, null, null, notOwned);
            }

            tokenExpired = live.AccessTokenExpiresAt <= _timeProvider.GetUtcNow();
            if (tokenExpired && cli is null)
            {
                return new PeerUsageRead(PeerUsageOutcome.SessionWillRefresh, null, null, "the live access token has expired");
            }

            if (tokenExpired)
            {
                _expiredCliReadsInProgress++;
                trackingExpiredRenewal = true;
            }
        }
        finally
        {
            _sync.Release();
        }

        Quota.LiveRead liveRead;
        try
        {
            liveRead = await Quota.LiveUsageRead.ReadAsync(
                cli,
                usage,
                live.AccessToken,
                email,
                async token => (await _stateFile.ReadAccountBlockAsync(token))?.Email,
                _logger,
                cancellationToken,
                allowEndpointFallback: !tokenExpired);
        }
        finally
        {
            if (trackingExpiredRenewal)
            {
                await EndExpiredCliReadAsync();
            }
        }

        Result<JsonDocument, UsageReadFailure> read = liveRead.Read;
        if (read.IsSuccess)
        {
            using JsonDocument body = read.Value;
            return JsonNode.Parse(body.RootElement.GetRawText()) is JsonObject answer
                ? new PeerUsageRead(PeerUsageOutcome.Read, answer, null, "read", liveRead.CapturedAt)
                : new PeerUsageRead(PeerUsageOutcome.Failed, null, null, "the usage endpoint answered something other than an object");
        }

        if (tokenExpired)
        {
            return new PeerUsageRead(PeerUsageOutcome.SessionWillRefresh, null, null, "the live access token has expired");
        }

        LogUsageReadFailed(email.Value, read.Error.Kind.ToString());
        return read.Error.Kind switch
        {
            UsageReadFailureKind.Unauthorized => new PeerUsageRead(PeerUsageOutcome.SessionWillRefresh, null, null, "the live access token was rejected"),
            UsageReadFailureKind.RateLimited => new PeerUsageRead(PeerUsageOutcome.RateLimited, null, read.Error.RetryAfter, "rate limited"),
            _ => new PeerUsageRead(PeerUsageOutcome.Failed, null, null, read.Error.Kind.ToString()),
        };
    }

    private async Task<string?> NotOwnedReasonAsync(
        AccountEmail email,
        RefreshTokenFingerprint live,
        RefreshTokenFingerprint? expected,
        CancellationToken cancellationToken)
    {
        OAuthAccountBlock? named = await _stateFile.ReadAccountBlockAsync(cancellationToken);
        var owner = LiveOwnerRecord.At(_liveOwnerPath, _timeProvider, _logger);
        bool owned = File.Exists(owner.Path)
            ? await owner.NamesOwnerAsync(email, live, named, cancellationToken)
            : live == expected && named?.Email == email;
        if (owned)
        {
            return null;
        }

        return await owner.ReleasedAsync(email, cancellationToken)
            ? PeerUsageRead.NotOwnedDetail(email)
            : "this side's owner record still names " + email.Value;
    }

    private async Task EndExpiredCliReadAsync()
    {
        try
        {
            await _sync.WaitAsync(CancellationToken.None);
        }
        catch (ObjectDisposedException exception)
        {
            _ = exception;
            return;
        }

        try
        {
            if (_expiredCliReadsInProgress > 0)
            {
                _expiredCliReadsInProgress--;
            }
        }
        finally
        {
            try
            {
                _sync.Release();
            }
            catch (ObjectDisposedException exception)
            {
                _ = exception;
            }
        }
    }
}
