using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using static ClaudeCodeAccountRotation.App.Endpoints.EndpointRefusals;

namespace ClaudeCodeAccountRotation.App.Endpoints;

/// <summary>Waits out <see cref="RefreshEndpoints.CiRoleWait"/>. Its own type, so a test can end the wait.</summary>
internal delegate Task CiRoleWaitDelay(TimeSpan ceiling, CancellationToken cancellationToken);

/// <summary>
/// The ways a refresh starts: every account, every account backing a CI role,
/// one card's button, or the
/// Claude Code <c>StopFailure</c> hook with matcher <c>rate_limit</c>, whose
/// payload names no account and so reads this side's live one.
/// <para>
/// All answer at once and start nothing themselves. The pass is a credential
/// operation that outlives its request — a browser navigating away mid-rotation
/// would strand a pair — so the route hands the work to the hosted worker and
/// returns 202, and the page's existing ten-second poll watches each card land
/// through <c>GET /api/dashboard</c>. The CI-role route's <c>?wait=true</c>
/// is the one exception, and it waits on the worker's pass rather than running it.
/// </para>
/// <para>
/// Every refusal is 409 with a refusal token, the shape every refusal on this
/// page takes, and never 429: the page has no 429 handling and a lockout is this
/// tool declining to send, not the endpoint declining to answer.
/// </para>
/// </summary>
internal static class RefreshEndpoints
{
    /// <summary>
    /// How long <c>?wait=true</c> holds the request. A CI-role account's turn is
    /// at worst a token refresh and a usage read of
    /// <see cref="Adapters.Http.AnthropicEndpoints.RequestTimeout"/> each, plus
    /// the gate wait and the spacing, so about 45 seconds: this covers four such
    /// accounts all at their worst, and an ordinary pass ends in seconds.
    /// </summary>
    public static readonly TimeSpan CiRoleWait = TimeSpan.FromMinutes(3);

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
            QuotaRefreshWorker worker,
            QuotaState state,
            RosterFile rosterFile,
            CiRoleWaitDelay delay,
            TimeProvider timeProvider,
            CancellationToken cancellationToken) =>
        {
            if (wait != true)
            {
                return Start(worker, state, timeProvider, RefreshRequest.CiRoleAccounts);
            }

            if (Claim(worker, state, timeProvider, RefreshRequest.CiRoleAccounts) is IResult refused)
            {
                return refused;
            }

            Task run = state.CurrentRun;
            using var ceiling = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bool finished = await Task.WhenAny(run, delay(CiRoleWait, ceiling.Token)) == run;
            await ceiling.CancelAsync();

            return Results.Json(
                CiUsageReport.For(finished, await rosterFile.ReadAsync(cancellationToken), state, timeProvider.GetUtcNow(), all == true),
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
            QuotaRefreshWorker worker,
            QuotaState state,
            RefreshBudget budget,
            ClaudeStateFile stateFile,
            TimeProvider timeProvider,
            CancellationToken cancellationToken) =>
        {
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

        Task run = state.CurrentRun;
        using var ceiling = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CiRoleWaitDelay? delay = provider.GetService<CiRoleWaitDelay>();
        Task timeoutTask = delay is null ? Task.Delay(DefaultBoundedWait, ceiling.Token) : delay(DefaultBoundedWait, ceiling.Token);
        bool finished = await Task.WhenAny(run, timeoutTask) == run;
        await ceiling.CancelAsync();
        return Results.Json(
            new
            {
                started = true,
                finished,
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

        Task run = state.CurrentRun;
        using var ceiling = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CiRoleWaitDelay? delay = provider.GetService<CiRoleWaitDelay>();
        Task timeoutTask = delay is null ? Task.Delay(DefaultBoundedWait, ceiling.Token) : delay(DefaultBoundedWait, ceiling.Token);
        bool finished = await Task.WhenAny(run, timeoutTask) == run;
        await ceiling.CancelAsync();
        RefreshOutcome? outcome = state.OutcomeFor(target);
        return Results.Json(
            new
            {
                started = true,
                finished,
                email = target.Value,
                refresh = DashboardAssembler.Refresh(outcome),
            },
            statusCode: finished ? StatusCodes.Status200OK : StatusCodes.Status202Accepted);
    }

    /// <summary>
    /// The lockout first, then the claim. A lockout means every read the pass
    /// would make is already refused, so starting one would burn the single run
    /// slot on a pass that sends nothing.
    /// </summary>
    internal static IResult Start(QuotaRefreshWorker worker, QuotaState state, TimeProvider timeProvider, RefreshRequest request) =>
        Claim(worker, state, timeProvider, request)
            ?? Results.Json(new { started = true }, statusCode: StatusCodes.Status202Accepted);

    /// <summary>Starts the pass, or returns the 409 that says why not.</summary>
    internal static IResult? Claim(QuotaRefreshWorker worker, QuotaState state, TimeProvider timeProvider, RefreshRequest request)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        if (state.LockedUntil(now) is DateTimeOffset until)
        {
            return Refused("RateLimited", RefreshMessages.RateLimited(until - now));
        }

        return worker.TryStart(request) ? null : Refused("RefreshInProgress", "A refresh is already running");
    }

    /// <summary>
    /// Whether this machine knows the account at all: it is the live one, it has
    /// a profile folder, or the roster names it. A roster entry with no folder
    /// counts, because its card exists and its Refresh button must answer with
    /// "no credentials" rather than with a 404 the page has no card to attach.
    /// </summary>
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
