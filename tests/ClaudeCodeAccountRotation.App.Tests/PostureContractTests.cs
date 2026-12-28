using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Http;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Accounts;
using ClaudeCodeAccountRotation.App.Tests.Fleet;
using ClaudeCodeAccountRotation.App.Tests.Quota;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Tests;

public sealed partial class PostureContractTests
{
    private static readonly string[] _disallowedInferencePaths =
    [
        "/v1/messages",
        "/v1/complete",
        "/v1/responses",
    ];

    private static readonly string[] _disallowedSpoofedUserAgents =
    [
        "claude-cli",
        "anthropic-typescript",
        "claude-code/",
    ];

    private static readonly Type[] _switchingServices =
    [
        typeof(LiveDirectorySwitch),
        typeof(WslSwitch),
        typeof(RemotePeerSwitch),
    ];

    private static readonly Type[] _secretMutationServices =
    [
        typeof(ICiSecretWriter),
        typeof(AssignJobs),
        typeof(ICiTokenSessionRunner),
    ];

    private static readonly Assembly[] _productionAssemblies = [typeof(AppComposition).Assembly, typeof(AccountEmail).Assembly];

    private static readonly Lazy<(string Relative, int Number, string Text)[]> _productionSource = new(ReadProductionSource);

    [Fact]
    public void EveryServiceThatTakesTheFleetHolderReaderRequiresIt()
    {
        ParameterInfo[] readers = [.. typeof(FleetHolderReader).Assembly.GetTypes()
            .SelectMany(static type => type.GetConstructors())
            .SelectMany(static constructor => constructor.GetParameters())
            .Where(static parameter => parameter.ParameterType == typeof(FleetHolderReader))];
        readers.ShouldNotBeEmpty();

        NullabilityInfoContext nullability = new();
        string[] optional = [.. readers
            .Where(parameter => parameter.HasDefaultValue
                || nullability.Create(parameter).ReadState != NullabilityState.NotNull)
            .Select(static parameter => parameter.Member.DeclaringType!.FullName!)
            .Order(StringComparer.Ordinal)];

        optional.ShouldBeEmpty(
            "these constructors accept a missing FleetHolderReader, so live holders go unchecked. "
            + "Make the parameter non-nullable and remove its default value; a null check does not fix it.");
    }

    [Fact]
    public void AnthropicEndpointsExposesOnlyDocumentedNonInferenceUrls()
    {
        FieldInfo[] urlFields = typeof(AnthropicEndpoints)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(static field => field.IsLiteral && field.FieldType == typeof(string) && field.Name.EndsWith("Url", StringComparison.Ordinal))
            .ToArray();

        string[] fieldNames = [.. urlFields.Select(static field => field.Name).Order(StringComparer.Ordinal)];
        fieldNames.ShouldBe(["AdminApiKeysUrl", "HomeUrl", "TokenUrl", "UsageUrl"]);

        foreach (FieldInfo field in urlFields)
        {
            string value = (string)field.GetRawConstantValue()!;
            foreach (string disallowed in _disallowedInferencePaths)
            {
                value.ShouldNotContain(disallowed, Case.Insensitive);
            }
        }
    }

