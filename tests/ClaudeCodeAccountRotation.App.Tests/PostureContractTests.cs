using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.RegularExpressions;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.Http;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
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
        string sourceRoot = Path.Combine(LocateRepositoryRoot(), "src");
        string[] files = Directory.GetFiles(sourceRoot, "*.cs", SearchOption.AllDirectories);
        files.ShouldNotBeEmpty();

        List<string> violations = [];
        foreach (string file in files)
        {
            string relative = Path.GetRelativePath(sourceRoot, file).Replace('\\', '/');
            bool isEndpointRegistry = relative.EndsWith("/Adapters/Http/AnthropicEndpoints.cs", StringComparison.Ordinal);

            string[] lines = File.ReadAllLines(file);
            for (int index = 0; index < lines.Length; index++)
            {
                string trimmed = lines[index].TrimStart();
                int lineNumber = index + 1;
                if (trimmed.StartsWith("//", StringComparison.Ordinal))
                {
                    continue;
                }

                violations.AddRange(_disallowedInferencePaths
                    .Where(disallowed => trimmed.Contains(disallowed, StringComparison.OrdinalIgnoreCase))
                    .Select(disallowed => $"{relative}:{lineNumber} references disallowed model API path '{disallowed}'"));

                if (!isEndpointRegistry && AnthropicApiHostPattern().IsMatch(trimmed))
                {
                    violations.Add($"{relative}:{lineNumber} hardcodes an Anthropic host outside AnthropicEndpoints.cs");
                }
            }
        }

        violations.ShouldBeEmpty();
    }

    [Fact]
    public void ProductionSourceMovesCredentialsWithoutCallingFileCopy()
    {
        string sourceRoot = Path.Combine(LocateRepositoryRoot(), "src");
        string[] files = Directory.GetFiles(sourceRoot, "*.cs", SearchOption.AllDirectories);

        List<string> violations = [];
        foreach (string file in files)
        {
            string relative = Path.GetRelativePath(sourceRoot, file).Replace('\\', '/');
            string[] lines = File.ReadAllLines(file);
            for (int index = 0; index < lines.Length; index++)
            {
                string trimmed = lines[index].TrimStart();
                if (trimmed.StartsWith("//", StringComparison.Ordinal))
                {
                    continue;
                }

                if (FileCopyCallPattern().IsMatch(trimmed))
                {
                    violations.Add($"{relative}:{index + 1} calls File.Copy");
                }
            }
        }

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
    public void BackgroundHostedServicesNeverReachSwitchingOrSecretMutationServices()
    {
        Assembly[] production = [typeof(AppComposition).Assembly, typeof(AccountEmail).Assembly];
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
            violations.AddRange(FindReachableServices(hostedService, forbidden, production, edgesThatOnlyRepairStaleIdentity));
        }

        violations.ShouldBeEmpty();
    }

    [Fact]
    public void OnlyTheRefreshWorkerReachesTheRefreshPassFromABackgroundService()
    {
        Assembly[] production = [typeof(AppComposition).Assembly, typeof(AccountEmail).Assembly];
        Type[] others = typeof(AppComposition).Assembly
            .GetTypes()
            .Where(static type => !type.IsAbstract && typeof(IHostedService).IsAssignableFrom(type) && type != typeof(QuotaRefreshWorker))
            .ToArray();

        others.ShouldNotBeEmpty();
        others.SelectMany(service => FindReachableServices(service, [typeof(QuotaRefreshWorker), typeof(QuotaRefresh), typeof(ITokenRefreshClient), typeof(IUsageEndpointClient), typeof(ILiveUsageReader)], production))
            .ShouldBeEmpty("a background service that can start a refresh pass would read usage or refresh a parked login on a timer");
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
    public void UsageReadsRemainBoundedByDefaultBudget()
    {
        TestClock clock = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        RefreshBudget budget = new(clock);
        AccountEmail account = AccountEmail.Parse("a@example.com").Value;

        budget.TryReserve(account).ShouldBeTrue();
        budget.TryReserve(account).ShouldBeFalse();
        budget.GapRemaining(account).ShouldBe(TimeSpan.FromSeconds(60));

        clock.Advance(TimeSpan.FromSeconds(59));
        budget.TryReserve(account).ShouldBeFalse();

        clock.Advance(TimeSpan.FromSeconds(1));
        budget.TryReserve(account).ShouldBeTrue();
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
        Assembly[] production = [typeof(AppComposition).Assembly, typeof(AccountEmail).Assembly];

        string[] violations = FindNonLocalPeerTransportsMissingCrypto(production);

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

    [Fact]
    public void PeerScopePolicyForbidsCiSecretsAndControlPlaneMutationForScopedPeers()
    {
        PeerScope[] scopes = Enum.GetValues<PeerScope>();
        scopes.Length.ShouldBe(4, "update this posture contract test whenever a new PeerScope is added");

        PeerScopePolicy.CanAccessCiSecrets(PeerScope.SingleSlotLeased).ShouldBeFalse();
        PeerScopePolicy.CanMutateControlPlane(PeerScope.SingleSlotLeased).ShouldBeFalse();
        PeerScopePolicy.CanReadRoster(PeerScope.SingleSlotLeased).ShouldBeFalse();
        PeerScopePolicy.CanSyncRead(PeerScope.SingleSlotLeased).ShouldBeFalse();
        PeerScopePolicy.CanSyncWrite(PeerScope.SingleSlotLeased).ShouldBeFalse();
        PeerScopePolicy.CanPullParkedFamily(PeerScope.SingleSlotLeased).ShouldBeFalse();
        PeerScopePolicy.CanExchangeSingleSlot(PeerScope.SingleSlotLeased).ShouldBeTrue();
        PeerScopePolicy.CanReportTelemetry(PeerScope.SingleSlotLeased).ShouldBeTrue();

        PeerScopePolicy.CanAccessCiSecrets(PeerScope.ReadOnlyTelemetry).ShouldBeFalse();
        PeerScopePolicy.CanMutateControlPlane(PeerScope.ReadOnlyTelemetry).ShouldBeFalse();
        PeerScopePolicy.CanExchangeSingleSlot(PeerScope.ReadOnlyTelemetry).ShouldBeFalse();
        PeerScopePolicy.CanPullParkedFamily(PeerScope.ReadOnlyTelemetry).ShouldBeFalse();
        PeerScopePolicy.CanReadRoster(PeerScope.ReadOnlyTelemetry).ShouldBeTrue();
        PeerScopePolicy.CanSyncRead(PeerScope.ReadOnlyTelemetry).ShouldBeTrue();
        PeerScopePolicy.CanSyncWrite(PeerScope.ReadOnlyTelemetry).ShouldBeFalse();
        PeerScopePolicy.CanReportTelemetry(PeerScope.ReadOnlyTelemetry).ShouldBeTrue();

        PeerScopePolicy.CanAccessCiSecrets(PeerScope.LocalWsl).ShouldBeFalse();
        PeerScopePolicy.CanMutateControlPlane(PeerScope.LocalWsl).ShouldBeFalse();
        PeerScopePolicy.CanReadRoster(PeerScope.LocalWsl).ShouldBeFalse();
        PeerScopePolicy.CanSyncRead(PeerScope.LocalWsl).ShouldBeFalse();
        PeerScopePolicy.CanSyncWrite(PeerScope.LocalWsl).ShouldBeFalse();
        PeerScopePolicy.CanPullParkedFamily(PeerScope.LocalWsl).ShouldBeFalse();
        PeerScopePolicy.CanExchangeSingleSlot(PeerScope.LocalWsl).ShouldBeTrue();
        PeerScopePolicy.CanReportTelemetry(PeerScope.LocalWsl).ShouldBeTrue();

        PeerScopePolicy.CanAccessCiSecrets(PeerScope.FullOperator).ShouldBeTrue();
        PeerScopePolicy.CanMutateControlPlane(PeerScope.FullOperator).ShouldBeTrue();
        PeerScopePolicy.CanReadRoster(PeerScope.FullOperator).ShouldBeTrue();
        PeerScopePolicy.CanSyncRead(PeerScope.FullOperator).ShouldBeTrue();
        PeerScopePolicy.CanSyncWrite(PeerScope.FullOperator).ShouldBeTrue();
        PeerScopePolicy.CanPullParkedFamily(PeerScope.FullOperator).ShouldBeTrue();
        PeerScopePolicy.CanExchangeSingleSlot(PeerScope.FullOperator).ShouldBeTrue();
        PeerScopePolicy.CanReportTelemetry(PeerScope.FullOperator).ShouldBeTrue();
    }

    [Fact]
    public void ProductionSourceContainsNoLegacyMaxTierAdmissionReferences()
    {
        string sourceRoot = Path.Combine(LocateRepositoryRoot(), "src");
        string[] files = Directory.GetFiles(sourceRoot, "*.cs", SearchOption.AllDirectories);
        files.ShouldNotBeEmpty();

        List<string> violations = [];
        foreach (string file in files)
        {
            string relative = Path.GetRelativePath(sourceRoot, file).Replace('\\', '/');
            string[] lines = File.ReadAllLines(file);
            for (int index = 0; index < lines.Length; index++)
            {
                if (LegacyMaxTierPattern().IsMatch(lines[index]))
                {
                    violations.Add($"{relative}:{index + 1} references legacy MaxTierAdmission/MaxTierVerdict");
                }
            }
        }

        violations.ShouldBeEmpty();
    }

    private static string[] FindNonLocalPeerTransportsMissingCrypto(
        Assembly[] assemblies,
        HashSet<Type>? localMailboxTransports = null) =>
        FindNonLocalPeerTransportsMissingCrypto(
            assemblies.SelectMany(static assembly => assembly.GetTypes()),
            localMailboxTransports);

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

    private static string LocateRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ClaudeCodeAccountRotation.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root containing ClaudeCodeAccountRotation.slnx.");
    }

    [GeneratedRegex(@"\b(?:api\.anthropic\.com|platform\.claude\.com)\b", RegexOptions.IgnoreCase)]
    private static partial Regex AnthropicApiHostPattern();

    [GeneratedRegex(@"\bFile\.Copy\s*\(")]
    private static partial Regex FileCopyCallPattern();

    [GeneratedRegex(@"\bMaxTier(?:Admission|Verdict)\b")]
    private static partial Regex LegacyMaxTierPattern();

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
