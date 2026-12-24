using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Fleet;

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
        List<FleetHolder> holders = [];
        MachineConfiguration localMachine = runtimeConfig?.Machine ?? configuration.Machine ?? MachineConfiguration.Default;
        string localId = localMachine.Id.Value;

        try
        {
            if ((await stateFile.ReadAccountBlockAsync(cancellationToken))?.Email is AccountEmail live)
            {
                holders.Add(new FleetHolder(live, localId, PeerV2ImportHandler.LocalSideName.Value, Online: true, IsLocal: true));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            LogLocalReadFailed(logger, exception.GetType().Name);
        }

        if (localPeers is not null)
        {
            foreach (Peer side in localPeers.All)
            {
                Result<Core.Peers.PeerDashboard, string> sideDash = await side.Instance.ReadDashboardAsync(cancellationToken);
                if (sideDash.IsSuccess && sideDash.Value.LiveAccount is AccountEmail sideLive)
                {
                    holders.Add(new FleetHolder(sideLive, localId, side.Side.Value, Online: true, IsLocal: true));
                }
            }
        }

        if (remotePeers is not null && peerTelemetry is not null)
        {
            foreach (RemotePeerConfiguration peer in remotePeers.All)
            {
                if (peer.Paused)
                {
                    continue;
                }

                PeerTelemetrySnapshot? telemetry = peerTelemetry.TryGet(peer.Machine);
                if (telemetry is not { Online: true })
                {
                    continue;
                }

                foreach (PeerSideTelemetry side in telemetry.Sides)
                {
                    if (side.Online
                        && !string.IsNullOrWhiteSpace(side.LiveAccount)
                        && AccountEmail.Parse(side.LiveAccount) is { IsSuccess: true } parsed)
                    {
                        holders.Add(new FleetHolder(parsed.Value, peer.Machine.Value, side.Side, Online: true, IsLocal: false));
                    }
                }
            }
        }

        return holders;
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