    [Fact]
    public void ProductionSourceContainsNoUnauthorizedAnthropicUrlsOrModelInferenceEndpoints()
    {
        List<string> violations = [];
        foreach ((string relative, int number, string text) in _productionSource.Value)
        {
            string trimmed = text.TrimStart();
            if (trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            violations.AddRange(_disallowedInferencePaths
                .Where(disallowed => trimmed.Contains(disallowed, StringComparison.OrdinalIgnoreCase))
                .Select(disallowed => $"{relative}:{number} references disallowed model API path '{disallowed}'"));

            bool isEndpointRegistry = relative.EndsWith("/Adapters/Http/AnthropicEndpoints.cs", StringComparison.Ordinal);
            if (!isEndpointRegistry && AnthropicApiHostPattern().IsMatch(trimmed))
            {
                violations.Add($"{relative}:{number} hardcodes an Anthropic host outside AnthropicEndpoints.cs");
            }
        }

        violations.ShouldBeEmpty();
    }

    [Fact]
    public void ProductionSourceMovesCredentialsWithoutCallingFileCopy()
    {
        string[] violations = [.. _productionSource.Value
            .Where(static line => !line.Text.TrimStart().StartsWith("//", StringComparison.Ordinal)
                && FileCopyCallPattern().IsMatch(line.Text.TrimStart()))
            .Select(static line => $"{line.Relative}:{line.Number} calls File.Copy")];

        violations.ShouldBeEmpty();
    }

    [Fact]
    public void DefaultUserAgentIdentifiesToolHonestlyWithoutSpoofingCli()
    {
        string userAgent = AnthropicEndpoints.UserAgent(ConfigurationDefaults.ProductToken, "3.3.4+abc1234");
        userAgent.ShouldStartWith(ConfigurationDefaults.ProductToken + "/3.3.4 ");
        userAgent.ShouldContain(AnthropicEndpoints.HomeUrl);

        foreach (string spoof in _disallowedSpoofedUserAgents)
        {
            userAgent.ShouldNotContain(spoof, Case.Insensitive);
        }
    }

    [Fact]
    public void HostedServiceConstructorGraphsRespectSwitchAndSecretMutationBoundaries()
    {
        Type[] hostedServices = typeof(AppComposition).Assembly
            .GetTypes()
            .Where(static type => !type.IsAbstract && !type.IsInterface && typeof(IHostedService).IsAssignableFrom(type))
            .ToArray();

        hostedServices.ShouldNotBeEmpty();

        typeof(StartupReconciliation).IsAssignableTo(typeof(BackgroundService)).ShouldBeFalse();

        (Type From, Type To)[] edgesThatOnlyRepairStaleIdentity =
        [
            (typeof(IStaleIdentityRepair), typeof(LiveDirectorySwitch)),
        ];

        List<string> violations = [];
        foreach (Type hostedService in hostedServices)
        {
            Type[] allowedByReadmePosture;
            if (hostedService == typeof(StartupReconciliation))
            {
                allowedByReadmePosture = _switchingServices;
            }
            else if (hostedService == typeof(ApiKeyAutoRotationSchedule))
            {
                allowedByReadmePosture = [typeof(ICiSecretWriter), typeof(AssignJobs)];
            }
            else
            {
                allowedByReadmePosture = [];
            }
            Type[] forbidden = [.. _switchingServices.Concat(_secretMutationServices).Except(allowedByReadmePosture)];
            violations.AddRange(FindReachableServices(hostedService, forbidden, _productionAssemblies, edgesThatOnlyRepairStaleIdentity));
        }

        violations.ShouldBeEmpty();
    }

    [Fact]
    public async Task StartupEventHandlersLeaveLiveAccountsAndCiSecretsUntouchedByDefault()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using var factory = new AppFactory();
        ScriptedGhApiReader reader = new();
        reader.Respond("orgs/octo/actions/secrets/REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", new JsonObject { ["visibility"] = "all" });
        CiFailoverArrangement.InstallCiFakes(factory, reader, new InMemorySecretStore());
        AccountEmail hot = new("hot@example.com");
        AccountEmail spare = new("spare@example.com");
        await factory.MakeLiveAsync(hot.Value, token);
        await factory.ParkedProfileAsync(spare.Value, "refresh-spare", token);
        using HttpClient client = factory.CreateMutatingClient();
        await CiFailoverArrangement.AddAndStoreTokenAsync(client, spare.Value, SetupTokenScript.FakeToken('B', 60));
        DateTimeOffset now = factory.Clock.GetUtcNow();
        CiRole role = new("REVIEWS", CiSecretScope.Organization, "octo");
        await factory.Services.GetRequiredService<RosterFile>().UpdateAsync(roster => roster.With(
            new RosterEntry(hot).ClaimingToken(role, DateOnly.FromDateTime(now.UtcDateTime), now)), token);
        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(WeeklyUsage.WeeklySnapshot(hot, now, 99, now.AddDays(1)));
        quota.RecordSnapshot(WeeklyUsage.WeeklySnapshot(spare, now, 15, now.AddDays(2)));
        AppEventBus bus = factory.Services.GetRequiredService<AppEventBus>();
        Func<AppEvent, CancellationToken, Task>[] expected =
        [
            factory.Services.GetRequiredService<LocalAutoRotator>().HandleAsync,
            factory.Services.GetRequiredService<CiFailoverRunner>().HandleAsync,
        ];
        bus.SnapshotHandlers().ShouldBe(expected);
        TaskCompletionSource dispatched = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.RegisterHandler((evt, _) =>
        {
            if (evt.Type == AppEventTypes.PeerSynced)
            {
                dispatched.TrySetResult();
            }

            return Task.CompletedTask;
        });

        bus.Publish(AppEventTypes.QuotaUpdated, new JsonObject { ["account"] = hot.Value });
        bus.Publish(AppEventTypes.QuotaMerged, new JsonObject { ["account"] = hot.Value });
        bus.Publish(AppEventTypes.PeerSynced, new JsonObject { ["machineId"] = "laptop" });
        await dispatched.Task.WaitAsync(TimeSpan.FromSeconds(10), token);

        bus.Recent().ShouldContain(evt => evt.Type == AppEventTypes.CiThresholdHit);
        bus.Recent().ShouldNotContain(evt => evt.Type == AppEventTypes.AccountSwitched || evt.Type == AppEventTypes.CiRotated
            || evt.Type == AppEventTypes.LocalThresholdHit);
        (await CredentialFiles.FingerprintAsync(factory.LiveDirectory, token)).ShouldBe(CredentialFiles.Pair("refresh-live").Fingerprint);
        factory.Secrets.Sets.ShouldBeEmpty();
    }

