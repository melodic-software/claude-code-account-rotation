using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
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

namespace ClaudeCodeAccountRotation.App.Endpoints;

/// <summary>
/// Browser-assisted login: the three calls that get an account the machine has
/// never seen onto the machine without a terminal.
/// <para>
/// Start runs the CLI under the account's own folder, captures the sign-in URL
/// it prints, and opens that URL in the browser profile the roster maps to the
/// account, so ten accounts do not fight over one signed-in browser profile. A
/// browser that could not be opened is reported beside the URL rather than
/// failing the login: the operator can still paste the URL.
/// </para>
/// <para>
/// The code call carries the one-time code in the body and hands it to the
/// child's standard input. It is never echoed back, never logged, and never an
/// argument.
/// </para>
/// </summary>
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
            string? browserTarget,
            RosterFile rosterFile,
            ProfileFolderStore profiles,
            ClaudeStateFile stateFile,
            ILoginSessionRunner runner,
            IBrowserLauncher browsers,
            SharedStoreSlots slots,
            WslSwitch coordinator,
            TimeProvider clock,
            CancellationToken cancellationToken) =>
        {
            Result<BrowserTarget, string> targetBrowser = await ResolveBrowserTargetAsync(httpRequest, browserTarget, cancellationToken);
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
            RosterEntry? entry = (await rosterFile.ReadAsync(cancellationToken)).Find(target);
            if (entry is null)
            {
                return Refused("NotOnRoster", target.Value + " is not on the roster; add it first so its browser mapping is known.");
            }

            if ((await stateFile.ReadAccountBlockAsync(cancellationToken))?.Email == target)
            {
                return Refused("AccountIsLive", "That account is already logged in on this machine; switch away from it before logging it in again.");
            }

            ParkedProfile folder = await profiles.EnsureFolderAsync(target, cancellationToken);

            AccountEmail? liveAccount = (await stateFile.ReadAccountBlockAsync(cancellationToken))?.Email;
            SlotSnapshot? slot = await slots.ReadAsync(target, folder.FolderPath, folder.HasCredentials, new WindowsHold(liveAccount, null), cancellationToken);
            if (slot is { State: SlotState.InTransit })
            {
                return Refused("SlotInTransit", "A hand-off for that account is in flight; nothing may log it in again until that settles.");
            }

            if (slot is { State: SlotState.HeldElsewhere, Record: HolderRecord held })
            {
                string holderLocation = held.Machine is MachineId remoteMachine && !slots.IsLocalMachineHolder(held)
                    ? remoteMachine.Value + "/" + held.Side.Value
                    : "The " + held.Side.Value + " side";
                if (supersede != true)
                {
                    return Refused("HeldByOtherSide", holderLocation + " holds that account; switch it away there first, or log in again here to supersede the family it holds.");
                }

                RemotePeerSwitch remoteCoordinator = httpRequest.HttpContext.RequestServices.GetRequiredService<RemotePeerSwitch>();
                RemotePeerRegistry peerRegistry = httpRequest.HttpContext.RequestServices.GetRequiredService<RemotePeerRegistry>();
                HolderAvailability availability = await CheckHolderAvailabilityAsync(held, slots, coordinator, remoteCoordinator, peerRegistry, cancellationToken);
                if (availability == HolderAvailability.Online)
                {
                    return Refused("SideIsOnline", holderLocation + " is answering, so switch that account away there instead; superseding it would make a second token family for no reason.");
                }

                if (availability == HolderAvailability.Unreachable)
                {
                    return Refused("RemoteUnreachable", holderLocation + " could not be reached to confirm it is offline; restore connectivity or switch that account away there before superseding.");
                }

                await slots.SupersedeAsync(folder.FolderPath, held with { Since = clock.GetUtcNow() }, cancellationToken);
            }

            Result<LoginSession, string> started = await runner.StartAsync(target, folder.FolderPath, cancellationToken);
            if (started.IsFailure)
            {
                return Refused("LoginCouldNotStart", started.Error);
            }

            LoginSession session = started.Value;
            string? browserError = null;
            if (targetBrowser.Value != BrowserTarget.Caller)
            {
                browserError = entry.Browser is BrowserFamily browser
                    ? browsers.Launch(browser, entry.BrowserProfileDirectory, session.SignInUrl!).Match<string?>(static _ => null, static error => error)
                    : "no browser is mapped to this account; open the sign-in URL yourself, or map one with Edit.";
            }

            return Results.Ok(View(session, browserError));
        });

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
        RemotePeerRegistry peerRegistry,
        CancellationToken cancellationToken)
    {
        if (!slots.IsLocalMachineHolder(held) && held.Machine is MachineId remoteMachine)
        {
            if (peerRegistry.ForMachine(remoteMachine) is null)
            {
                return HolderAvailability.Offline;
            }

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

    private static LoginSessionView View(LoginSession session, string? browserError) => new(
        session.Id.Value,
        session.Email.Value,
        session.State.ToString(),
        session.Message,
        session.SignInUrl?.AbsoluteUri,
        browserError,
        session.ExpiresAt,
        session.SessionFamily?.Value);

    private static IResult Refused(string refusal, string message) =>
        Results.Json(new SwitchRefusalView(refusal, message), statusCode: StatusCodes.Status409Conflict);
}
