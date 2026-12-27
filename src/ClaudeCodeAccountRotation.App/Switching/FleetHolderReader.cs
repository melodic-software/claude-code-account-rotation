using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Routing;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed partial class FleetHolderReader(
    ClaudeCodeAccountRotationConfiguration configuration,
    ClaudeStateFile stateFile,
    ILogger<FleetHolderReader> logger,
    FleetRuntimeConfig? runtimeConfig = null,
    PeerRegistry? localPeers = null,
    RemotePeerRegistry? remotePeers = null,
    PeerTelemetryCache? peerTelemetry = null)
{
    public async Task<IReadOnlyList<FleetHolder>> ReadActiveHoldersAsync(CancellationToken cancellationToken)
    {
        MachineConfiguration localMachine = runtimeConfig?.Machine ?? configuration.Machine ?? MachineConfiguration.Default;
        string localId = localMachine.Id.Value;
        List<FleetHolder> holders = [];
        if (await ReadLocalLiveAsync(cancellationToken) is AccountEmail live)
        {
            holders.Add(new FleetHolder(live, localId, PeerV2ImportHandler.LocalSideName.Value, Online: true, IsLocal: true));
        }

        foreach (Peer side in localPeers?.All ?? [])
        {
            Result<Core.Peers.PeerDashboard, string> dashboard = await side.Instance.ReadDashboardAsync(cancellationToken);
            if (dashboard.IsSuccess && dashboard.Value.LiveAccount is AccountEmail sideLive)
            {
                holders.Add(new FleetHolder(sideLive, localId, side.Side.Value, Online: true, IsLocal: true));
            }
        }

        if (remotePeers is not null && peerTelemetry is not null)
        {
            holders.AddRange(remotePeers.All
                .Where(static peer => !peer.Paused)
                .SelectMany(peer => HoldersOn(peer.Machine.Value, peerTelemetry.TryGet(peer.Machine))));
        }

        return holders;
    }

    private async Task<AccountEmail?> ReadLocalLiveAsync(CancellationToken cancellationToken)
    {
        try
        {
            return (await stateFile.ReadAccountBlockAsync(cancellationToken))?.Email;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            LogLocalReadFailed(logger, exception.GetType().Name);
            return null;
        }
    }

    private static IEnumerable<FleetHolder> HoldersOn(string machineId, PeerTelemetrySnapshot? telemetry)
    {
        if (telemetry is not { Online: true })
        {
            yield break;
        }

        foreach (PeerSideTelemetry side in telemetry.Sides)
        {
            if (side.Online
                && !string.IsNullOrWhiteSpace(side.LiveAccount)
                && AccountEmail.Parse(side.LiveAccount) is { IsSuccess: true } parsed)
            {
                yield return new FleetHolder(parsed.Value, machineId, side.Side, Online: true, IsLocal: false);
            }
        }
    }

    public static IReadOnlyList<string> DescribeHoldersFor(AccountEmail account, IReadOnlyList<FleetHolder> holders) =>
        [
            .. holders
                .Where(holder => holder.Online && holder.Account == account)
                .Select(static holder => holder.MachineId + "/" + holder.Side)
                .Distinct(StringComparer.OrdinalIgnoreCase),
        ];

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read local live account for fleet holder check ({ExceptionType})")]
    private static partial void LogLocalReadFailed(ILogger logger, string exceptionType);
}