    [Fact]
    public void OnlyTheOptInActiveLoopCanScheduleTheRefreshWorkerFromABackgroundService()
    {
        Type[] others = typeof(AppComposition).Assembly
            .GetTypes()
            .Where(static type => !type.IsAbstract && typeof(IHostedService).IsAssignableFrom(type) && type != typeof(QuotaRefreshWorker))
            .ToArray();

        others.ShouldNotBeEmpty();
        others.SelectMany(service => FindReachableServices(service, [typeof(QuotaRefreshWorker), typeof(QuotaRefresh), typeof(ITokenRefreshClient), typeof(IUsageEndpointClient), typeof(ILiveUsageReader)], _productionAssemblies))
            .ShouldBe(["ActiveUsageRefreshLoop -> QuotaRefreshWorker"],
                "only the opt-in active usage loop may schedule a pass, and it must go through the shared refresh worker");
    }

    [Fact]
    public void DependencyWalkFindsServiceReachedOnlyThroughIntermediatesAndInterfaces()
    {
        Assembly[] fixtures = [typeof(PostureContractTests).Assembly];

        string[] reached = FindReachableServices(typeof(IndirectHostedServiceFixture), [typeof(ICiSecretWriter)], fixtures);

        reached.ShouldBe(
            ["IndirectHostedServiceFixture -> IntermediateFixture -> IPortFixture -> PortFixture -> Lazy`1 -> ICiSecretWriter"],
            "a forbidden service reached through a class, an interface implementation and a Lazy<T> wrapper must be reported with its path");
        FindReachableServices(typeof(IndirectHostedServiceFixture), [typeof(WslSwitch)], fixtures)
            .ShouldBeEmpty("a service absent from the graph must not be reported");
    }

    [Fact]
    public void DependencyWalkExcusesOnlyTheNamedEdgeIntoAForbiddenService()
    {
        Assembly[] fixtures = [typeof(PostureContractTests).Assembly];

        FindReachableServices(typeof(IndirectHostedServiceFixture), [typeof(ICiSecretWriter)], fixtures, [(typeof(Lazy<ICiSecretWriter>), typeof(ICiSecretWriter))])
            .ShouldBeEmpty("the one edge into the forbidden service is the allowed one");
        FindReachableServices(typeof(IndirectHostedServiceFixture), [typeof(ICiSecretWriter)], fixtures, [(typeof(IntermediateFixture), typeof(ICiSecretWriter))])
            .ShouldBe(
                ["IndirectHostedServiceFixture -> IntermediateFixture -> IPortFixture -> PortFixture -> Lazy`1 -> ICiSecretWriter"],
                "an allowance for a different consumer must not excuse the edge actually taken");
    }

