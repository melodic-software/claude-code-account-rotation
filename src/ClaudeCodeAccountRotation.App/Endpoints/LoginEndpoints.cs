using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using static ClaudeCodeAccountRotation.App.Endpoints.EndpointRefusals;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal static class LoginEndpoints
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        RouteGroupBuilder mutations = routes.MapGroup("/api").AddEndpointFilter<SameOriginMutationFilter>();

        mutations.MapPost("/accounts/{email}/login", static async (
            HttpRequest httpRequest,
            string email,
            // Nullable: a minimal-API `bool` is required, and callers that predate this flag send no query.
            // https://learn.microsoft.com/en-us/aspnet/core/fundamentals/minimal-apis/parameter-binding#optional-parameters
            bool? supersede,
            bool? replace,
            string? browserTarget,
            [AsParameters] LoginServices services,
            CancellationToken cancellationToken) =>
            await StartAsync(httpRequest, email, new LoginStartOptions(supersede == true, replace == true, browserTarget), services, cancellationToken));

        mutations.MapPost("/login-sessions/{id}/cancel", static (
            string id,
            ILoginSessionRunner runner) =>
            runner.Cancel(new LoginSessionId(id)) is LoginSession session
                ? Results.Ok(View(session, browserError: null))
                : Results.NotFound(new { error = "no login session with that id is running" }));

        mutations.MapPost("/login-sessions/{id}/code", static async (
            string id,
            JsonObject body,
            ILoginSessionRunner runner,
            CancellationToken cancellationToken) =>
        {
            ArgumentNullException.ThrowIfNull(body);
            LoginSessionId session = new(id);
            if (runner.Status(session) is null)
            {
                return Results.NotFound(new { error = "no login session with that id is running" });
            }

            string code = body["code"] is JsonValue value && value.TryGetValue(out string? text) ? text : string.Empty;
            Result<LoginSession, string> submitted = await runner.SubmitCodeAsync(session, code, cancellationToken);
            return submitted.IsFailure
                ? Refused("CodeRefused", submitted.Error)
                : Results.Ok(View(submitted.Value, browserError: null));
        });

        routes.MapGet("/api/login-sessions/{id}", static (string id, ILoginSessionRunner runner) =>
            runner.Status(new LoginSessionId(id)) is LoginSession session
                ? Results.Ok(View(session, browserError: null))
                : Results.NotFound(new { error = "no login session with that id is running" }));
    }

    internal sealed record LoginServices(
        RosterFile RosterFile,
        ProfileFolderStore Profiles,
        ClaudeStateFile StateFile,
        ILoginSessionRunner Runner,
        IBrowserLauncher Browsers,
        SharedStoreSlots Slots,
        WslSwitch Coordinator,
        TimeProvider Clock);

    private sealed record LoginStartOptions(bool Supersede, bool Replace, string? BrowserTarget);

    private static async Task<IResult> StartAsync(
        HttpRequest httpRequest,
        string email,
        LoginStartOptions options,
        LoginServices services,
        CancellationToken cancellationToken)
    {
        Result<BrowserTarget, string> targetBrowser = await ResolveBrowserTargetAsync(httpRequest, options.BrowserTarget, cancellationToken);
        if (targetBrowser.IsFailure)
        {
            return Results.BadRequest(new { error = targetBrowser.Error });
        }

        Result<AccountEmail, string> parsed = AccountEmail.Parse(email);
        if (parsed.IsFailure)
        {
            return Results.BadRequest(new { error = parsed.Error });
        }

        AccountEmail target = parsed.Value;
        RosterEntry? entry = (await services.RosterFile.ReadAsync(cancellationToken)).Find(target);
        if (entry is null)
        {
            return NotOnRosterForBrowser(target);
        }

        if ((await services.StateFile.ReadAccountBlockAsync(cancellationToken))?.Email == target)
        {
            return Refused("AccountIsLive", "That account is already logged in on this machine; switch away from it before logging it in again.");
        }

        ParkedProfile folder = await services.Profiles.EnsureFolderAsync(target, cancellationToken);

        AccountEmail? liveAccount = (await services.StateFile.ReadAccountBlockAsync(cancellationToken))?.Email;
        SlotSnapshot? slot = await services.Slots.ReadAsync(target, folder.FolderPath, folder.HasCredentials, new WindowsHold(liveAccount, null), cancellationToken);
        if (slot is { State: SlotState.InTransit })
        {
            return Refused("SlotInTransit", "A hand-off for that account is in flight; nothing may log it in again until that settles.");
        }

        if (slot is { State: SlotState.HeldElsewhere, Record: HolderRecord held })
        {
            if (await SupersedeRefusalAsync(held, options.Supersede, services, httpRequest.HttpContext.RequestServices, cancellationToken) is IResult refused)
            {
                return refused;
            }

            await services.Slots.SupersedeAsync(folder.FolderPath, held with { Since = services.Clock.GetUtcNow() }, cancellationToken);
        }

        Result<LoginSession, string> started = await services.Runner.StartAsync(target, folder.FolderPath, options.Replace, cancellationToken);
        if (started.IsFailure)
        {
            string refusalCode = ClaudeCliLoginSessionRunner.IsAlreadyRunningError(started.Error)
                ? "LoginInProgress"
                : "LoginCouldNotStart";
            return Refused(refusalCode, started.Error);
        }

        LoginSession session = started.Value;
        string? browserError = targetBrowser.Value == BrowserTarget.Caller ? null : OpenSignIn(services.Browsers, entry, session);
        return Results.Ok(View(session, browserError));
    }

    private static async Task<IResult?> SupersedeRefusalAsync(
        HolderRecord held,
        bool supersede,
        LoginServices services,
        IServiceProvider provider,
        CancellationToken cancellationToken)
    {
        string holderLocation = held.Machine is MachineId remoteMachine && !services.Slots.IsLocalMachineHolder(held)
            ? remoteMachine.Value + "/" + held.Side.Value
            : "The " + held.Side.Value + " side";
        if (!supersede)
        {
            return Refused("HeldByOtherSide", holderLocation + " holds that account; switch it away there first, or log in again here to supersede the family it holds.");
        }

        RemotePeerSwitch remoteCoordinator = provider.GetRequiredService<RemotePeerSwitch>();
        return await CheckHolderAvailabilityAsync(held, services.Slots, services.Coordinator, remoteCoordinator, cancellationToken) switch
        {
            HolderAvailability.Online =>
                Refused("SideIsOnline", holderLocation + " is answering, so switch that account away there instead; superseding it would make a second token family for no reason."),
            HolderAvailability.Unreachable =>
                Refused("RemoteUnreachable", holderLocation + " could not be reached to confirm it is offline; restore connectivity or switch that account away there before superseding."),
            _ => null,
        };
    }

    private enum HolderAvailability
    {
        Online,
        Offline,
        Unreachable,
    }

    private static async Task<HolderAvailability> CheckHolderAvailabilityAsync(
        HolderRecord held,
        SharedStoreSlots slots,
        WslSwitch localCoordinator,
        RemotePeerSwitch remoteCoordinator,
        CancellationToken cancellationToken)
    {
        if (!slots.IsLocalMachineHolder(held) && held.Machine is MachineId remoteMachine)
        {
            Result<RemoteMachineStatus, string> status = await remoteCoordinator.ReadDashboardAsync(remoteMachine, cancellationToken);
            if (status.IsFailure)
            {
                return HolderAvailability.Unreachable;
            }

            return status.Value.Sides.Any(side =>
                string.Equals(side.Side, held.Side.Value, StringComparison.OrdinalIgnoreCase) && side.Online)
                ? HolderAvailability.Online
                : HolderAvailability.Offline;
        }

        return (await localCoordinator.ReadSideAsync(held.Side, cancellationToken)).Online
            ? HolderAvailability.Online
            : HolderAvailability.Offline;
    }

    private static async Task<Result<BrowserTarget, string>> ResolveBrowserTargetAsync(
        HttpRequest request,
        string? queryValue,
        CancellationToken cancellationToken)
    {
        if (queryValue is not null)
        {
            return BrowserTargetParser.Parse(queryValue);
        }

        if (request.ContentLength == 0 || !request.HasJsonContentType())
        {
            return Result<BrowserTarget, string>.Success(BrowserTarget.Local);
        }

        string rawBody;
        using (StreamReader reader = new(request.Body, leaveOpen: true))
        {
            rawBody = await reader.ReadToEndAsync(cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(rawBody))
        {
            return Result<BrowserTarget, string>.Success(BrowserTarget.Local);
        }

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(rawBody);
        }
        catch (System.Text.Json.JsonException)
        {
            return Result<BrowserTarget, string>.Failure("request body must be valid JSON");
        }

        if (parsed is not JsonObject body || !body.TryGetPropertyValue("browserTarget", out JsonNode? node) || node is null)
        {
            return Result<BrowserTarget, string>.Success(BrowserTarget.Local);
        }

        if (node is not JsonValue value || !value.TryGetValue(out string? text))
        {
            return Result<BrowserTarget, string>.Failure("browser target must be \"local\" or \"caller\"");
        }

        return BrowserTargetParser.Parse(text);
    }

    internal static string? OpenSignIn(IBrowserLauncher browsers, RosterEntry entry, LoginSession session) =>
        entry.Browser is BrowserFamily browser
            ? browsers.Launch(browser, entry.BrowserProfileDirectory, session.SignInUrl!).Match<string?>(static _ => null, static error => error)
            : "no browser is mapped to this account; open the sign-in URL yourself, or map one with Edit.";

    internal static LoginSessionView View(LoginSession session, string? browserError) => new(
        session.Id.Value,
        session.Email.Value,
        session.State.ToString(),
        session.Message,
        session.SignInUrl?.AbsoluteUri,
        browserError,
        session.ExpiresAt,
        session.SessionFamily?.Value);
}
