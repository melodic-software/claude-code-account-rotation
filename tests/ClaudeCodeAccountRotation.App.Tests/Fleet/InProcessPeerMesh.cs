using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace ClaudeCodeAccountRotation.App.Tests.Fleet;

internal sealed record MeshPairing(PeerScope Scope = PeerScope.FullOperator, bool Paused = false);

internal sealed record MeshSide(MeshPairing? Pairing = null, Action<IServiceCollection>? Overrides = null);

internal sealed class InProcessPeerMesh : IAsyncDisposable
{
    public static readonly MachineId DesktopId = MachineId.Parse("desktop-01").Value;
    public static readonly MachineId LaptopId = MachineId.Parse("laptop-01").Value;

    private static readonly (MachineId Id, string Label) _desktopMachine = (DesktopId, "Desktop");
    private static readonly (MachineId Id, string Label) _laptopMachine = (LaptopId, "Laptop");

    private readonly PeerKeyMaterial _desktopKeys;
    private readonly PeerKeyMaterial _laptopKeys;
    private readonly Lock _clientsLock = new();
    private readonly Dictionary<AppFactory, HttpClient> _peerClients = [];

    private InProcessPeerMesh(
        AppFactory desktop,
        AppFactory laptop,
        PeerKeyMaterial desktopKeys,
        PeerKeyMaterial laptopKeys)
    {
        Desktop = desktop;
        Laptop = laptop;
        _desktopKeys = desktopKeys;
        _laptopKeys = laptopKeys;
    }

    public AppFactory Desktop { get; }

    public AppFactory Laptop { get; }

    public bool Disconnected { get; set; }

    public TimeSpan? SimulatedDelay { get; set; }

    public Func<MachineId, string, bool>? DropOperation { get; set; }

    public Func<MachineId, string, CancellationToken, Task>? BeforeOperationAsync { get; set; }

    public Func<MachineId, string, PeerTransportResponse?>? InterceptOperation { get; set; }

    public ConcurrentQueue<(MachineId From, MachineId To, string Operation, byte[] Payload)> SentRequests { get; } = new();

    public static SideName LocalSide => PeerV2ImportHandler.LocalSideName;

    public static InProcessPeerMesh Create(
        MeshSide? desktop = null,
        MeshSide? laptop = null,
        TimeSpan? syncTimeoutOverride = null,
        AppFactory? desktopFactory = null,
        AppFactory? laptopFactory = null)
    {
        AppFactory desktopHost = desktopFactory ?? new AppFactory();
        AppFactory laptopHost = laptopFactory ?? new AppFactory();
        PeerKeyMaterial desktopKeys = PeerKeyStore.LoadOrCreate(desktopHost.AppData).Value;
        PeerKeyMaterial laptopKeys = PeerKeyStore.LoadOrCreate(laptopHost.AppData).Value;
        InProcessPeerMesh mesh = new(desktopHost, laptopHost, desktopKeys, laptopKeys);

        ConfigurePeerConfig(
            desktopHost,
            _desktopMachine,
            _laptopMachine,
            laptopKeys.PublicBundle.ToPinnedString(),
            desktop?.Pairing ?? new MeshPairing());

        ConfigurePeerConfig(
            laptopHost,
            _laptopMachine,
            _desktopMachine,
            desktopKeys.PublicBundle.ToPinnedString(),
            laptop?.Pairing ?? new MeshPairing());

        Action<IServiceCollection>? desktopFactoryOverrides = desktopHost.Overrides;
        desktopHost.Overrides = services =>
        {
            desktopFactoryOverrides?.Invoke(services);
            services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(provider =>
                mesh.CreateTransport(DesktopId, laptopHost, provider, syncTimeoutOverride)));
            desktop?.Overrides?.Invoke(services);
        };