    [Fact]
    public void DependencyWalkReportsServiceLocatorAsUnfollowable()
    {
        string[] reached = FindReachableServices(typeof(ServiceLocatorFixture), [typeof(ICiSecretWriter)], [typeof(PostureContractTests).Assembly]);

        reached.ShouldBe(
            ["ServiceLocatorFixture -> IServiceProvider resolves services the walk cannot follow"],
            "a constructor taking IServiceProvider hides its dependencies, so the walk must fail closed on it");
    }

    [Fact]
    public void OutboundHttpClientCompositionRegistersOnlyAllowlistedClients()
    {
        ServiceCollection leaderServices = new();
        AppComposition.AddOutboundClients(leaderServices, AnthropicEndpoints.UserAgent(ConfigurationDefaults.ProductToken, "3.3.4"));
        leaderServices.Any(static d => d.ServiceType == typeof(IUsageEndpointClient)).ShouldBeTrue();
        leaderServices.Any(static d => d.ServiceType == typeof(ITokenRefreshClient)).ShouldBeTrue();
        leaderServices.Any(static d => d.ServiceType == typeof(IAdminApiKeysClient)).ShouldBeTrue();

        ServiceCollection followerServices = new();
        AppComposition.AddUsageClient(followerServices, AnthropicEndpoints.UserAgent(ConfigurationDefaults.ProductToken, "3.3.4"));
        followerServices.Any(static d => d.ServiceType == typeof(IUsageEndpointClient)).ShouldBeTrue();
        followerServices.Any(static d => d.ServiceType == typeof(ITokenRefreshClient)).ShouldBeFalse();
        followerServices.Any(static d => d.ServiceType == typeof(IAdminApiKeysClient)).ShouldBeFalse();
    }

    [Fact]
    public void NonLocalPeerTransportImplementationsRequirePeerCryptoInConstructor()
    {
        string[] violations = FindNonLocalPeerTransportsMissingCrypto(_productionAssemblies.SelectMany(static assembly => assembly.GetTypes()));

        violations.ShouldBeEmpty();
    }

    [Fact]
    public void PeerTransportCryptoGuardCatchesNonLocalTransportOmittingPeerCrypto()
    {
        Type[] fixtures =
        [
            typeof(UnauthenticatedRemoteTransportFixture),
            typeof(AuthenticatedRemoteTransportFixture),
            typeof(LocalMailboxTransportFixture),
        ];
        HashSet<Type> localOnly = [typeof(LocalMailboxTransportFixture)];

        string[] violations = FindNonLocalPeerTransportsMissingCrypto(fixtures, localOnly);

        violations.ShouldBe(
            ["UnauthenticatedRemoteTransportFixture implements IPeerTransport without requiring IPeerCrypto in its constructor"],
            "non-local IPeerTransport implementations must require IPeerCrypto, while vetted local mailbox transports and authenticated transports pass");
    }

    private static string[] FindNonLocalPeerTransportsMissingCrypto(
        IEnumerable<Type> candidateTypes,
        HashSet<Type>? localMailboxTransports = null)
    {
        List<string> violations = [];
        foreach (Type type in candidateTypes
            .Where(static type => type is { IsAbstract: false, IsInterface: false, ContainsGenericParameters: false }
                && typeof(IPeerTransport).IsAssignableFrom(type)))
        {
            if (localMailboxTransports?.Contains(type) == true)
            {
                continue;
            }

            ConstructorInfo[] constructors = type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            bool allRequireCrypto = constructors.Length > 0 && constructors.All(static ctor =>
                ctor.GetParameters().Any(static parameter => typeof(IPeerCrypto).IsAssignableFrom(parameter.ParameterType)));
            if (!allRequireCrypto)
            {
                violations.Add($"{type.Name} implements IPeerTransport without requiring IPeerCrypto in its constructor");
            }
        }

        return [.. violations.Order(StringComparer.Ordinal)];
    }

