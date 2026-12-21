using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Fleet;

public sealed class FleetCiDelegationServiceTests
{
    private const string AlphaEmail = "alpha@example.com";
    private const string OrgName = "acme-org";

    private static readonly MachineId _peer1 = MachineId.Parse("peer-01").Value;
    private static readonly MachineId _peer2 = MachineId.Parse("peer-02").Value;
    private static readonly MachineId _pausedPeer = MachineId.Parse("peer-paused").Value;
    private static readonly MachineId _offlinePeer = MachineId.Parse("peer-offline").Value;
    private static readonly MachineId _readOnlyPeer = MachineId.Parse("peer-ro").Value;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task LocalSecretsAndGhPresentRunsLocallyWithoutDelegating()
    {
        var transport = new StubPeerTransport();
        await using AppFactory factory = CreateFactoryWithTransport(transport);
        await SeedPeerAsync(factory, _peer1, online: true, paused: false, PeerScope.FullOperator, hasCiToken: true);

        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        var store = new InMemorySecretStore();
        await store.WriteAsync(SecretKind.CiToken, alpha, SetupTokenScript.FakeToken('L', 60), Token);
        RosterFile roster = factory.Services.GetRequiredService<RosterFile>();
        await roster.UpdateAsync(r => r.With(new RosterEntry(alpha) { CiTokenStoredOn = new DateOnly(2026, 9, 7) }), Token);

        FleetCiDelegationService delegation = factory.Services.GetRequiredService<FleetCiDelegationService>();
        IResult? result = await delegation.TryDelegateSingleAssignAsync(
            alpha,
            wantToken: true,
            wantKey: false,
            new JsonObject { ["halves"] = "token" },
            roster,
            store,
            factory.Secrets,
            new StubGhApiReader(),
            Token);

        result.ShouldBeNull();
        transport.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task MissingGhDelegatesEvenWhenLocalSecretsExist()
    {
        var transport = new StubPeerTransport
        {
            Responder = (req, _) => req.Operation.Contains("/assign", StringComparison.Ordinal)
                ? Result<PeerTransportResponse, string>.Success(new PeerTransportResponse(StatusCodes.Status200OK, """{"assigned":true}"""u8.ToArray()))
                : Result<PeerTransportResponse, string>.Failure("sync skipped"),
        };
        await using AppFactory factory = CreateFactoryWithTransport(transport);
        await SeedPeerAsync(factory, _peer1, online: true, paused: false, PeerScope.FullOperator, hasCiToken: true);

        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        var store = new InMemorySecretStore();
        await store.WriteAsync(SecretKind.CiToken, alpha, SetupTokenScript.FakeToken('M', 60), Token);
        RosterFile roster = factory.Services.GetRequiredService<RosterFile>();
        await roster.UpdateAsync(r => r.With(new RosterEntry(alpha) { CiTokenStoredOn = new DateOnly(2026, 9, 7) }), Token);

        FleetCiDelegationService delegation = factory.Services.GetRequiredService<FleetCiDelegationService>();
        IResult? result = await delegation.TryDelegateSingleAssignAsync(
            alpha,
            wantToken: true,
            wantKey: false,
            new JsonObject { ["halves"] = "token" },
            roster,
            store,
            factory.Secrets,
            new UnavailableGhApiReader("gh missing"),
            Token);

        result.ShouldNotBeNull();
        (int statusCode, string body) = await ExecuteResultAsync(result, factory.Services);
        statusCode.ShouldBe(StatusCodes.Status200OK);
        body.ShouldContain("\"assigned\":true");
        transport.Calls.ShouldContain(c => c.Target.Machine == _peer1 && c.Operation.Contains("/assign", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PausedOfflineAndReadOnlyPeersAreSkippedInFavorOfOnlineFullOperatorPeer()
    {
        var transport = new StubPeerTransport
        {
            Responder = (req, _) => req.Operation.Contains("/assign", StringComparison.Ordinal)
                ? Result<PeerTransportResponse, string>.Success(new PeerTransportResponse(StatusCodes.Status200OK, """{"ok":true}"""u8.ToArray()))
                : Result<PeerTransportResponse, string>.Failure("sync skipped"),
        };
        await using AppFactory factory = CreateFactoryWithTransport(transport);
        await SeedPeerAsync(factory, _pausedPeer, online: true, paused: true, PeerScope.FullOperator, hasCiToken: true);
        await SeedPeerAsync(factory, _offlinePeer, online: false, paused: false, PeerScope.FullOperator, hasCiToken: true);
        await SeedPeerAsync(factory, _readOnlyPeer, online: true, paused: false, PeerScope.ReadOnlyTelemetry, hasCiToken: true);
        await SeedPeerAsync(factory, _peer2, online: true, paused: false, PeerScope.FullOperator, hasCiToken: true);

        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        RosterFile roster = factory.Services.GetRequiredService<RosterFile>();
        FleetCiDelegationService delegation = factory.Services.GetRequiredService<FleetCiDelegationService>();

        IResult? result = await delegation.TryDelegateSingleAssignAsync(
            alpha,
            wantToken: true,
            wantKey: false,
            new JsonObject { ["halves"] = "token" },
            roster,
            new InMemorySecretStore(),
            factory.Secrets,
            new UnavailableGhApiReader("gh missing"),
            Token);

        result.ShouldNotBeNull();
        (int statusCode, _) = await ExecuteResultAsync(result, factory.Services);
        statusCode.ShouldBe(StatusCodes.Status200OK);

        List<MachineId> assignTargets = [.. transport.Calls.Where(static c => c.Operation.Contains("/assign", StringComparison.Ordinal)).Select(static c => c.Target.Machine)];
        assignTargets.ShouldBe([_peer2]);
    }

    [Theory]
    [InlineData(StatusCodes.Status401Unauthorized, """{"error":"unauthorized"}""")]
    [InlineData(StatusCodes.Status403Forbidden, """{"error":"forbidden"}""")]
    [InlineData(StatusCodes.Status404NotFound, """{"error":"not found"}""")]
    [InlineData(StatusCodes.Status500InternalServerError, """{"error":"boom"}""")]
    [InlineData(StatusCodes.Status503ServiceUnavailable, """{"error":"unavailable"}""")]
    [InlineData(StatusCodes.Status200OK, "<html>not-json</html>")]
    public async Task UnavailableAndNonJsonResponsesFailOverToNextPeerThenFallBackToLocal(int badStatus, string badBody)
    {
        var transport = new StubPeerTransport
        {
            Responder = (req, _) =>
            {
                if (!req.Operation.Contains("/assign", StringComparison.Ordinal))
                {
                    return Result<PeerTransportResponse, string>.Failure("sync skipped");
                }

                return req.Target.Machine == _peer1
                    ? Result<PeerTransportResponse, string>.Success(new PeerTransportResponse(badStatus, Encoding.UTF8.GetBytes(badBody)))
                    : Result<PeerTransportResponse, string>.Success(new PeerTransportResponse(StatusCodes.Status200OK, """{"handledBy":"peer-02"}"""u8.ToArray()));
            },
        };
        await using AppFactory factory = CreateFactoryWithTransport(transport);
        await SeedPeerAsync(factory, _peer1, online: true, paused: false, PeerScope.FullOperator, hasCiToken: true);
        await SeedPeerAsync(factory, _peer2, online: true, paused: false, PeerScope.FullOperator, hasCiToken: true);

        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        RosterFile roster = factory.Services.GetRequiredService<RosterFile>();
        FleetCiDelegationService delegation = factory.Services.GetRequiredService<FleetCiDelegationService>();

        IResult? failoverResult = await delegation.TryDelegateSingleAssignAsync(
            alpha,
            wantToken: true,
            wantKey: false,
            new JsonObject { ["halves"] = "token" },
            roster,
            new InMemorySecretStore(),
            factory.Secrets,
            new UnavailableGhApiReader("gh missing"),
            Token);

        failoverResult.ShouldNotBeNull();
        (int statusCode, string body) = await ExecuteResultAsync(failoverResult, factory.Services);
        statusCode.ShouldBe(StatusCodes.Status200OK);
        body.ShouldContain("peer-02");

        await SeedPeerAsync(factory, _peer2, online: true, paused: false, PeerScope.FullOperator, hasCiToken: true);
        transport.Calls.Clear();
        transport.Responder = (req, _) => req.Operation.Contains("/assign", StringComparison.Ordinal)
            ? Result<PeerTransportResponse, string>.Success(new PeerTransportResponse(badStatus, Encoding.UTF8.GetBytes(badBody)))
            : Result<PeerTransportResponse, string>.Failure("sync skipped");

        IResult? fallbackLocal = await delegation.TryDelegateSingleAssignAsync(
            alpha,
            wantToken: true,
            wantKey: false,
            new JsonObject { ["halves"] = "token" },
            roster,
            new InMemorySecretStore(),
            factory.Secrets,
            new UnavailableGhApiReader("gh missing"),
            Token);

        fallbackLocal.ShouldBeNull();
        transport.Calls.Count(static c => c.Operation.Contains("/assign", StringComparison.Ordinal)).ShouldBe(2);
    }

    [Theory]
    [InlineData(StatusCodes.Status400BadRequest)]
    [InlineData(StatusCodes.Status409Conflict)]
    [InlineData(StatusCodes.Status422UnprocessableEntity)]
    public async Task ClientValidationStatusesPassThroughWithoutFailingOverToNextPeer(int passThroughStatus)
    {
        var transport = new StubPeerTransport
        {
            Responder = (req, _) => req.Operation.Contains("/assign", StringComparison.Ordinal)
                ? Result<PeerTransportResponse, string>.Success(new PeerTransportResponse(passThroughStatus, """{"refusal":"InvalidRequest"}"""u8.ToArray()))
                : Result<PeerTransportResponse, string>.Failure("sync skipped"),
        };
        await using AppFactory factory = CreateFactoryWithTransport(transport);
        await SeedPeerAsync(factory, _peer1, online: true, paused: false, PeerScope.FullOperator, hasCiToken: true);
        await SeedPeerAsync(factory, _peer2, online: true, paused: false, PeerScope.FullOperator, hasCiToken: true);

        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        RosterFile roster = factory.Services.GetRequiredService<RosterFile>();
        FleetCiDelegationService delegation = factory.Services.GetRequiredService<FleetCiDelegationService>();

        IResult? result = await delegation.TryDelegateSingleAssignAsync(
            alpha,
            wantToken: true,
            wantKey: false,
            new JsonObject { ["halves"] = "token" },
            roster,
            new InMemorySecretStore(),
            factory.Secrets,
            new UnavailableGhApiReader("gh missing"),
            Token);

        result.ShouldNotBeNull();
        (int statusCode, _) = await ExecuteResultAsync(result, factory.Services);
        statusCode.ShouldBe(passThroughStatus);
        transport.Calls.Count(static c => c.Operation.Contains("/assign", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Fact]
    public async Task BatchAssign202AcceptedTracksJobAndTryGetDelegatedAssignJobPollsTrackedPeer()
    {
        var transport = new StubPeerTransport
        {
            Responder = (req, _) => req.Operation switch
            {
                "POST /api/peer/v2/assign" => Result<PeerTransportResponse, string>.Success(
                    new PeerTransportResponse(StatusCodes.Status202Accepted, """{"id":"job-42","done":false}"""u8.ToArray())),
                "GET /api/peer/v2/assign/job-42" => Result<PeerTransportResponse, string>.Success(
                    new PeerTransportResponse(StatusCodes.Status200OK, """{"id":"job-42","done":true,"succeeded":1}"""u8.ToArray())),
                _ => Result<PeerTransportResponse, string>.Failure("sync skipped"),
            },
        };
        await using AppFactory factory = CreateFactoryWithTransport(transport);
        await SeedPeerAsync(factory, _peer1, online: true, paused: false, PeerScope.FullOperator, hasCiToken: true);

        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        RosterFile roster = factory.Services.GetRequiredService<RosterFile>();
        FleetCiDelegationService delegation = factory.Services.GetRequiredService<FleetCiDelegationService>();

        IResult? accepted = await delegation.TryDelegateBatchAssignAsync(
            [(alpha, WantToken: true, WantKey: false)],
            new JsonObject { ["rows"] = new JsonArray() },
            roster,
            new InMemorySecretStore(),
            factory.Secrets,
            new UnavailableGhApiReader("gh missing"),
            Token);

        accepted.ShouldNotBeNull();
        (int acceptedStatus, string acceptedBody) = await ExecuteResultAsync(accepted, factory.Services);
        acceptedStatus.ShouldBe(StatusCodes.Status202Accepted);
        acceptedBody.ShouldContain("job-42");

        IResult? unknown = await delegation.TryGetDelegatedAssignJobAsync("job-unknown", Token);
        unknown.ShouldBeNull();

        IResult? polled = await delegation.TryGetDelegatedAssignJobAsync("job-42", Token);
        polled.ShouldNotBeNull();
        (int pollStatus, string pollBody) = await ExecuteResultAsync(polled, factory.Services);
        pollStatus.ShouldBe(StatusCodes.Status200OK);
        pollBody.ShouldContain("\"done\":true");
        transport.Calls.ShouldContain(c => c.Target.Machine == _peer1 && c.Operation == "GET /api/peer/v2/assign/job-42");
    }

    [Fact]
    public async Task ForbiddenSecretKeyInDelegatedJsonResponseReturns502BadGateway()
    {
        var transport = new StubPeerTransport
        {
            Responder = (req, _) => req.Operation.Contains("/assign", StringComparison.Ordinal)
                ? Result<PeerTransportResponse, string>.Success(new PeerTransportResponse(StatusCodes.Status200OK, """{"refreshToken":"leaked"}"""u8.ToArray()))
                : Result<PeerTransportResponse, string>.Failure("sync skipped"),
        };
        await using AppFactory factory = CreateFactoryWithTransport(transport);
        await SeedPeerAsync(factory, _peer1, online: true, paused: false, PeerScope.FullOperator, hasCiToken: true);

        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        RosterFile roster = factory.Services.GetRequiredService<RosterFile>();
        FleetCiDelegationService delegation = factory.Services.GetRequiredService<FleetCiDelegationService>();

        IResult? result = await delegation.TryDelegateSingleAssignAsync(
            alpha,
            wantToken: true,
            wantKey: false,
            new JsonObject { ["halves"] = "token" },
            roster,
            new InMemorySecretStore(),
            factory.Secrets,
            new UnavailableGhApiReader("gh missing"),
            Token);

        result.ShouldNotBeNull();
        (int statusCode, _) = await ExecuteResultAsync(result, factory.Services);
        statusCode.ShouldBe(StatusCodes.Status502BadGateway);
    }

    [Fact]
    public async Task ForbiddenSecretKeyInDelegatedAssignJobPollReturns502BadGateway()
    {
        var transport = new StubPeerTransport
        {
            Responder = (req, _) => req.Operation switch
            {
                "POST /api/peer/v2/assign" => Result<PeerTransportResponse, string>.Success(
                    new PeerTransportResponse(StatusCodes.Status202Accepted, """{"id":"job-leak","done":false}"""u8.ToArray())),
                "GET /api/peer/v2/assign/job-leak" => Result<PeerTransportResponse, string>.Success(
                    new PeerTransportResponse(StatusCodes.Status200OK, """{"id":"job-leak","done":true,"accessToken":"leaked"}"""u8.ToArray())),
                _ => Result<PeerTransportResponse, string>.Failure("sync skipped"),
            },
        };
        await using AppFactory factory = CreateFactoryWithTransport(transport);
        await SeedPeerAsync(factory, _peer1, online: true, paused: false, PeerScope.FullOperator, hasCiToken: true);

        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        RosterFile roster = factory.Services.GetRequiredService<RosterFile>();
        FleetCiDelegationService delegation = factory.Services.GetRequiredService<FleetCiDelegationService>();

        IResult? accepted = await delegation.TryDelegateBatchAssignAsync(
            [(alpha, WantToken: true, WantKey: false)],
            new JsonObject { ["rows"] = new JsonArray() },
            roster,
            new InMemorySecretStore(),
            factory.Secrets,
            new UnavailableGhApiReader("gh missing"),
            Token);
        accepted.ShouldNotBeNull();

        IResult? polled = await delegation.TryGetDelegatedAssignJobAsync("job-leak", Token);
        polled.ShouldNotBeNull();
        (int pollStatus, _) = await ExecuteResultAsync(polled, factory.Services);
        pollStatus.ShouldBe(StatusCodes.Status502BadGateway);
    }

    [Fact]
    public async Task RolesCheckAndKillSwitchesRunLocallyWhenGhWorksEvenWithZeroStoredSecrets()
    {
        var transport = new StubPeerTransport();
        await using AppFactory factory = CreateFactoryWithTransport(transport);
        await SeedPeerAsync(factory, _peer1, online: true, paused: false, PeerScope.FullOperator, hasCiToken: true);

        FleetCiDelegationService delegation = factory.Services.GetRequiredService<FleetCiDelegationService>();

        IResult? roleCheck = await delegation.TryDelegateRoleCheckAsync(
            new JsonObject { ["organization"] = OrgName },
            new StubGhApiReader(),
            Token);
        IResult? killSwitch = await delegation.TryDelegateKillSwitchAsync(
            new JsonObject { ["name"] = "METERED_API_KEYS_ENABLED", ["org"] = OrgName, ["value"] = false },
            new StubGhApiReader(),
            factory.Variables,
            Token);

        roleCheck.ShouldBeNull();
        killSwitch.ShouldBeNull();
        transport.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task RolesCheckAndKillSwitchesDelegateToOnlineFullOperatorPeerWithoutStoredSecretsWhenLocalGhUnavailable()
    {
        var transport = new StubPeerTransport
        {
            Responder = (req, _) => req.Operation switch
            {
                "POST /api/peer/v2/roles/check" => Result<PeerTransportResponse, string>.Success(
                    new PeerTransportResponse(StatusCodes.Status200OK, """{"roles":[]}"""u8.ToArray())),
                "POST /api/peer/v2/kill-switches" => Result<PeerTransportResponse, string>.Success(
                    new PeerTransportResponse(StatusCodes.Status200OK, """{"updated":true}"""u8.ToArray())),
                _ => Result<PeerTransportResponse, string>.Failure("sync skipped"),
            },
        };
        await using AppFactory factory = CreateFactoryWithTransport(transport);
        await SeedPeerAsync(factory, _readOnlyPeer, online: true, paused: false, PeerScope.ReadOnlyTelemetry, hasCiToken: true);
        await SeedPeerAsync(factory, _peer1, online: true, paused: false, PeerScope.FullOperator, hasCiToken: false, includeStoredSecretSummary: false);

        FleetCiDelegationService delegation = factory.Services.GetRequiredService<FleetCiDelegationService>();

        IResult? roleCheck = await delegation.TryDelegateRoleCheckAsync(
            new JsonObject { ["organization"] = OrgName },
            new UnavailableGhApiReader("gh missing"),
            Token);
        roleCheck.ShouldNotBeNull();
        (int checkStatus, _) = await ExecuteResultAsync(roleCheck, factory.Services);
        checkStatus.ShouldBe(StatusCodes.Status200OK);

        await SeedPeerAsync(factory, _peer1, online: true, paused: false, PeerScope.FullOperator, hasCiToken: false, includeStoredSecretSummary: false);
        IResult? killSwitch = await delegation.TryDelegateKillSwitchAsync(
            new JsonObject { ["name"] = "METERED_API_KEYS_ENABLED", ["org"] = OrgName, ["value"] = false },
            new StubGhApiReader(),
            new UnavailableGhVariableWriter("gh missing"),
            Token);
        killSwitch.ShouldNotBeNull();
        (int killStatus, _) = await ExecuteResultAsync(killSwitch, factory.Services);
        killStatus.ShouldBe(StatusCodes.Status200OK);

        transport.Calls.ShouldContain(c => c.Target.Machine == _peer1 && c.Operation == "POST /api/peer/v2/roles/check");
        transport.Calls.ShouldContain(c => c.Target.Machine == _peer1 && c.Operation == "POST /api/peer/v2/kill-switches");
        transport.Calls.ShouldNotContain(c => c.Target.Machine == _readOnlyPeer);
    }

    private static AppFactory CreateFactoryWithTransport(StubPeerTransport transport)
    {
        AppFactory factory = new()
        {
            Overrides = services => services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(transport)),
        };
        _ = factory.Services;
        return factory;
    }

    private static async Task SeedPeerAsync(
        AppFactory factory,
        MachineId machine,
        bool online,
        bool paused,
        PeerScope scope,
        bool hasCiToken,
        bool includeStoredSecretSummary = true)
    {
        using var keys = PeerKeyMaterial.Generate();
        factory.Services.GetRequiredService<RemotePeerRegistry>().Upsert(new RemotePeerConfiguration(
            machine,
            machine.Value,
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://100.64.0.10:48215"), keys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(scope, [SideName.Windows], RemotePeerPolicy.DefaultCommitBudget),
            paused));

        await factory.Services.GetRequiredService<PeerTelemetryCache>().UpsertAsync(
            new PeerTelemetrySnapshot(
                machine,
                machine.Value,
                Online: online,
                LastSeenAt: factory.Clock.GetUtcNow(),
                LastSyncedAt: factory.Clock.GetUtcNow(),
                LastSyncError: null,
                AppVersion: "3.7.0",
                Sides: [],
                LoggedInAccounts: [AlphaEmail],
                StoredSecretAccounts: includeStoredSecretSummary
                    ? [new PeerStoredSecretSummary(AlphaEmail, HasConsoleApiKey: false, HasAdminKey: false, HasCiToken: hasCiToken)]
                    : [],
                ApiKeyAutoRotation: null),
            Token);
    }

    private static async Task<(int StatusCode, string Body)> ExecuteResultAsync(IResult result, IServiceProvider services)
    {
        DefaultHttpContext context = new()
        {
            RequestServices = services,
        };
        context.Response.Body = new MemoryStream();
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using StreamReader reader = new(context.Response.Body, Encoding.UTF8);
        string body = await reader.ReadToEndAsync(Token);
        return (context.Response.StatusCode, body);
    }

    private sealed class StubPeerTransport : IPeerTransport
    {
        public PeerTransportKind Kind => PeerTransportKind.DirectMesh;

        public List<PeerTransportRequest> Calls { get; } = [];

        public Func<PeerTransportRequest, CancellationToken, Result<PeerTransportResponse, string>>? Responder { get; set; }

        public Task<Result<PeerTransportResponse, string>> SendAsync(PeerTransportRequest request, CancellationToken cancellationToken)
        {
            Calls.Add(request);
            return Task.FromResult(Responder is not null
                ? Responder(request, cancellationToken)
                : Result<PeerTransportResponse, string>.Failure("no responder configured"));
        }

        public Task<Result<Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken) =>
            Task.FromResult(Result<Unit, string>.Success(Unit.Value));
    }

    private sealed class StubGhApiReader : IGhApiReader
    {
        public Task<Result<JsonNode, GhApiFailure>> GetAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(Result<JsonNode, GhApiFailure>.Success(new JsonObject { ["organization"] = OrgName }));
    }
}
