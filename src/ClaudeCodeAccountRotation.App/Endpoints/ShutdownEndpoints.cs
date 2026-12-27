using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using static ClaudeCodeAccountRotation.App.Endpoints.EndpointRefusals;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal static class ShutdownEndpoints
{
    private const string SwitchOrImportInFlight = "a switch or import is in flight";
    private const string CredentialChangeInProgress = "another credential change is in progress";
    private const string AssignJobRunning = "an assign job is running";
    private const string MoreThanOneSide = "more than one side is configured; stop each with its own /api/shutdown";

    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        RouteGroupBuilder mutations = routes.MapGroup("/api").AddEndpointFilter<SameOriginMutationFilter>();
        mutations.MapPost("/shutdown", static (
            HttpContext http,
            CredentialMutationGate gate,
            ClaudeCodeAccountRotationConfiguration configuration,
            IHostApplicationLifetime lifetime,
            CancellationToken cancellationToken) => StopAsync(http, gate, configuration, lifetime, peers: null, cancellationToken));
    }

    public static void MapStop(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        RouteGroupBuilder mutations = routes.MapGroup("/api").AddEndpointFilter<SameOriginMutationFilter>();
        mutations.MapPost("/stop", static (
            HttpContext http,
            CredentialMutationGate gate,
            ClaudeCodeAccountRotationConfiguration configuration,
            IHostApplicationLifetime lifetime,
            PeerRegistry peers,
            CancellationToken cancellationToken) => StopAsync(http, gate, configuration, lifetime, peers.All, cancellationToken));
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The permit is held across the response: OnCompleted stops the host and then releases it, so a new mutation cannot acquire the gate first. A refusal disposes it in this handler.")]
    private static async Task<IResult> StopAsync(
        HttpContext http,
        CredentialMutationGate gate,
        ClaudeCodeAccountRotationConfiguration configuration,
        IHostApplicationLifetime lifetime,
        IReadOnlyList<Peer>? peers,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(lifetime);

        IDisposable? permit = await gate.TryAcquireAsync(TimeSpan.Zero, cancellationToken);
        if (permit is null)
        {
            return ErrorConflict(CredentialChangeInProgress);
        }

        bool releaseInHandler = true;
        AssignJobs? closedAdmission = null;
        try
        {
            if (await JournalOpenAsync(configuration, http.RequestServices, cancellationToken))
            {
                return ErrorConflict(SwitchOrImportInFlight);
            }

            if (configuration.Role != RotationRole.Follower)
            {
                AssignJobs jobs = http.RequestServices.GetRequiredService<AssignJobs>();
                if (!jobs.TryCloseAdmission())
                {
                    return ErrorConflict(AssignJobRunning);
                }

                closedAdmission = jobs;
            }

            if (peers is { Count: > 1 })
            {
                return ErrorConflict(MoreThanOneSide);
            }

            List<SideStopView> sides = [];
            foreach (Peer peer in peers ?? [])
            {
                Result<string, string> answer = await peer.Instance.ShutdownAsync(CancellationToken.None);
                if (answer.IsFailure)
                {
                    return ErrorConflict("the " + peer.Side.Value + " side refused to stop: " + answer.Error);
                }

                sides.Add(new SideStopView(peer.Side.Value, answer.Value));
            }

            http.Response.OnCompleted(() =>
            {
                lifetime.StopApplication();
                permit.Dispose();
                return Task.CompletedTask;
            });
            releaseInHandler = false;
            return peers is null ? Results.Ok(new { stopped = true }) : Results.Ok(new { stopped = true, sides });
        }
        finally
        {
            if (releaseInHandler)
            {
                closedAdmission?.ReopenAdmission();
                permit.Dispose();
            }
        }
    }

    internal sealed record SideStopView(string Side, string Detail);

    private static async Task<bool> JournalOpenAsync(
        ClaudeCodeAccountRotationConfiguration configuration,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        if (configuration.Role == RotationRole.Follower)
        {
            return await services.GetRequiredService<ImportJournal>().ReadOpenAsync(cancellationToken) is not null;
        }

        return await LeaderJournalOpenAsync(services, cancellationToken);
    }

    internal static async Task<bool> LeaderJournalOpenAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        await services.GetRequiredService<SwitchJournal>().ReadOpenAsync(cancellationToken) is not null
        || await services.GetRequiredService<WslSwitchJournal>().ReadOpenAsync(cancellationToken) is not null
        || await services.GetRequiredService<RemoteSwitchJournal>().ReadOpenAsync(cancellationToken) is not null;
}