        Action<IServiceCollection>? laptopFactoryOverrides = laptopHost.Overrides;
        laptopHost.Overrides = services =>
        {
            laptopFactoryOverrides?.Invoke(services);
            services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(provider =>
                mesh.CreateTransport(LaptopId, desktopHost, provider, syncTimeoutOverride)));
            laptop?.Overrides?.Invoke(services);
        };

        AppFactory.PrepareEndpoints(desktopHost.Services);
        AppFactory.PrepareEndpoints(laptopHost.Services);
        return mesh;
    }

    public void AdvanceClocks(TimeSpan delta)
    {
        Desktop.Clock.Advance(delta);
        Laptop.Clock.Advance(delta);
    }

    public async ValueTask DisposeAsync()
    {
        Disconnected = true;
        await StopPeerWorkersAsync(Desktop);
        await StopPeerWorkersAsync(Laptop);

        List<HttpClient> clients;
        lock (_clientsLock)
        {
            clients = [.. _peerClients.Values];
            _peerClients.Clear();
        }

        foreach (HttpClient client in clients)
        {
            client.Dispose();
        }

        await Desktop.DisposeAsync();
        await Laptop.DisposeAsync();
        _desktopKeys.Dispose();
        _laptopKeys.Dispose();
    }

    internal static async Task StopPeerWorkersAsync(AppFactory factory)
    {
        foreach (IHostedService service in factory.Services.GetServices<IHostedService>())
        {
            if (service is PeerSyncWorker worker)
            {
                await worker.StopAsync(CancellationToken.None);
            }
        }
    }

    private MeshControllingTransport CreateTransport(
        MachineId sender,
        AppFactory remoteHost,
        IServiceProvider provider,
        TimeSpan? syncTimeoutOverride)
    {
        var inner = new DirectMeshHttpsTransport(
            provider.GetRequiredService<IPeerCrypto>(),
            _ => GetOrCreatePeerClient(remoteHost),
            provider.GetRequiredService<RemotePeerRegistry>(),
            provider.GetRequiredService<TimeProvider>())
        {
            SyncTimeoutOverride = syncTimeoutOverride ?? DirectMeshHttpsTransport.SyncProbeTimeout,
        };

        return new MeshControllingTransport(sender, this, inner, provider.GetRequiredService<IPeerCrypto>());
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "HttpClient takes ownership of DelayingHandler via disposeHandler: true and InProcessPeerMesh disposes all cached HttpClients in DisposeAsync.")]
    private HttpClient GetOrCreatePeerClient(AppFactory target)
    {
        lock (_clientsLock)
        {
            if (_peerClients.TryGetValue(target, out HttpClient? existing))
            {
                return existing;
            }

            HttpMessageHandler handler = new DelayingHandler(this, target.Server.CreateHandler());
            HttpClient client = new(handler, disposeHandler: true);
            _peerClients[target] = client;
            return client;
        }
    }

    private static void ConfigurePeerConfig(
        AppFactory factory,
        (MachineId Id, string Label) self,
        (MachineId Id, string Label) peer,
        string peerPinnedKey,
        MeshPairing pairing)
    {
        factory.EditConfiguration(raw =>
        {
            raw["machine"] = new JsonObject
            {
                ["id"] = self.Id.Value,
                ["label"] = self.Label,
                ["role"] = "peer",
                ["syncPaused"] = false,
            };
            raw["remotePeers"] = new JsonArray(new JsonObject
            {
                ["machine"] = peer.Id.Value,
                ["label"] = peer.Label,
                ["transport"] = "directMesh",
                ["baseUrl"] = "https://100.64.0.10:48215",
                ["pinnedPublicKey"] = peerPinnedKey,
                ["scope"] = pairing.Scope switch
                {
                    PeerScope.FullOperator => "fullOperator",
                    PeerScope.ReadOnlyTelemetry => "readOnlyTelemetry",
                    PeerScope.SingleSlotLeased => "singleSlotLeased",
                    _ => "localWsl",
                },
                ["sides"] = new JsonArray(LocalSide.Value, SideName.Wsl.Value),
                ["paused"] = pairing.Paused,
            });
        });
    }

    private sealed class MeshControllingTransport(
        MachineId sender,
        InProcessPeerMesh mesh,
        DirectMeshHttpsTransport inner,
        IPeerCrypto crypto) : IPeerTransport
    {
        public IPeerCrypto Crypto { get; } = crypto;

        public PeerTransportKind Kind => PeerTransportKind.DirectMesh;

        public async Task<Core.Result<PeerTransportResponse, string>> SendAsync(
            PeerTransportRequest request,
            CancellationToken cancellationToken)
        {
            mesh.SentRequests.Enqueue((sender, request.Target.Machine, request.Operation, request.Payload.ToArray()));
            if (mesh.BeforeOperationAsync is { } beforeOperation)
            {
                await beforeOperation(sender, request.Operation, cancellationToken);
            }

            if (mesh.Disconnected)
            {
                return Core.Result<PeerTransportResponse, string>.Failure("simulated network disconnect");
            }

            if (mesh.DropOperation?.Invoke(sender, request.Operation) == true)
            {
                return Core.Result<PeerTransportResponse, string>.Failure("simulated dropped operation: " + request.Operation);
            }

            if (mesh.InterceptOperation?.Invoke(sender, request.Operation) is PeerTransportResponse intercepted)
            {
                return Core.Result<PeerTransportResponse, string>.Success(intercepted);
            }

            return await inner.SendAsync(request, cancellationToken);
        }

        public Task<Core.Result<Core.Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken) =>
            mesh.Disconnected
                ? Task.FromResult(Core.Result<Core.Unit, string>.Failure("simulated network disconnect"))
                : inner.ProbeAsync(target, cancellationToken);
    }

    private sealed class DelayingHandler(InProcessPeerMesh mesh, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (mesh.SimulatedDelay is TimeSpan delay && delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken);
            }

            var rewritten = new UriBuilder(request.RequestUri!)
            {
                Scheme = Uri.UriSchemeHttp,
                Host = "localhost",
                Port = 80,
            };
            request.RequestUri = rewritten.Uri;
            return await base.SendAsync(request, cancellationToken);
        }
    }
}
