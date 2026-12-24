using System.Text.Json;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Endpoints;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

internal static class RemoteNodes
{
    public static AppFactory Create(PeerKeyMaterial serverKeys, PeerKeyMaterial callerKeys, TimeSpan? commitBudget = null)
    {
        AppFactory server = new();
        server.ConfigureMachine(MachineId.Parse("laptop-01").Value, "Laptop", MachineRole.Edge);
        RemotePeerConfiguration caller = Caller(callerKeys, commitBudget);
        server.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(serverKeys));
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([caller])));
        };
        return server;
    }

    public static AppFactory CreateRelay(
        PeerKeyMaterial serverKeys,
        PeerKeyMaterial callerKeys,
        FollowerAppFactory child,
        SideEndpointTests.PeerLink link,
        TimeSpan? commitBudget = null)
    {
        AppFactory server = new(sharedStore: true, profilesRoot: child.Roots.Store, peerStorePath: child.Roots.Store);
        server.ConfigureMachine(MachineId.Parse("laptop-01").Value, "Laptop", MachineRole.Edge);
        HttpClient toChild = child.CreateDefaultClient(link);
        RemotePeerConfiguration caller = Caller(callerKeys, commitBudget);
        server.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(serverKeys));
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([caller])));
            services.Replace(ServiceDescriptor.Singleton(new PeerRegistry([new Peer(new HttpPeerRotationInstance(SideName.Wsl, toChild), null, child.Roots.Store)])));
        };
        return server;
    }

    public static async Task<PeerTransportResponse> SendAsync(
        DirectMeshHttpsTransport transport,
        AppFactory server,
        SideName side,
        string operation,
        object? body = null)
    {
        byte[] payload = body is null ? [] : JsonSerializer.SerializeToUtf8Bytes(body, PeerV2Protocol.JsonOptions);
        Result<PeerTransportResponse, string> sent = await transport.SendAsync(
            new PeerTransportRequest(new TargetId(MachineId.Parse("laptop-01").Value, side), operation, payload, server.Clock.GetUtcNow()),
            TestContext.Current.CancellationToken);
        sent.IsSuccess.ShouldBeTrue(sent.IsFailure ? sent.Error : null);
        return sent.Value;
    }

    private static RemotePeerConfiguration Caller(PeerKeyMaterial callerKeys, TimeSpan? commitBudget) =>
        new(
            MachineId.Parse("desktop-01").Value,
            "Desktop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://desktop.local/"), callerKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(
                PeerScope.SingleSlotLeased,
                [SideName.Windows, SideName.Wsl, PeerV2ImportHandler.LocalSideName],
                commitBudget ?? RemotePeerPolicy.DefaultCommitBudget));
}