    private static string[] FindReachableServices(
        Type root,
        Type[] forbidden,
        Assembly[] assemblies,
        (Type From, Type To)[]? allowedEdges = null)
    {
        Type[] implementations = [.. assemblies
            .SelectMany(static assembly => assembly.GetTypes())
            .Where(static type => type is { IsAbstract: false, IsInterface: false, ContainsGenericParameters: false })];

        Dictionary<Type, Type?> parents = new() { [root] = null };
        Queue<Type> pending = new([root]);
        List<string> found = [];
        while (pending.TryDequeue(out Type? current))
        {
            foreach (Type next in DirectDependencies(current, implementations, assemblies))
            {
                if (next == typeof(IServiceProvider) || next == typeof(IServiceScopeFactory))
                {
                    found.Add($"{DescribePath(current, parents)} -> {next.Name} resolves services the walk cannot follow");
                    continue;
                }

                if (forbidden.Any(service => service.IsAssignableFrom(next))
                    && allowedEdges?.Contains((current, next)) != true)
                {
                    found.Add($"{DescribePath(current, parents)} -> {next.Name}");
                    continue;
                }

                if (parents.TryAdd(next, current))
                {
                    pending.Enqueue(next);
                }
            }
        }

        return [.. found];
    }

    private static IEnumerable<Type> DirectDependencies(Type type, Type[] implementations, Assembly[] assemblies)
    {
        if (type.IsArray)
        {
            return [type.GetElementType()!];
        }

        IEnumerable<Type> typeArguments = type.IsGenericType && type.GetGenericTypeDefinition() != typeof(ILogger<>)
            ? type.GetGenericArguments()
            : [];

        if (!assemblies.Contains(type.Assembly) || typeof(Delegate).IsAssignableFrom(type))
        {
            return typeArguments;
        }

        if (type.IsInterface || type.IsAbstract)
        {
            return typeArguments.Concat(implementations.Where(implementation => implementation != type && type.IsAssignableFrom(implementation)));
        }

        return typeArguments.Concat(type
            .GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .SelectMany(static constructor => constructor.GetParameters())
            .Select(static parameter => parameter.ParameterType.IsByRef ? parameter.ParameterType.GetElementType()! : parameter.ParameterType));
    }

    private static string DescribePath(Type reached, Dictionary<Type, Type?> parents)
    {
        List<string> names = [];
        for (Type? step = reached; step is not null; step = parents[step])
        {
            names.Add(step.Name);
        }

        names.Reverse();
        return string.Join(" -> ", names);
    }

    [Fact]
    public void ProductionSourceUsesTheGlossary()
    {
        _productionSource.Value.GroupBy(static line => line.Relative, StringComparer.Ordinal)
            .Where(static file => RejectedGlossaryPattern().IsMatch(string.Join('\n', file.Select(static line => line.Text))))
            .Select(static file => file.Key).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("ClaudeCodeAccountRotation.App/Sandbox/SandboxScenario.cs")]
    [InlineData("ClaudeCodeAccountRotation.App/Cli/CliCommands.Snapshot.cs")]
    [InlineData("ClaudeCodeAccountRotation.App/Endpoints/KillSwitches.cs")]
    public void SwitchConsumersDeriveNamesFromTheCatalog(string path)
    {
        (string Relative, int Number, string Text)[] lines = [.. _productionSource.Value.Where(line => line.Relative == path)];
        lines.ShouldNotBeEmpty();
        lines.Where(static line => SwitchLiteralPattern().IsMatch(line.Text))
            .Select(static line => line.Number).ShouldBeEmpty();
    }

