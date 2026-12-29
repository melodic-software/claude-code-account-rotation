using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using static ClaudeCodeAccountRotation.App.Endpoints.EndpointRefusals;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal delegate Task CiRoleWaitDelay(TimeSpan ceiling, CancellationToken cancellationToken);

internal static class RefreshEndpoints
{
    public static readonly TimeSpan CiRoleWait = TimeSpan.FromMinutes(3);

    internal sealed record CiRoleRefreshServices(
        QuotaRefreshWorker Worker,
        QuotaState State,
        RosterFile RosterFile,
        CiRoleWaitDelay Delay,
        TimeProvider Clock);

    internal sealed record RateLimitHookServices(
        QuotaRefreshWorker Worker,
        QuotaState State,
        RefreshBudget Budget,
        ClaudeStateFile StateFile,
        TimeProvider Clock);

    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        RouteGroupBuilder mutations = routes.MapGroup("/api").AddEndpointFilter<SameOriginMutationFilter>();

        mutations.MapPost("/refresh", static async (
            bool? wait,
            HttpContext http,
            CancellationToken cancellationToken) =>
                await RefreshAllAsync(http.RequestServices, wait == true, cancellationToken));

        mutations.MapPost("/refresh/ci-roles", static async (
            bool? wait,
            bool? all,
            [AsParameters] CiRoleRefreshServices services,
            CancellationToken cancellationToken) =>
        {
            (QuotaRefreshWorker worker, QuotaState state, RosterFile rosterFile, CiRoleWaitDelay delay, TimeProvider timeProvider) = services;
            if (wait != true)
            {
                return Start(worker, state, timeProvider, RefreshRequest.CiRoleAccounts);
            }

            if (Claim(worker, state, timeProvider, RefreshRequest.CiRoleAccounts) is IResult refused)
            {
                return refused;
            }

            (bool finished, long elapsedMs, int waitLimitSeconds) = await WaitBoundedAsync(
                state,
                CiRoleWait,
                delay,
                timeProvider,
                cancellationToken);

            return Results.Json(
                CiUsageReport.For(
                    finished,
                    await rosterFile.ReadAsync(cancellationToken),
                    state,
                    timeProvider.GetUtcNow(),
                    all == true) with
                {
                    ElapsedMs = elapsedMs,
                    WaitLimitSeconds = waitLimitSeconds,
                },
                statusCode: finished ? StatusCodes.Status200OK : StatusCodes.Status202Accepted);
        });

        mutations.MapPost("/accounts/{email}/refresh", static async (
            string email,
            bool? wait,
            HttpContext http,
            CancellationToken cancellationToken) =>
        {
            Result<AccountEmail, string> target = AccountEmail.Parse(email);
            return target.IsFailure
                ? Results.BadRequest(new { error = target.Error })
                : await RefreshAccountAsync(target.Value, http.RequestServices, cancellationToken, wait == true);
        });

