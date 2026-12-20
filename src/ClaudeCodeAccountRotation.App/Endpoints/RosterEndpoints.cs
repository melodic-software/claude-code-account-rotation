using System.Globalization;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Endpoints;

/// <summary>
/// Add, edit, remove, and adopt-live: everything the operator needs to get the
/// other nine accounts onto this machine without editing a file by hand.
/// <para>
/// Only Max accounts join. The tier is read from the CLI under the account's
/// own folder and from the folder's account block; a Team or Enterprise seat is
/// refused with its reason, because that seat exposes no usage buckets and is
/// never rotated. An account with nothing to read yet joins as "needs login"
/// and is judged again once it has a login.
/// </para>
/// <para>
/// Removal runs <c>claude auth logout</c> by default (<c>?logout=true</c>).
/// Whether <c>claude auth logout</c> revokes a claude.ai refresh token
/// server-side is not documented, so the token may stay valid until it expires;
/// running logout still clears the CLI's own local credential state before the
/// folder is deleted, and a failed logout refuses the delete rather than
/// silently skipping it. <c>?logout=false</c> is the operator's deliberate
/// override: the folder goes and the response says no logout was run. A folder
/// that holds no pair skips the logout entirely; there is nothing to log out
/// of. The logout and the folder deletion are each logged with the account and
/// the outcome, and neither line carries the token or the logout's own
/// diagnostic. A folder whose pair is stranded in recovery is put back first,
/// so the logout runs against the lineage that is actually alive.
/// </para>
/// </summary>
internal static partial class RosterEndpoints
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        RouteGroupBuilder mutations = routes.MapGroup("/api").AddEndpointFilter<SameOriginMutationFilter>();

        mutations.MapPost("/accounts", static async (
            JsonObject body,
            RosterFile rosterFile,
            ProfileFolderStore profiles,
            ClaudeStateFile stateFile,
            IClaudeCliAuthStatus cli,
            ClaudeCodeAccountRotationConfiguration configuration,
            SubscriptionTierPolicy tierPolicy,
            LaneCatalogStore laneCatalog,
            CancellationToken cancellationToken) =>
        {
            ArgumentNullException.ThrowIfNull(body);
            Result<AccountEmail, string> parsed = AccountEmail.Parse(Text(body, "email") ?? string.Empty);
            if (parsed.IsFailure)
            {
                return Results.BadRequest(new { error = parsed.Error });
            }

            AccountEmail email = parsed.Value;

            if ((await rosterFile.ReadAsync(cancellationToken)).Find(email) is not null)
            {
                return Refused("AlreadyOnRoster", email.Value + " is already on the roster.");
            }

            Result<BrowserFamily?, string> browser = ParseBrowser(body, "browser");
            if (browser.IsFailure)
            {
                return Results.BadRequest(new { error = browser.Error });
            }

            Result<string?, string> directory = ParseProfileDirectory(body);
            if (directory.IsFailure)
            {
                return Results.BadRequest(new { error = directory.Error });
            }

            TierJudgeContext judgeContext = new(profiles, stateFile, cli, configuration, tierPolicy);
            (SubscriptionTierVerdict verdict, string? reason) = await JudgeAsync(email, judgeContext, cancellationToken);
            if (verdict == SubscriptionTierVerdict.Refused)
            {
                return Refused("NotAMaxAccount", reason!);
            }

            ParkedProfile folder = await profiles.EnsureFolderAsync(email, cancellationToken);
            RosterEntry entry = new(
                email,
                Text(body, "alias"),
                browser.Value,
                directory.Value,
                Paused: false,
                Text(body, "notes"));
            bool added = false;
            await rosterFile.UpdateAsync(
                roster =>
                {
                    added = roster.Find(email) is null;
                    return added ? roster.With(entry) : roster;
                },
                cancellationToken);
            if (!added)
            {
                return Refused("AlreadyOnRoster", email.Value + " is already on the roster.");
            }

            return Results.Ok(new AccountCardView(
                email.Value,
                IsLive: false,
                folder.HasCredentials,
                folder.FolderPath,
                UsageView.Unread,
                UsageNote: null,
                RefreshStateView.Idle,
                DashboardAssembler.View(entry, laneCatalog.IsKeyedNow)));
        });

        routes.MapGet("/api/lane-history", static async (
            string? since,
            RosterFile rosterFile,
            CancellationToken cancellationToken) =>
        {
            DateTimeOffset? from = null;
            if (since is not null)
            {
                if (!DateTimeOffset.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsedSince))
                {
                    return Results.BadRequest(new { error = "since must be a date or an ISO 8601 time" });
                }

                from = parsedSince;
            }

            IReadOnlyList<LaneHistoryEntry> entries = await rosterFile.History.ReadAsync(from, cancellationToken);
            return Results.Ok(new JsonArray([.. entries.Select(static entry => (JsonNode)entry.ToJson())]));
        });

        mutations.MapPatch("/accounts/{email}", static async (
            string email,
            JsonObject body,
            HttpContext http,
            [AsParameters] PatchServices services,
            CancellationToken cancellationToken) =>
        {
            if (EdgeProxyEndpoints.IsEdge(http))
            {
                Result<AccountEmail, string> parsed = AccountEmail.Parse(email);
                return parsed.IsFailure
                    ? Results.BadRequest(new { error = parsed.Error })
                    : await EdgeProxyEndpoints.ProxyJsonMutationAsync("PATCH", "/api/peer/v2/accounts/" + Uri.EscapeDataString(parsed.Value.Value), body, http);
            }

            return await PatchAccountAsync(email, body, services, cancellationToken);
        });

        mutations.MapDelete("/accounts/{email}", static async (
            string email,
            bool? logout,
            bool? keepStoredKey,
            HttpContext http,
            CancellationToken cancellationToken) =>
        {
            if (EdgeProxyEndpoints.IsEdge(http))
            {
                Result<AccountEmail, string> parsed = AccountEmail.Parse(email);
                return parsed.IsFailure
                    ? Results.BadRequest(new { error = parsed.Error })
                    : await EdgeProxyEndpoints.ProxyJsonMutationAsync(
                        "DELETE",
                        "/api/peer/v2/accounts/" + Uri.EscapeDataString(parsed.Value.Value),
                        null,
                        http);
            }

            return await DeleteAccountAsync(email, logout, keepStoredKey, http.RequestServices, cancellationToken);
        });

        mutations.MapPost("/accounts/{email}/adopt-live", static async (
            string email,
            RosterFile rosterFile,
            ProfileFolderStore profiles,
            ClaudeStateFile stateFile,
            IClaudeCliAuthStatus cli,
            ClaudeCodeAccountRotationConfiguration configuration,
            SubscriptionTierPolicy tierPolicy,
            LaneCatalogStore laneCatalog,
            CancellationToken cancellationToken) =>
        {
            Result<AccountEmail, string> parsed = AccountEmail.Parse(email);
            if (parsed.IsFailure)
            {
                return Results.BadRequest(new { error = parsed.Error });
            }

            OAuthAccountBlock? liveAccount = await stateFile.ReadAccountBlockAsync(cancellationToken);
            if (liveAccount?.Email is not AccountEmail live)
            {
                return Refused("NoLiveAccount", "The state file names no live account to adopt.");
            }

            if (live != parsed.Value)
            {
                return Refused("NotTheLiveAccount", "The live account is " + live.Value + ", not " + parsed.Value.Value + ".");
            }

            Result<ClaudeAuthStatus, string> status = await cli.ReadAsync(configuration.LiveConfigDirectory, cancellationToken);
            (SubscriptionTierVerdict verdict, string? reason) = tierPolicy.Evaluate(status.IsSuccess ? status.Value : null, liveAccount);
            if (verdict == SubscriptionTierVerdict.Refused)
            {
                return Refused("NotAMaxAccount", reason!);
            }

            RosterEntry entry = new(live);
            await rosterFile.UpdateAsync(
                roster =>
                {
                    entry = roster.Find(live) ?? new RosterEntry(live);
                    return roster.With(entry);
                },
                cancellationToken);
            return Results.Ok(new AccountCardView(
                live.Value,
                IsLive: true,
                HasCredentials: true,
                profiles.FolderPathFor(live),
                UsageView.Unread,
                UsageNote: null,
                RefreshStateView.Idle,
                DashboardAssembler.View(entry, laneCatalog.IsKeyedNow)));
        });
    }

    internal static async Task<IResult> DeleteAccountAsync(
        string email,
        bool? logout,
        bool? keepStoredKey,
        IServiceProvider provider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        RosterFile rosterFile = provider.GetRequiredService<RosterFile>();
        ProfileFolderStore profiles = provider.GetRequiredService<ProfileFolderStore>();
        ClaudeStateFile stateFile = provider.GetRequiredService<ClaudeStateFile>();
        IClaudeCliLogout cli = provider.GetRequiredService<IClaudeCliLogout>();
        ILoginSessionRunner logins = provider.GetRequiredService<ILoginSessionRunner>();
        ISessionFamilyLoginRunner sessionLogins = provider.GetRequiredService<ISessionFamilyLoginRunner>();
        CredentialMutationGate gate = provider.GetRequiredService<CredentialMutationGate>();
        RecoveryFiles recovery = provider.GetRequiredService<RecoveryFiles>();
        SharedStoreSlots slots = provider.GetRequiredService<SharedStoreSlots>();
        SwitchOptions options = provider.GetRequiredService<SwitchOptions>();
        ISecretStore secrets = provider.GetRequiredService<ISecretStore>();
        ILogger logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(RosterEndpoints).FullName!);

        Result<AccountEmail, string> parsed = AccountEmail.Parse(email);
        if (parsed.IsFailure)
        {
            return Results.BadRequest(new { error = parsed.Error });
        }

        AccountEmail target = parsed.Value;
        IDisposable? permit = null;
        try
        {
            try
            {
                permit = await gate.AcquireAsync(options.MutationGateTimeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                return Refused("MutationInProgress", "Another credential change is in progress; try the removal again in a moment.");
            }

            if ((await stateFile.ReadAccountBlockAsync(cancellationToken))?.Email == target)
            {
                return Refused("AccountIsLive", "That account is live; switch to another account first.");
            }

            string folder = profiles.FolderPathFor(target);
            IReadOnlyList<SessionFamilyId> familyIds = Directory.Exists(folder) ? SessionFamilyStore.ListFamilyIds(folder) : [SessionFamilyId.Default];
            foreach (SessionFamilyId familyId in familyIds)
            {
                string slotPath = SessionFamilyStore.SlotPathFor(folder, familyId);
                bool holdsPair = File.Exists(Path.Combine(slotPath, FileSystemCredentialPairStore.FileName));
                if (await slots.ReadAsync(target, slotPath, holdsPair, new WindowsHold(null, null), cancellationToken, familyId)
                    is { State: SlotState.HeldElsewhere or SlotState.InTransit })
                {
                    return Refused(
                        "HeldByOtherSide",
                        "The other side of this machine holds that account, or a hand-off for it is in flight; switch it away there first, so the removal can log out the login it really has.");
                }
            }

            foreach (SessionFamilyId familyId in familyIds)
            {
                string slotPath = SessionFamilyStore.SlotPathFor(folder, familyId);
                bool holdsPair = File.Exists(Path.Combine(slotPath, FileSystemCredentialPairStore.FileName));
                if (await slots.ReadSupersededAsync(target, slotPath, holdsPair, new WindowsHold(null, null), cancellationToken)
                    is { Stale: false } superseded)
                {
                    return Refused(
                        "SupersededFamilyStanding",
                        "The " + superseded.Record.Side.Value + " side still holds a second token family for that account, made when it was logged in again here. Switch that side away from it first, which quarantines that family; removing now would leave a live login there with nothing on this machine naming it.");
                }
            }

            if (sessionLogins.IsSessionFamilyLoginRunning(target)
                || familyIds.Any(familyId => logins.IsRunningAgainst(SessionFamilyStore.SlotPathFor(folder, familyId))))
            {
                return Refused(
                    "LoginInProgress",
                    "A login is running against that account's folder; finish it or let it expire before removing the account.");
            }

            CancellationToken committed = CancellationToken.None;
            foreach (SessionFamilyId familyId in familyIds)
            {
                string slotPath = SessionFamilyStore.SlotPathFor(folder, familyId);
                if (recovery.HasRecoveryFor(slotPath) && !await recovery.RestoreAsync(slotPath, committed))
                {
                    return Refused(
                        "StrandedInRecovery",
                        "That account's rotated credentials are held in the recovery directory and could not be put back, so a removal now would log out the wrong login. The warning on this page says what that account needs; remove it once the recovery file is resolved.");
                }
            }

            bool hasPair = false;
            bool runLogout = logout ?? true;
            bool loggedOut = false;
            foreach (SessionFamilyId familyId in familyIds)
            {
                string slotPath = SessionFamilyStore.SlotPathFor(folder, familyId);
                if (!File.Exists(Path.Combine(slotPath, FileSystemCredentialPairStore.FileName)))
                {
                    continue;
                }

                hasPair = true;
                if (!runLogout)
                {
                    continue;
                }

                Result<Unit, string> logoutResult = await cli.LogoutAsync(slotPath, committed);
                if (logoutResult.IsFailure)
                {
                    LogLogoutFailed(logger, target.Value);
                    return Refused(
                        "LogoutFailed",
                        "That account could not be logged out, so the folder was kept: " + logoutResult.Error
                        + " Retry, or remove with logout=false to delete the folder without running claude auth logout.");
                }

                LogLogoutCompleted(logger, target.Value);
                loggedOut = true;
            }

            if (Directory.Exists(folder))
            {
                await profiles.EnsureFolderAsync(target, committed);
                await profiles.DeleteFolderAsync(folder, committed);
            }

            RosterEntry entry = (await rosterFile.ReadAsync(committed)).Find(target) ?? new RosterEntry(target);
            StoredKeyRemoval keys = await ApiKeyEndpoints.DeleteStoredKeysAsync(
                secrets, entry, Enum.GetValues<SecretKind>(), keepStoredKey ?? false, logger, committed);
            if (keys.Refusal is string keyRefusal)
            {
                return Refused("StoredKeyKept", "The account's login and folder were handled, but it stays on the roster. " + keyRefusal);
            }

            await rosterFile.UpdateAsync(roster => roster.Without(target), committed, via: LaneVia.Delete);
            string? folderWarning = hasPair && !loggedOut
                ? "The folder was deleted without a logout; that refresh token stays valid until its login expires."
                : null;
            return Results.Ok(new RemovalView(
                target.Value,
                loggedOut,
                folderWarning is null || keys.Warning is null ? folderWarning ?? keys.Warning : folderWarning + " " + keys.Warning));
        }
        finally
        {
            permit?.Dispose();
        }
    }

    internal static async Task<IResult> PatchAccountAsync(
        string email,
        JsonObject body,
        PatchServices services,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(services.LaneCatalog);
        Result<AccountEmail, string> parsed = AccountEmail.Parse(email);
        if (parsed.IsFailure)
        {
            return Results.BadRequest(new { error = parsed.Error });
        }

        Result<BrowserFamily?, string> browser = ParseBrowser(body, "browser");
        if (browser.IsFailure)
        {
            return Results.BadRequest(new { error = browser.Error });
        }

        Result<string?, string> directory = ParseProfileDirectory(body);
        if (directory.IsFailure)
        {
            return Results.BadRequest(new { error = directory.Error });
        }

        Result<DateOnly?, string> ciTokenGeneratedOn = ParseDate(body, "ciTokenGeneratedOn");
        if (ciTokenGeneratedOn.IsFailure)
        {
            return Results.BadRequest(new { error = ciTokenGeneratedOn.Error });
        }

        Result<IReadOnlyList<CiTokenSecret>, string> ciTokenSecrets = ParseCiTokenSecrets(body);
        if (ciTokenSecrets.IsFailure)
        {
            return Results.BadRequest(new { error = ciTokenSecrets.Error });
        }

        Result<IReadOnlyList<CiRoleAssignment>?, string> ciRoles = ParseCiRoles(body);
        if (ciRoles.IsFailure)
        {
            return Results.BadRequest(new { error = ciRoles.Error });
        }

        Result<IReadOnlyList<CiRole>, string> removeCiRoles = ParseRemoveCiRoles(body);
        if (removeCiRoles.IsFailure)
        {
            return Results.BadRequest(new { error = removeCiRoles.Error });
        }

        Result<int?, string> apiCreditResetDay = ParseApiCreditResetDay(body);
        if (apiCreditResetDay.IsFailure)
        {
            return Results.BadRequest(new { error = apiCreditResetDay.Error });
        }

        Result<bool?, string> apiCreditExhausted = ParseOptionalBool(body, "apiCreditExhausted");
        if (apiCreditExhausted.IsFailure)
        {
            return Results.BadRequest(new { error = apiCreditExhausted.Error });
        }

        IResult? refusal = null;
        RosterEntry? updated = null;
        DateTimeOffset now = services.Clock.GetUtcNow();
        await services.RosterFile.UpdateAsync(
            roster =>
            {
                if (roster.Find(parsed.Value) is not RosterEntry existing)
                {
                    refusal = Results.NotFound(new { error = parsed.Value.Value + " is not on the roster." });
                    return roster;
                }

                (updated, refusal) = Edited(roster, existing, body, browser.Value, directory.Value, ciTokenGeneratedOn.Value, ciTokenSecrets.Value, ciRoles.Value, removeCiRoles.Value, apiCreditResetDay.Value, apiCreditExhausted.Value, now);
                return updated is null ? roster : roster.With(updated);
            },
            cancellationToken,
            via: LaneVia.Edit);
        return refusal ?? Results.Ok(DashboardAssembler.View(updated, services.LaneCatalog.IsKeyedNow, now));
    }

    internal sealed record PatchServices(
        RosterFile RosterFile,
        LaneCatalogStore LaneCatalog,
        TimeProvider Clock);

    /// <summary>
    /// The tier evidence for an account that is not yet on the roster. The CLI
    /// is only run where there is a login to read: under the live directory when
    /// the account is the live one, or under its own folder when that folder
    /// holds a pair. A brand-new account has neither, and spawning the CLI on a
    /// folder that does not exist would cost a process and leave residue to say
    /// nothing.
    /// </summary>
    private sealed record TierJudgeContext(
        ProfileFolderStore Profiles,
        ClaudeStateFile StateFile,
        IClaudeCliAuthStatus Cli,
        ClaudeCodeAccountRotationConfiguration Configuration,
        SubscriptionTierPolicy Policy);

    private static async Task<(SubscriptionTierVerdict Verdict, string? Reason)> JudgeAsync(
        AccountEmail email,
        TierJudgeContext context,
        CancellationToken cancellationToken)
    {
        OAuthAccountBlock? liveAccount = await context.StateFile.ReadAccountBlockAsync(cancellationToken);
        if (liveAccount?.Email == email)
        {
            Result<ClaudeAuthStatus, string> live = await context.Cli.ReadAsync(context.Configuration.LiveConfigDirectory, cancellationToken);
            return context.Policy.Evaluate(live.IsSuccess ? live.Value : null, liveAccount);
        }

        string folder = context.Profiles.FolderPathFor(email);
        if (!Directory.Exists(folder))
        {
            return (SubscriptionTierVerdict.Unknown, null);
        }

        return await ParkedFolderAdmission.JudgeAsync(folder, context.Profiles, context.Cli, context.Policy, cancellationToken);
    }

    private static IResult Refused(string refusal, string message) =>
        Results.Json(new SwitchRefusalView(refusal, message), statusCode: StatusCodes.Status409Conflict);

    /// <summary>
    /// What a PATCH leaves of <paramref name="existing"/>, the entry as the roster
    /// holds it at write time, or why it is refused.
    /// <para>
    /// Presence-based, key by key: a record of nullable fields cannot tell "clear
    /// the alias" from "leave the alias alone", and an edit that silently reset
    /// the fields it did not mention would be worse than one that refused.
    /// </para>
    /// <para>
    /// Edit only takes roles off: <c>removeCiRoles</c> drops each role it names
    /// from this entry and touches no other, and <c>ciRoles</c>, the whole list,
    /// may name only halves the entry holds with the same dates, so a list read
    /// before another account took a half cannot take it back. The one claim is
    /// the repair: each secret named claims that role's token half, for a CI
    /// token whose secret was set by hand or whose roster write failed. Every
    /// claim is dated by the request's <c>ciTokenGeneratedOn</c> or, when the
    /// request sends none, by the date the entry already holds; with neither it
    /// is refused. The whole edit is refused too when another account holds any
    /// of those token halves set on a later day, or set through the tool (with an
    /// instant) on the same day: that half is newer than the token being recorded,
    /// so a form drawn before it was set must not take it.
    /// </para>
    /// </summary>
    private static (RosterEntry? Updated, IResult? Refusal) Edited(
        Roster roster,
        RosterEntry existing,
        JsonObject body,
        BrowserFamily? browser,
        string? directory,
        DateOnly? ciTokenGeneratedOn,
        IReadOnlyList<CiTokenSecret> ciTokenSecrets,
        IReadOnlyList<CiRoleAssignment>? ciRoles,
        IReadOnlyList<CiRole> removeCiRoles,
        int? apiCreditResetDay,
        bool? apiCreditExhausted,
        DateTimeOffset now)
    {
        if (ciRoles?.FirstOrDefault(named => !Holds(existing, named)) is CiRoleAssignment notHeld)
        {
            return (null, Refused(
                "RoleHalfNotHeld",
                existing.Email.Value + " does not back " + notHeld.Role + " with the halves and dates named, and Edit only takes roles off; Generate CI token assigns one. Reload the page and edit again."));
        }

        DateOnly? date = body.ContainsKey("ciTokenGeneratedOn") ? ciTokenGeneratedOn : existing.CiTokenGeneratedOn;
        DateTimeOffset? exhaustedAt = apiCreditExhausted switch
        {
            true => existing.ApiCreditExhaustedAt is DateTimeOffset prior && ApiCreditPool.IsExhausted(existing, now) ? prior : now,
            false => null,
            null => existing.ApiCreditExhaustedAt,
        };
        RosterEntry edited = existing with
        {
            Alias = body.ContainsKey("alias") ? Text(body, "alias") : existing.Alias,
            Browser = body.ContainsKey("browser") ? browser : existing.Browser,
            BrowserProfileDirectory = body.ContainsKey("browserProfileDirectory") ? directory : existing.BrowserProfileDirectory,
            Paused = Flag(body, "paused") ?? existing.Paused,
            Notes = body.ContainsKey("notes") ? Text(body, "notes") : existing.Notes,
            CiTokenGeneratedOn = date,
            ApiCreditResetDay = body.ContainsKey("apiCreditResetDay") ? apiCreditResetDay : existing.ApiCreditResetDay,
            ApiCreditExhaustedAt = exhaustedAt,
        };

        IEnumerable<CiRoleAssignment> roles = (ciRoles ?? existing.CiRoles).Where(assignment => !removeCiRoles.Contains(assignment.Role));

        if (body.ContainsKey("ciTokenGeneratedOn") && date is null)
        {
            roles = roles
                .Select(static assignment => assignment with { TokenSetOn = null, TokenSetAt = null })
                .Where(static assignment => assignment.HasKey);
        }

        RosterEntry updated = edited.WithCiRoles(roles);
        if (ciTokenSecrets.Count == 0)
        {
            return (updated, null);
        }

        if (date is not DateOnly setOn)
        {
            return (null, Results.BadRequest(new { error = "a CI secret needs the date its token was generated (ciTokenGeneratedOn)" }));
        }

        foreach (CiRole role in ciTokenSecrets.Select(CiRole.FromTokenSecret))
        {
            if (roster.Entries.FirstOrDefault(other => other.Email != existing.Email && other.CiRoles.Any(held =>
                    held.Role.Equals(role) && (held.TokenSetOn > setOn || (held.TokenSetOn == setOn && held.TokenSetAt is not null)))) is RosterEntry holder)
            {
                return (null, Refused(
                    "TokenHalfHeldElsewhere",
                    holder.Email.Value + " holds the token of " + role + ", set after " + setOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    + " or through the tool that same day, so it is newer than the token this repair records and naming that secret here would take it from them. To move the role, run Generate CI token for it again."));
            }

            updated = updated.ClaimingToken(role, setOn, setAt: null);
        }

        return (updated, null);
    }

    /// <summary>Whether <paramref name="entry"/> holds every half <paramref name="named"/> names, with the same dates and instants.</summary>
    private static bool Holds(RosterEntry entry, CiRoleAssignment named) =>
        entry.CiRoles.FirstOrDefault(held => held.Role.Equals(named.Role)) is CiRoleAssignment held
        && (!named.HasToken || (named.TokenSetOn, named.TokenSetAt) == (held.TokenSetOn, held.TokenSetAt))
        && (!named.HasKey || (named.KeySetOn, named.KeySetAt) == (held.KeySetOn, held.KeySetAt));

    private static Result<BrowserFamily?, string> ParseBrowser(JsonObject body, string key)
    {
        string invalid = "browser must be one of " + string.Join(", ", Enum.GetNames<BrowserFamily>()).ToLowerInvariant();
        Result<string?, string> value = RequiredString(body, key, invalid);
        if (value.IsFailure)
        {
            return Result<BrowserFamily?, string>.Failure(value.Error);
        }

        if (value.Value is not string text)
        {
            return Result<BrowserFamily?, string>.Success(null);
        }

        return Enum.TryParse(text, ignoreCase: true, out BrowserFamily browser)
            ? Result<BrowserFamily?, string>.Success(browser)
            : Result<BrowserFamily?, string>.Failure(invalid);
    }

    /// <summary>
    /// The browser-profile directory a body names, or null when it names none.
    /// The rule itself lives in <see cref="BrowserProfileDirectory"/>, shared
    /// with the launcher, so a value the roster accepts is one the launcher
    /// will emit and a value written into the roster file by other means is
    /// held to the same rule on its way out.
    /// </summary>
    private static Result<string?, string> ParseProfileDirectory(JsonObject body)
    {
        Result<string?, string> value = RequiredString(body, "browserProfileDirectory", "browserProfileDirectory must be a string");
        if (value.IsFailure)
        {
            return value;
        }

        if (value.Value is not string text)
        {
            return Result<string?, string>.Success(null);
        }

        return BrowserProfileDirectory.Parse(text).Match(
            static directory => Result<string?, string>.Success(directory),
            static error => Result<string?, string>.Failure("browserProfileDirectory: " + error));
    }

    /// <summary>
    /// The CI secrets a body names for the repair: the one <c>ciTokenSecret</c>
    /// object, then each item of the <c>ciTokenSecrets</c> list, every one an
    /// object with <c>name</c> and exactly one of <c>repository</c> or
    /// <c>organization</c>, held to GitHub's rules. An absent key or JSON null
    /// names none. Anything else, or a role named twice, is refused rather than
    /// read as absent, for the same reason <see cref="RequiredString"/> refuses.
    /// </summary>
    private static Result<IReadOnlyList<CiTokenSecret>, string> ParseCiTokenSecrets(JsonObject body)
    {
        List<JsonNode?> items = [];
        if (body.TryGetPropertyValue("ciTokenSecret", out JsonNode? single) && single is not null)
        {
            items.Add(single);
        }

        if (body.TryGetPropertyValue("ciTokenSecrets", out JsonNode? list) && list is not null)
        {
            if (list is not JsonArray array)
            {
                return Result<IReadOnlyList<CiTokenSecret>, string>.Failure("ciTokenSecrets must be a list of secrets");
            }

            items.AddRange(array);
        }

        List<CiTokenSecret> secrets = [];
        foreach (JsonNode? item in items)
        {
            if (item is not JsonObject secret)
            {
                return Result<IReadOnlyList<CiTokenSecret>, string>.Failure("ciTokenSecret must be an object with name and repository or organization");
            }

            Result<CiTokenSecret, string> parsed = CiTokenSecret.Parse(Text(secret, "name"), Text(secret, "repository"), Text(secret, "organization"));
            if (parsed.IsFailure)
            {
                return Result<IReadOnlyList<CiTokenSecret>, string>.Failure("ciTokenSecret: " + parsed.Error);
            }

            var role = CiRole.FromTokenSecret(parsed.Value);
            if (secrets.Exists(named => CiRole.FromTokenSecret(named).Equals(role)))
            {
                return Result<IReadOnlyList<CiTokenSecret>, string>.Failure("ciTokenSecrets: " + role + " is named twice");
            }

            secrets.Add(parsed.Value);
        }

        return Result<IReadOnlyList<CiTokenSecret>, string>.Success(secrets);
    }

    /// <summary>
    /// The whole list of CI roles a body names, or null when it names none.
    /// Each item is a role (<c>prefix</c>, or <c>tokenSecret</c> for a token-only
    /// one, and exactly one of <c>repository</c> or <c>organization</c>) and the
    /// halves set from this account: <c>tokenSetOn</c> and <c>keySetOn</c>, each
    /// with its optional instant. A half is named by its date, so an instant
    /// without its date is refused, as is a key half on a role that has none.
    /// JSON null clears every role.
    /// </summary>
    private static Result<IReadOnlyList<CiRoleAssignment>?, string> ParseCiRoles(JsonObject body)
    {
        if (!body.TryGetPropertyValue("ciRoles", out JsonNode? node))
        {
            return Result<IReadOnlyList<CiRoleAssignment>?, string>.Success(null);
        }

        if (node is null)
        {
            return Result<IReadOnlyList<CiRoleAssignment>?, string>.Success([]);
        }

        if (node is not JsonArray items)
        {
            return Result<IReadOnlyList<CiRoleAssignment>?, string>.Failure("ciRoles must be a list of roles");
        }

        List<CiRoleAssignment> roles = [];
        foreach (JsonNode? item in items)
        {
            Result<CiRoleAssignment, string> role = ParseCiRole(item);
            if (role.IsFailure)
            {
                return Result<IReadOnlyList<CiRoleAssignment>?, string>.Failure("ciRoles: " + role.Error);
            }

            if (roles.Exists(held => held.Role.Equals(role.Value.Role)))
            {
                return Result<IReadOnlyList<CiRoleAssignment>?, string>.Failure("ciRoles: " + role.Value.Role + " is named twice");
            }

            roles.Add(role.Value);
        }

        return Result<IReadOnlyList<CiRoleAssignment>?, string>.Success(roles);
    }

    /// <summary>
    /// The roles a body takes off the account, each named as a <c>ciRoles</c>
    /// item is but with no halves, or none when the key is absent or JSON null.
    /// </summary>
    private static Result<IReadOnlyList<CiRole>, string> ParseRemoveCiRoles(JsonObject body)
    {
        if (!body.TryGetPropertyValue("removeCiRoles", out JsonNode? node) || node is null)
        {
            return Result<IReadOnlyList<CiRole>, string>.Success([]);
        }

        if (node is not JsonArray items)
        {
            return Result<IReadOnlyList<CiRole>, string>.Failure("removeCiRoles must be a list of roles");
        }

        List<CiRole> roles = [];
        foreach (JsonNode? item in items)
        {
            Result<CiRole, string> role = ParseRoleName(item);
            if (role.IsFailure)
            {
                return Result<IReadOnlyList<CiRole>, string>.Failure("removeCiRoles: " + role.Error);
            }

            roles.Add(role.Value);
        }

        return Result<IReadOnlyList<CiRole>, string>.Success(roles);
    }

    /// <summary>The role an item names: <c>prefix</c> or <c>tokenSecret</c>, and exactly one of <c>repository</c> or <c>organization</c>.</summary>
    private static Result<CiRole, string> ParseRoleName(JsonNode? node)
    {
        if (node is not JsonObject item)
        {
            return Result<CiRole, string>.Failure("each role is an object with prefix and repository or organization");
        }

        const string notText = "prefix, tokenSecret, repository and organization are strings";
        Result<string?, string> prefix = RequiredString(item, "prefix", notText);
        Result<string?, string> tokenSecret = RequiredString(item, "tokenSecret", notText);
        Result<string?, string> repository = RequiredString(item, "repository", notText);
        Result<string?, string> organization = RequiredString(item, "organization", notText);
        return prefix.IsFailure || tokenSecret.IsFailure || repository.IsFailure || organization.IsFailure
            ? Result<CiRole, string>.Failure(notText)
            : CiRole.Parse(prefix.Value, Blank(tokenSecret.Value), Blank(repository.Value), Blank(organization.Value));
    }

    private static Result<CiRoleAssignment, string> ParseCiRole(JsonNode? node)
    {
        Result<CiRole, string> role = ParseRoleName(node);
        if (role.IsFailure)
        {
            return Result<CiRoleAssignment, string>.Failure(role.Error);
        }

        var item = (JsonObject)node!;
        Result<DateOnly?, string> tokenSetOn = ParseDate(item, "tokenSetOn");
        Result<DateOnly?, string> keySetOn = ParseDate(item, "keySetOn");
        Result<DateTimeOffset?, string> tokenSetAt = ParseInstant(item, "tokenSetAt");
        Result<DateTimeOffset?, string> keySetAt = ParseInstant(item, "keySetAt");
        string? invalid = ValidateCiRoleHalves(role.Value, tokenSetOn, keySetOn, tokenSetAt, keySetAt);
        return invalid is not null
            ? Result<CiRoleAssignment, string>.Failure(invalid)
            : Result<CiRoleAssignment, string>.Success(new CiRoleAssignment(role.Value, tokenSetOn.Value, tokenSetAt.Value, keySetOn.Value, keySetAt.Value));
    }

    private static string? ValidateCiRoleHalves(
        CiRole role,
        Result<DateOnly?, string> tokenSetOn,
        Result<DateOnly?, string> keySetOn,
        Result<DateTimeOffset?, string> tokenSetAt,
        Result<DateTimeOffset?, string> keySetAt)
    {
        if (tokenSetOn.IsFailure)
        {
            return tokenSetOn.Error;
        }

        if (keySetOn.IsFailure)
        {
            return keySetOn.Error;
        }

        if (tokenSetAt.IsFailure)
        {
            return tokenSetAt.Error;
        }

        if (keySetAt.IsFailure)
        {
            return keySetAt.Error;
        }

        if (tokenSetAt.Value is not null && tokenSetOn.Value is null)
        {
            return "a token half needs the date its token was set (tokenSetOn)";
        }

        if (keySetAt.Value is not null && keySetOn.Value is null)
        {
            return "a key half needs the date its key was set (keySetOn)";
        }

        if (keySetOn.Value is not null && !role.HasKeyHalf)
        {
            return role + " has a token secret only";
        }

        return tokenSetOn.Value is null && keySetOn.Value is null
            ? role + " names neither half (tokenSetOn or keySetOn)"
            : null;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static Result<DateOnly?, string> ParseDate(JsonObject body, string key)
    {
        string invalid = key + " must be a date (yyyy-mm-dd)";
        Result<string?, string> value = RequiredString(body, key, invalid);
        if (value.IsFailure)
        {
            return Result<DateOnly?, string>.Failure(value.Error);
        }

        if (value.Value is not string text)
        {
            return Result<DateOnly?, string>.Success(null);
        }

        return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly parsed)
            ? Result<DateOnly?, string>.Success(parsed)
            : Result<DateOnly?, string>.Failure(invalid);
    }

    private static Result<DateTimeOffset?, string> ParseInstant(JsonObject body, string key)
    {
        string invalid = key + " must be an ISO 8601 instant with its offset";
        Result<string?, string> value = RequiredString(body, key, invalid);
        if (value.IsFailure)
        {
            return Result<DateTimeOffset?, string>.Failure(value.Error);
        }

        if (value.Value is not string text)
        {
            return Result<DateTimeOffset?, string>.Success(null);
        }

        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsed)
            ? Result<DateTimeOffset?, string>.Success(parsed)
            : Result<DateTimeOffset?, string>.Failure(invalid);
    }

    /// <summary>
    /// The string a body names for <paramref name="key"/>, or null when the key
    /// is absent or explicitly JSON null. A key present with a non-string value
    /// (a number, bool, array, or object) is refused with
    /// <paramref name="errorMessage"/> rather than read as absent: a nullable
    /// field's PATCH clears on presence, so treating a malformed value the same
    /// as "not sent" would silently wipe the field instead of rejecting the
    /// request.
    /// </summary>
    private static Result<int?, string> ParseApiCreditResetDay(JsonObject body)
    {
        if (!body.TryGetPropertyValue("apiCreditResetDay", out JsonNode? node) || node is null)
        {
            return Result<int?, string>.Success(null);
        }

        return node is JsonValue value && value.TryGetValue(out int day) && ApiCreditPool.IsValidResetDay(day)
            ? Result<int?, string>.Success(day)
            : Result<int?, string>.Failure("apiCreditResetDay must be an integer between 1 and 31");
    }

    private static Result<bool?, string> ParseOptionalBool(JsonObject body, string key)
    {
        if (!body.TryGetPropertyValue(key, out JsonNode? node) || node is null)
        {
            return Result<bool?, string>.Success(null);
        }

        return node is JsonValue value && value.TryGetValue(out bool flag)
            ? Result<bool?, string>.Success(flag)
            : Result<bool?, string>.Failure(key + " must be true or false");
    }

    private static Result<string?, string> RequiredString(JsonObject body, string key, string errorMessage)
    {
        if (!body.TryGetPropertyValue(key, out JsonNode? node) || node is null)
        {
            return Result<string?, string>.Success(null);
        }

        return node is JsonValue value && value.TryGetValue(out string? text)
            ? Result<string?, string>.Success(text)
            : Result<string?, string>.Failure(errorMessage);
    }

    private static string? Text(JsonObject body, string key) =>
        body[key] is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) ? text : null;

    private static bool? Flag(JsonObject body, string key) =>
        body[key] is JsonValue value && value.TryGetValue(out bool flag) ? flag : null;

    [LoggerMessage(Level = LogLevel.Information, Message = "logout for {Account} completed")]
    private static partial void LogLogoutCompleted(ILogger logger, string account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "logout for {Account} failed")]
    private static partial void LogLogoutFailed(ILogger logger, string account);
}

/// <summary>What a removal did, including whether <c>claude auth logout</c> ran.</summary>
internal sealed record RemovalView(string Removed, bool LoggedOut, string? Warning);
