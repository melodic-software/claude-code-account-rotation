using System.Diagnostics.CodeAnalysis;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Adapters.Platform;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Hosting;

internal static partial class AppComposition
{
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Ownership of PeerKeyMaterial is transferred to the DI container via AddSingleton factory registration.")]
    private static Result<PeerKeyMaterial, string> ComposeRemotePeerServices(
        IServiceCollection services,
        ClaudeCodeAccountRotationConfiguration configuration,
        string fullConfigPath)
    {
        bool fleetMode = configuration.RemotePeers is { Count: > 0 }
            || configuration.Machine is { Role: not Core.Fleet.MachineRole.Standalone };
        Result<PeerKeyMaterial, string> loadedKeys = PeerKeyStore.LoadOrCreate(configuration.AppDataDirectory);
        PeerKeyMaterial ownedKeys;
        if (loadedKeys.IsFailure)
        {
            if (fleetMode)
            {
                return Result<PeerKeyMaterial, string>.Failure(
                    "peer identity key could not be loaded (" + PeerKeyStore.KeyPath(configuration.AppDataDirectory) + "): " + loadedKeys.Error);
            }

            ownedKeys = PeerKeyMaterial.Generate();
        }
        else
        {
            ownedKeys = loadedKeys.Value;
        }

        services.AddSingleton(_ => ownedKeys);
        services.AddSingleton(new FleetRuntimeConfig(configuration, fullConfigPath));

        RemotePeerRegistry remoteRegistry = new(configuration.RemotePeers);
        services.AddSingleton(remoteRegistry);
        services.AddSingleton<IPeerCrypto>(static provider => new EcdsaEcdhPeerCrypto(
            provider.GetRequiredService<PeerKeyMaterial>(),
            provider.GetRequiredService<RemotePeerRegistry>()));
        services.AddSingleton<PeerNonceReplayCache>();
        services.AddSingleton<PeerRequestAuthenticator>();
        services.AddSingleton<RemotePeerHttpClientPool>();
        services.AddSingleton<IPeerTransport>(static provider =>
        {
            RemotePeerHttpClientPool pool = provider.GetRequiredService<RemotePeerHttpClientPool>();
            return DirectMeshHttpsTransport.WithTimeoutProfiles(
                provider.GetRequiredService<IPeerCrypto>(),
                (peer, profile) => pool.TryGetClient(peer, profile),
                provider.GetRequiredService<RemotePeerRegistry>(),
                provider.GetRequiredService<TimeProvider>());
        });

        services.AddSingleton(static provider => new PeerV2ImportStorage(
            provider.GetRequiredService<SwitchOptions>(),
            provider.GetRequiredService<ClaudeStateFile>(),
            provider.GetRequiredService<CredentialMutationGate>(),
            provider.GetRequiredService<PeerRegistry>())
        {
            PolicyReader = provider.GetRequiredService<ManagedLoginPolicyReader>(),
            Logins = provider.GetRequiredService<ILoginSessionRunner>(),
            Logger = provider.GetRequiredService<ILogger<PeerV2ImportHandler>>(),
        });
        services.AddSingleton<PeerV2ImportHandler>();
        services.AddSingleton(static provider => new RemotePeerSwitchStorage(
            provider.GetRequiredService<FileSystemCredentialPairStore>(),
            provider.GetRequiredService<ProfileFolderStore>(),
            provider.GetRequiredService<RemoteSwitchJournal>(),
            provider.GetRequiredService<CredentialMutationGate>(),
            provider.GetRequiredService<SwitchOptions>())
        {
            Logins = provider.GetRequiredService<ILoginSessionRunner>(),
            Recovery = provider.GetRequiredService<RecoveryFiles>(),
            Quota = provider.GetRequiredService<QuotaState>(),
        });
        services.AddSingleton<RemotePeerSwitch>();
        services.AddSingleton(new PeerTelemetryCache(configuration.AppDataDirectory));
        services.AddSingleton(new PeerSyncCursorStore(configuration.AppDataDirectory));
        services.AddSingleton(static provider => new PeerLocalTelemetrySources(
            provider.GetRequiredService<ClaudeStateFile>(),
            provider.GetRequiredService<ICredentialPairStore>(),
            provider.GetRequiredService<ProfileFolderStore>(),
            provider.GetRequiredService<SessionFamilyStore>(),
            provider.GetRequiredService<SharedStoreSlots>(),
            provider.GetRequiredService<PeerRegistry>(),
            provider.GetRequiredService<SwitchOptions>(),
            provider.GetRequiredService<ApiKeyAutoRotationStateFile>(),
            provider.GetRequiredService<RecoveryFiles>(),
            provider.GetRequiredService<ILoginSessionRunner>())
        {
            Gate = provider.GetRequiredService<CredentialMutationGate>(),
            RemoteJournal = provider.GetRequiredService<RemoteSwitchJournal>(),
        });
        services.AddSingleton<PeerMesh>();
        services.AddSingleton<PeerSyncStores>();
        services.AddSingleton<PeerSyncService>();
        services.AddSingleton<PeerSyncDelay>(static (interval, cancellationToken) => Task.Delay(interval, cancellationToken));
        services.AddHostedService<PeerSyncWorker>();
        services.AddSingleton<HandoffChannel>();
        services.AddSingleton<ParkedFamilyHandoffService>();
        services.AddSingleton<FleetCiDelegationService>();

        services.AddSingleton(static provider => new PeerDrainCoordinator(
            provider.GetRequiredService<CredentialMutationGate>(),
            async ct => await ShutdownEndpoints.LeaderJournalOpenAsync(provider, ct)
                || provider.GetRequiredService<PeerV2ImportHandler>().HasPendingWork,
            provider.GetRequiredService<AssignJobs>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<IHostApplicationLifetime>()));
        return Result<PeerKeyMaterial, string>.Success(ownedKeys);
    }
}