        mutations.MapPost("/hooks/rate-limit", static async (
            [AsParameters] RateLimitHookServices services,
            CancellationToken cancellationToken) =>
        {
            (QuotaRefreshWorker worker, QuotaState state, RefreshBudget budget, ClaudeStateFile stateFile, TimeProvider timeProvider) = services;
            if ((await stateFile.ReadAccountBlockAsync(cancellationToken))?.Email is not AccountEmail live)
            {
                return Refused("NoLiveAccount", "No account is logged in on this side");
            }

            DateTimeOffset now = timeProvider.GetUtcNow();
            return new[] { budget.GapRemaining(live), budget.LockedOutFor(live), state.LockedUntil(now) - now }.Max() is TimeSpan wait
                ? Refused("RateLimited", RefreshMessages.RateLimited(wait))
                : Start(worker, state, timeProvider, RefreshRequest.One(live));
        });
    }

    public static readonly TimeSpan DefaultBoundedWait = TimeSpan.FromSeconds(45);

    internal static async Task<IResult> RefreshAllAsync(
        IServiceProvider provider,
        bool wait,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        QuotaRefreshWorker worker = provider.GetRequiredService<QuotaRefreshWorker>();
        QuotaState state = provider.GetRequiredService<QuotaState>();
        TimeProvider timeProvider = provider.GetRequiredService<TimeProvider>();

        if (!wait)
        {
            return Start(worker, state, timeProvider, RefreshRequest.All);
        }

        if (Claim(worker, state, timeProvider, RefreshRequest.All) is IResult refused)
        {
            return refused;
        }

        CiRoleWaitDelay? delay = provider.GetService<CiRoleWaitDelay>();
        (bool finished, long elapsedMs, int waitLimitSeconds) = await WaitBoundedAsync(
            state,
            DefaultBoundedWait,
            delay,
            timeProvider,
            cancellationToken);
        return Results.Json(
            new
            {
                started = true,
                finished,
                elapsedMs,
                waitLimitSeconds,
                summary = state.LastPassSummary?.ToDictionary(static pair => pair.Key.ToString(), static pair => pair.Value),
            },
            statusCode: finished ? StatusCodes.Status200OK : StatusCodes.Status202Accepted);
    }

    internal static async Task<IResult> RefreshAccountAsync(
        AccountEmail target,
        IServiceProvider provider,
        CancellationToken cancellationToken,
        bool wait = false)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ClaudeStateFile stateFile = provider.GetRequiredService<ClaudeStateFile>();
        ProfileFolderStore profiles = provider.GetRequiredService<ProfileFolderStore>();
        RosterFile rosterFile = provider.GetRequiredService<RosterFile>();
        if (!await KnownAsync(target, stateFile, profiles, rosterFile, cancellationToken))
        {
            return Results.NotFound(new { error = "This machine has no account called " + target.Value + "." });
        }

        QuotaRefreshWorker worker = provider.GetRequiredService<QuotaRefreshWorker>();
        QuotaState state = provider.GetRequiredService<QuotaState>();
        TimeProvider timeProvider = provider.GetRequiredService<TimeProvider>();
        if (!wait)
        {
            return Start(worker, state, timeProvider, RefreshRequest.One(target));
        }

        if (Claim(worker, state, timeProvider, RefreshRequest.One(target)) is IResult refused)
        {
            return refused;
        }

        CiRoleWaitDelay? delay = provider.GetService<CiRoleWaitDelay>();
        (bool finished, long elapsedMs, int waitLimitSeconds) = await WaitBoundedAsync(
            state,
            DefaultBoundedWait,
            delay,
            timeProvider,
            cancellationToken);
        RefreshOutcome? outcome = state.OutcomeFor(target);
        return Results.Json(
            new
            {
                started = true,
                finished,
                elapsedMs,
                waitLimitSeconds,
                email = target.Value,
                refresh = DashboardAssembler.Refresh(outcome),
            },
            statusCode: finished ? StatusCodes.Status200OK : StatusCodes.Status202Accepted);
    }

    private static async Task<(bool Finished, long ElapsedMs, int WaitLimitSeconds)> WaitBoundedAsync(
        QuotaState state,
        TimeSpan limit,
        CiRoleWaitDelay? delay,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        Task run = state.CurrentRun;
        long started = timeProvider.GetTimestamp();
        using var ceiling = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task timeoutTask = delay is null ? Task.Delay(limit, ceiling.Token) : delay(limit, ceiling.Token);
        bool finished = await Task.WhenAny(run, timeoutTask) == run;
        await ceiling.CancelAsync();
        long elapsedMs = Math.Max(0L, (long)timeProvider.GetElapsedTime(started).TotalMilliseconds);
        int waitLimitSeconds = (int)Math.Ceiling(limit.TotalSeconds);
        return (finished, elapsedMs, waitLimitSeconds);
    }

    internal static IResult Start(QuotaRefreshWorker worker, QuotaState state, TimeProvider timeProvider, RefreshRequest request) =>
        Claim(worker, state, timeProvider, request)
            ?? Results.Json(new { started = true }, statusCode: StatusCodes.Status202Accepted);

    internal static IResult? Claim(QuotaRefreshWorker worker, QuotaState state, TimeProvider timeProvider, RefreshRequest request)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        if (state.LockedUntil(now) is DateTimeOffset until)
        {
            return Refused("RateLimited", RefreshMessages.RateLimited(until - now));
        }

        return worker.TryStart(request) ? null : Refused("RefreshInProgress", "A refresh is already running");
    }

    internal static async Task<bool> KnownAsync(
        AccountEmail account,
        ClaudeStateFile stateFile,
        ProfileFolderStore profiles,
        RosterFile rosterFile,
        CancellationToken cancellationToken)
    {
        if ((await stateFile.ReadAccountBlockAsync(cancellationToken))?.Email == account)
        {
            return true;
        }

        IReadOnlyList<ParkedProfile> parked = await profiles.ListAsync(cancellationToken);
        return parked.Any(profile => profile.Email == account)
            || (await rosterFile.ReadAsync(cancellationToken)).Find(account) is not null;
    }
}
