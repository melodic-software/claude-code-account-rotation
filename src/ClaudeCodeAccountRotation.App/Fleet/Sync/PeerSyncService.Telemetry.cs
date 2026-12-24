using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Fleet.Sync;

internal sealed partial class PeerSyncService
{
    public async Task<PeerTelemetrySnapshot> BuildLocalTelemetryAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset now = _clock.GetUtcNow();
        MachineConfiguration machine = _runtimeConfig.Machine;
        Roster roster = await _rosterFile.ReadAsync(cancellationToken);

        OAuthAccountBlock? stateBlock = await _localSources.StateFile.ReadAccountBlockAsync(cancellationToken);
        CredentialPair? livePair = await _localSources.Pairs.TryReadLiveAsync(cancellationToken);
        LiveOwnerRecord ownerRecord = new(_localSources.SwitchOptions.AppDataDirectory, _clock, NullLogger.Instance);
        LiveOwner? resolvedOwner = livePair is null
            ? null
            : await ownerRecord.ResolveAsync(livePair.Fingerprint, stateBlock, cancellationToken);
        AccountEmail? liveEmail = resolvedOwner?.Email ?? stateBlock?.Email;
        WindowsHold liveHold = await WindowsHoldResolver.ResolveAsync(
            stateBlock,
            livePair?.Fingerprint,
            _localSources.Profiles,
            ownerRecord,
            _localSources.Slots.LocalMachine,
            cancellationToken);

        List<ChildSideReading> childSides = await ReadChildSidesAsync(cancellationToken);
        SessionFamilySelector.PullContext context = new(
            new(_localSources.Pairs, _localSources.Recovery, _localSources.Logins, _quota, now),
            _localSources.SessionFamilies,
            LiveFingerprints(livePair, childSides));
        FamilyAccounts families = await ReadFamilyAccountsAsync(roster, liveHold, context, cancellationToken);
        string? localLogin = livePair is null ? null : liveEmail?.Value;
        IEnumerable<string> loggedIn = childSides
            .Select(static side => side.Telemetry.LiveAccount)
            .Prepend(localLogin)
            .OfType<string>()
            .Concat(families.LoggedIn)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        PeerApiKeyAutoRotationSummary autoRotation = new(
            _runtimeConfig.ApiKeyAutoRotationEnabled,
            _runtimeConfig.ApiKeyAutoRotationPollIntervalMinutes,
            _localSources.AutoRotationState.Snapshot.LastCheckedAt);

        return new PeerTelemetrySnapshot(
            machine.Id,
            _runtimeConfig.DashboardMachineLabel,
            Online: true,
            LastSeenAt: now,
            LastSyncedAt: now,
            LastSyncError: null,
            AppVersion: AppComposition.Version,
            Sides: [LocalSideTelemetry(liveEmail), .. childSides.Select(static side => side.Telemetry)],
            LoggedInAccounts: [.. loggedIn.Order(StringComparer.OrdinalIgnoreCase)],
            StoredSecretAccounts: StoredSecrets(roster),
            ApiKeyAutoRotation: autoRotation,
            ParkedPullableAccounts: [.. families.Pullable.Order(StringComparer.OrdinalIgnoreCase)]);
    }

    private sealed record ChildSideReading(PeerSideTelemetry Telemetry, RefreshTokenFingerprint? LiveFingerprint);

    private sealed record FamilyAccounts(IReadOnlySet<string> LoggedIn, IReadOnlySet<string> Pullable);

    private static PeerSideTelemetry LocalSideTelemetry(AccountEmail? liveEmail) => new(
        PeerV2ImportHandler.LocalSideName.Value,
        Online: true,
        LiveAccount: liveEmail?.Value,
        AppVersion: AppComposition.Version,
        Detail: HoldingDetail(liveEmail),
        CanRelease: false);

    private static string HoldingDetail(AccountEmail? liveAccount) =>
        liveAccount is null ? "online, holding nothing" : "online";

    private static HashSet<RefreshTokenFingerprint> LiveFingerprints(CredentialPair? livePair, List<ChildSideReading> childSides)
    {
        HashSet<RefreshTokenFingerprint> fingerprints = [.. childSides.Select(static side => side.LiveFingerprint).OfType<RefreshTokenFingerprint>()];
        if (livePair is not null)
        {
            fingerprints.Add(livePair.Fingerprint);
        }

        return fingerprints;
    }

    private async Task<List<ChildSideReading>> ReadChildSidesAsync(CancellationToken cancellationToken)
    {
        List<ChildSideReading> readings = [];
        foreach (Peer child in _localSources.LocalPeers.All)
        {
            using var childCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            childCts.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                Result<PeerDashboard, string> childView = await child.Instance.ReadDashboardAsync(childCts.Token);
                readings.Add(childView.IsSuccess
                    ? OnlineSide(child, childView.Value)
                    : OfflineSide(child, childView.Error));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                readings.Add(OfflineSide(child, "timed out"));
            }
        }

        return readings;
    }

    private static ChildSideReading OnlineSide(Peer child, PeerDashboard view) => new(
        new PeerSideTelemetry(
            child.Side.Value,
            Online: true,
            LiveAccount: view.LiveAccount?.Value,
            AppVersion: view.Version,
            Detail: HoldingDetail(view.LiveAccount),
            CanRelease: true),
        view.LiveFingerprint);

    private static ChildSideReading OfflineSide(Peer child, string reason) => new(
        new PeerSideTelemetry(
            child.Side.Value,
            Online: false,
            LiveAccount: null,
            AppVersion: null,
            Detail: "offline: " + reason,
            CanRelease: true),
        LiveFingerprint: null);

    private async Task<FamilyAccounts> ReadFamilyAccountsAsync(
        Roster roster,
        WindowsHold liveHold,
        SessionFamilySelector.PullContext context,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ParkedProfile> parkedProfiles = await _localSources.Profiles.ListAsync(cancellationToken);
        HashSet<AccountEmail> emails =
        [
            .. parkedProfiles.Select(static profile => profile.Email),
            .. roster.Entries.Select(static entry => entry.Email),
        ];
        HashSet<string> loggedIn = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> pullable = new(StringComparer.OrdinalIgnoreCase);
        foreach (AccountEmail email in emails)
        {
            string accountFolder = _localSources.Profiles.FolderPathFor(email);
            if (!Directory.Exists(accountFolder))
            {
                continue;
            }

            IReadOnlyList<SessionFamilySlotDetail> slots = await SessionFamilyStore.ReadSlotsAsync(
                email,
                accountFolder,
                liveHold,
                _localSources.Slots,
                cancellationToken);
            foreach (SessionFamilySlotDetail slot in slots)
            {
                if (slot.HasCredentials || slot.EffectiveState is SlotState.HeldHere or SlotState.HeldElsewhere)
                {
                    loggedIn.Add(email.Value);
                }

                if (await SessionFamilySelector.TryReadPullableAsync(email, slot, context, cancellationToken) is not null)
                {
                    pullable.Add(email.Value);
                }
            }
        }

        return new FamilyAccounts(loggedIn, pullable);
    }

    private static List<PeerStoredSecretSummary> StoredSecrets(Roster roster) =>
    [
        .. roster.Entries
            .OrderBy(static entry => entry.Email.Value, StringComparer.Ordinal)
            .Select(static entry => new PeerStoredSecretSummary(
                entry.Email.Value,
                entry.ConsoleApiKeySetOn is not null,
                entry.AdminKeySetOn is not null,
                entry.CiTokenStoredOn is not null))
            .Where(static summary => summary is { HasConsoleApiKey: true } or { HasAdminKey: true } or { HasCiToken: true }),
    ];
}