    private static (string Relative, int Number, string Text)[] ReadProductionSource()
    {
        string sourceRoot = Path.Combine(RepositoryFiles.Root, "src");
        string[] files =
        [
            .. Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories)
                .Where(file => !IsBuildOutput(Path.GetRelativePath(sourceRoot, file))),
        ];
        files.ShouldNotBeEmpty();
        return [.. files.SelectMany(file =>
        {
            string relative = Path.GetRelativePath(sourceRoot, file).Replace('\\', '/');
            return File.ReadAllLines(file).Select((text, index) => (relative, index + 1, text));
        })];
    }

    private static readonly char[] _pathSeparators = ['/', '\\'];

    private static bool IsBuildOutput(string relativePath)
    {
        string[] segments = relativePath.Split(_pathSeparators);
        return segments.Length >= 2
            && (string.Equals(segments[1], "obj", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segments[1], "bin", StringComparison.OrdinalIgnoreCase));
    }

    [GeneratedRegex(@"\b(?:api\.anthropic\.com|platform\.claude\.com)\b", RegexOptions.IgnoreCase)]
    private static partial Regex AnthropicApiHostPattern();

    [GeneratedRegex(@"\bFile\.Copy\s*\(")]
    private static partial Regex FileCopyCallPattern();

    [GeneratedRegex(@"\b(?:lineage|active\s+lanes)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RejectedGlossaryPattern();

    [GeneratedRegex(@"\b[A-Z][A-Z0-9_]*_(?:ENABLED|DISABLED)\b")]
    private static partial Regex SwitchLiteralPattern();

    private interface IPortFixture;

    [SuppressMessage("Performance", "CA1812", Justification = "Dependency-graph fixture read by reflection, never constructed.")]
    private sealed class PortFixture(Lazy<ICiSecretWriter> writer) : IPortFixture
    {
        public Lazy<ICiSecretWriter> Writer { get; } = writer;
    }

    [SuppressMessage("Performance", "CA1812", Justification = "Dependency-graph fixture read by reflection, never constructed.")]
    private sealed class IntermediateFixture(IPortFixture port, TimeProvider clock)
    {
        public IPortFixture Port { get; } = port;

        public TimeProvider Clock { get; } = clock;
    }

    [SuppressMessage("Performance", "CA1812", Justification = "Dependency-graph fixture read by reflection, never constructed.")]
    private sealed class IndirectHostedServiceFixture(IntermediateFixture intermediate) : BackgroundService
    {
        public IntermediateFixture Intermediate { get; } = intermediate;

        protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.CompletedTask;
    }

    [SuppressMessage("Performance", "CA1812", Justification = "Dependency-graph fixture read by reflection, never constructed.")]
    private sealed class ServiceLocatorFixture(IServiceProvider services) : BackgroundService
    {
        public IServiceProvider Services { get; } = services;

        protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.CompletedTask;
    }

    [SuppressMessage("Performance", "CA1812", Justification = "Transport crypto posture fixture read by reflection, never constructed.")]
    private sealed class UnauthenticatedRemoteTransportFixture : IPeerTransport
    {
        public PeerTransportKind Kind => PeerTransportKind.DirectMesh;

        public Task<Result<PeerTransportResponse, string>> SendAsync(PeerTransportRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Result<Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    [SuppressMessage("Performance", "CA1812", Justification = "Transport crypto posture fixture read by reflection, never constructed.")]
    private sealed class AuthenticatedRemoteTransportFixture(IPeerCrypto crypto) : IPeerTransport
    {
        public IPeerCrypto Crypto { get; } = crypto;

        public PeerTransportKind Kind => PeerTransportKind.OutboundRelay;

        public Task<Result<PeerTransportResponse, string>> SendAsync(PeerTransportRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Result<Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    [SuppressMessage("Performance", "CA1812", Justification = "Transport crypto posture fixture read by reflection, never constructed.")]
    private sealed class LocalMailboxTransportFixture : IPeerTransport
    {
        public PeerTransportKind Kind => PeerTransportKind.LocalMailbox;

        public Task<Result<PeerTransportResponse, string>> SendAsync(PeerTransportRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Result<Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
