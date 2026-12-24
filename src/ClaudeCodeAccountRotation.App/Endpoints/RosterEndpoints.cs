using System.Globalization;
using System.Text;
using System.Text.Json;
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
using static ClaudeCodeAccountRotation.App.Endpoints.EndpointRefusals;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal static partial class RosterEndpoints
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        RouteGroupBuilder mutations = routes.MapGroup("/api").AddEndpointFilter<SameOriginMutationFilter>();

        mutations.MapPost("/accounts", AddAccountAsync);

        routes.MapGet("/api/lane-history", static async (
            string? since,
            int? limit,
            string? cursor,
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

            if (limit is null && cursor is null)
            {
                IReadOnlyList<LaneHistoryEntry> entries = await rosterFile.History.ReadAsync(from, cancellationToken);
                return Results.Ok(new JsonArray([.. entries.Select(static entry => (JsonNode)entry.ToJson())]));
            }

            return await ReadPagedLaneHistoryAsync(from, limit, cursor, rosterFile, cancellationToken);
        });

        mutations.MapPatch("/accounts/{email}", static (
            string email,
            JsonObject body,
            [AsParameters] PatchServices services,
            CancellationToken cancellationToken) =>
                PatchAccountAsync(email, body, services, cancellationToken));

        mutations.MapDelete("/accounts/{email}", static (
            string email,
            bool? logout,
            bool? keepStoredKey,
            HttpContext http,
            CancellationToken cancellationToken) =>
                DeleteAccountAsync(email, logout, keepStoredKey, http.RequestServices, cancellationToken));

        mutations.MapPost("/accounts/{email}/adopt-live", AdoptLiveAsync);
    }

    private static async Task<IResult> AddAccountAsync(
        JsonObject body,
        [AsParameters] AdmissionServices services,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(services);
        Result<AccountEmail, string> parsed = AccountEmail.Parse(Text(body, "email") ?? string.Empty);
        if (parsed.IsFailure)
        {
            return Results.BadRequest(new { error = parsed.Error });
        }

        AccountEmail email = parsed.Value;

        if ((await services.RosterFile.ReadAsync(cancellationToken)).Find(email) is not null)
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

        Result<bool?, string> acknowledgeSharedBrowserProfile = ParseOptionalBool(body, "acknowledgeSharedBrowserProfile");
        if (acknowledgeSharedBrowserProfile.IsFailure)
        {
            return Results.BadRequest(new { error = acknowledgeSharedBrowserProfile.Error });
        }

        (SubscriptionTierVerdict verdict, string? reason) = await JudgeAsync(email, services, cancellationToken);
        if (verdict == SubscriptionTierVerdict.Refused)
        {
            return Refused("NotAMaxAccount", reason!);
        }

        ParkedProfile folder = await services.Profiles.EnsureFolderAsync(email, cancellationToken);
        RosterEntry entry = new(
            email,
            Text(body, "alias"),
            browser.Value,
            directory.Value,
            Paused: false,
            Text(body, "notes"),
            AcknowledgeSharedBrowserProfile: acknowledgeSharedBrowserProfile.Value ?? false);
        bool added = false;
        await services.RosterFile.UpdateAsync(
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
            DashboardAssembler.View(entry, services.LaneCatalog.IsKeyedNow)));
    }

    private static async Task<IResult> AdoptLiveAsync(
        string email,
        [AsParameters] AdmissionServices services,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        Result<AccountEmail, string> parsed = AccountEmail.Parse(email);
        if (parsed.IsFailure)
        {
            return Results.BadRequest(new { error = parsed.Error });
        }

        OAuthAccountBlock? liveAccount = await services.StateFile.ReadAccountBlockAsync(cancellationToken);
        if (liveAccount?.Email is not AccountEmail live)
        {
            return Refused("NoLiveAccount", "The state file names no live account to adopt.");
        }

        if (live != parsed.Value)
        {
            return Refused("NotTheLiveAccount", "The live account is " + live.Value + ", not " + parsed.Value.Value + ".");
        }

        Result<ClaudeAuthStatus, string> status = await services.Cli.ReadAsync(services.Configuration.LiveConfigDirectory, cancellationToken);
        (SubscriptionTierVerdict verdict, string? reason) = services.TierPolicy.Evaluate(status.IsSuccess ? status.Value : null, liveAccount);
        if (verdict == SubscriptionTierVerdict.Refused)
        {
            return Refused("NotAMaxAccount", reason!);
        }

        RosterEntry entry = new(live);
        await services.RosterFile.UpdateAsync(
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
            services.Profiles.FolderPathFor(live),
            UsageView.Unread,
            UsageNote: null,
            RefreshStateView.Idle,
            DashboardAssembler.View(entry, services.LaneCatalog.IsKeyedNow)));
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
        CredentialMutationGate gate = provider.GetRequiredService<CredentialMutationGate>();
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
            permit = await gate.TryAcquireAsync(options.MutationGateTimeout, cancellationToken);
            if (permit is null)
            {
                return Refused("MutationInProgress", "Another credential change is in progress; try the removal again in a moment.");
            }

            if ((await stateFile.ReadAccountBlockAsync(cancellationToken))?.Email == target)
            {
                return Refused("AccountIsLive", "That account is live; switch to another account first.");
            }

            string folder = profiles.FolderPathFor(target);
            IReadOnlyList<SessionFamilyId> familyIds = Directory.Exists(folder) ? SessionFamilyStore.ListFamilyIds(folder) : [SessionFamilyId.Default];
            if (await RemovalRefusalAsync(target, folder, familyIds, provider, cancellationToken) is IResult refusal)
            {
                return refusal;
            }

            CancellationToken committed = CancellationToken.None;
            List<string> slotPaths = [.. familyIds.Select(familyId => SessionFamilyStore.SlotPathFor(folder, familyId))];
            if (await StrandedInRecoveryAsync(slotPaths, provider.GetRequiredService<RecoveryFiles>()))
            {
                return Refused(
                    "StrandedInRecovery",
                    "That account's rotated credentials are held in the recovery directory and could not be put back, so a removal now would log out the wrong login. The warning on this page says what that account needs; remove it once the recovery file is resolved.");
            }

            List<string> pairPaths = [.. slotPaths.Where(ProfileFolderStore.HasCredentials)];
            bool loggedOut = pairPaths.Count > 0 && (logout ?? true);
            if (loggedOut
                && await LogOutAllAsync(target, pairPaths, provider.GetRequiredService<IClaudeCliLogout>(), logger) is { IsFailure: true } logoutResult)
            {
                return Refused(
                    "LogoutFailed",
                    "That account could not be logged out, so the folder was kept: " + logoutResult.Error
                    + " Retry, or remove with logout=false to delete the folder without running claude auth logout.");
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
            string? folderWarning = pairPaths.Count > 0 && !loggedOut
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

    private static async Task<IResult?> RemovalRefusalAsync(
        AccountEmail target,
        string folder,
        IReadOnlyList<SessionFamilyId> familyIds,
        IServiceProvider provider,
        CancellationToken cancellationToken)
    {
        SharedStoreSlots slots = provider.GetRequiredService<SharedStoreSlots>();
        foreach (SessionFamilyId familyId in familyIds)
        {
            string slotPath = SessionFamilyStore.SlotPathFor(folder, familyId);
            bool holdsPair = ProfileFolderStore.HasCredentials(slotPath);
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
            bool holdsPair = ProfileFolderStore.HasCredentials(slotPath);
            if (await slots.ReadSupersededAsync(target, slotPath, holdsPair, new WindowsHold(null, null), cancellationToken)
                is { Stale: false } superseded)
            {
                return Refused(
                    "SupersededFamilyStanding",
                    "The " + superseded.Record.Side.Value + " side still holds a second token family for that account, made when it was logged in again here. Switch that side away from it first, which quarantines that family; removing now would leave a live login there with nothing on this machine naming it.");
            }
        }

        ILoginSessionRunner logins = provider.GetRequiredService<ILoginSessionRunner>();
        return provider.GetRequiredService<ISessionFamilyLoginRunner>().IsSessionFamilyLoginRunning(target)
            || familyIds.Any(familyId => logins.IsRunningAgainst(SessionFamilyStore.SlotPathFor(folder, familyId)))
                ? Refused(
                    "LoginInProgress",
                    "A login is running against that account's folder; finish it or let it expire before removing the account.")
                : null;
    }

    private static async Task<bool> StrandedInRecoveryAsync(IEnumerable<string> slotPaths, RecoveryFiles recovery)
    {
        foreach (string slotPath in slotPaths)
        {
            if (recovery.HasRecoveryFor(slotPath) && !await recovery.RestoreAsync(slotPath, CancellationToken.None))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<Result<Unit, string>> LogOutAllAsync(
        AccountEmail target,
        IEnumerable<string> pairPaths,
        IClaudeCliLogout cli,
        ILogger logger)
    {
        foreach (string pairPath in pairPaths)
        {
            Result<Unit, string> logout = await cli.LogoutAsync(pairPath, CancellationToken.None);
            if (logout.IsFailure)
            {
                LogLogoutFailed(logger, target.Value);
                return logout;
            }

            LogLogoutCompleted(logger, target.Value);
        }

        return Result<Unit, string>.Success(Unit.Value);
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

        Result<bool?, string> acknowledgeSharedBrowserProfile = ParseOptionalBool(body, "acknowledgeSharedBrowserProfile");
        if (acknowledgeSharedBrowserProfile.IsFailure)
        {
            return Results.BadRequest(new { error = acknowledgeSharedBrowserProfile.Error });
        }

        RosterEdit edit = new(
            body,
            browser.Value,
            directory.Value,
            ciTokenGeneratedOn.Value,
            ciTokenSecrets.Value,
            ciRoles.Value,
            removeCiRoles.Value,
            apiCreditResetDay.Value,
            apiCreditExhausted.Value,
            acknowledgeSharedBrowserProfile.Value);
        IResult? refusal = null;
        RosterEntry? updated = null;
        DateTimeOffset now = services.Clock.GetUtcNow();
        await services.RosterFile.UpdateAsync(
            roster =>
            {
                if (roster.Find(parsed.Value) is not RosterEntry existing)
                {
                    refusal = NotOnRoster(parsed.Value);
                    return roster;
                }

                (updated, refusal) = Edited(roster, existing, edit, now);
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

    internal sealed record AdmissionServices(
        RosterFile RosterFile,
        ProfileFolderStore Profiles,
        ClaudeStateFile StateFile,
        IClaudeCliAuthStatus Cli,
        ClaudeCodeAccountRotationConfiguration Configuration,
        SubscriptionTierPolicy TierPolicy,
        LaneCatalogStore LaneCatalog);

    private sealed record RosterEdit(
        JsonObject Body,
        BrowserFamily? Browser,
        string? BrowserProfileDirectory,
        DateOnly? CiTokenGeneratedOn,
        IReadOnlyList<CiTokenSecret> CiTokenSecrets,
        IReadOnlyList<CiRoleAssignment>? CiRoles,
        IReadOnlyList<CiRole> RemovedCiRoles,
        int? ApiCreditResetDay,
        bool? ApiCreditExhausted,
        bool? AcknowledgeSharedBrowserProfile)
    {
        public bool Names(string property) => Body.ContainsKey(property);

        public DateTimeOffset? ExhaustedAt(RosterEntry existing, DateTimeOffset now) => ApiCreditExhausted switch
        {
            true => existing.ApiCreditExhaustedAt is DateTimeOffset prior && ApiCreditPool.IsExhausted(existing, now) ? prior : now,
            false => null,
            null => existing.ApiCreditExhaustedAt,
        };
    }

    private static async Task<(SubscriptionTierVerdict Verdict, string? Reason)> JudgeAsync(
        AccountEmail email,
        AdmissionServices services,
        CancellationToken cancellationToken)
    {
        OAuthAccountBlock? liveAccount = await services.StateFile.ReadAccountBlockAsync(cancellationToken);
        if (liveAccount?.Email == email)
        {
            Result<ClaudeAuthStatus, string> live = await services.Cli.ReadAsync(services.Configuration.LiveConfigDirectory, cancellationToken);
            return services.TierPolicy.Evaluate(live.IsSuccess ? live.Value : null, liveAccount);
        }

        string folder = services.Profiles.FolderPathFor(email);
        if (!Directory.Exists(folder))
        {
            return (SubscriptionTierVerdict.Unknown, null);
        }

        return await ParkedFolderAdmission.JudgeAsync(folder, services.Profiles, services.Cli, services.TierPolicy, cancellationToken);
    }

    private static (RosterEntry? Updated, IResult? Refusal) Edited(Roster roster, RosterEntry existing, RosterEdit edit, DateTimeOffset now)
    {
        if (edit.CiRoles?.FirstOrDefault(named => !Holds(existing, named)) is CiRoleAssignment notHeld)
        {
            return (null, Refused(
                "RoleHalfNotHeld",
                existing.Email.Value + " does not back " + notHeld.Role + " with the halves and dates named, and Edit only takes roles off; Generate CI token assigns one. Reload the page and edit again."));
        }

        DateOnly? date = edit.Names("ciTokenGeneratedOn") ? edit.CiTokenGeneratedOn : existing.CiTokenGeneratedOn;
        RosterEntry edited = existing with
        {
            Alias = edit.Names("alias") ? Text(edit.Body, "alias") : existing.Alias,
            Browser = edit.Names("browser") ? edit.Browser : existing.Browser,
            BrowserProfileDirectory = edit.Names("browserProfileDirectory") ? edit.BrowserProfileDirectory : existing.BrowserProfileDirectory,
            AcknowledgeSharedBrowserProfile = edit.Names("acknowledgeSharedBrowserProfile")
                ? edit.AcknowledgeSharedBrowserProfile ?? false
                : existing.AcknowledgeSharedBrowserProfile,
            Paused = Flag(edit.Body, "paused") ?? existing.Paused,
            Notes = edit.Names("notes") ? Text(edit.Body, "notes") : existing.Notes,
            CiTokenGeneratedOn = date,
            ApiCreditResetDay = edit.Names("apiCreditResetDay") ? edit.ApiCreditResetDay : existing.ApiCreditResetDay,
            ApiCreditExhaustedAt = edit.ExhaustedAt(existing, now),
        };

        IEnumerable<CiRoleAssignment> roles = (edit.CiRoles ?? existing.CiRoles).Where(assignment => !edit.RemovedCiRoles.Contains(assignment.Role));

        if (edit.Names("ciTokenGeneratedOn") && date is null)
        {
            roles = roles
                .Select(static assignment => assignment with { TokenSetOn = null, TokenSetAt = null })
                .Where(static assignment => assignment.HasKey);
        }

        return WithTokenSecrets(roster, edited.WithCiRoles(roles), edit.CiTokenSecrets, date);
    }

    private static (RosterEntry? Updated, IResult? Refusal) WithTokenSecrets(
        Roster roster,
        RosterEntry edited,
        IReadOnlyList<CiTokenSecret> secrets,
        DateOnly? generatedOn)
    {
        if (secrets.Count == 0)
        {
            return (edited, null);
        }

        if (generatedOn is not DateOnly setOn)
        {
            return (null, Results.BadRequest(new { error = "a CI secret needs the date its token was generated (ciTokenGeneratedOn)" }));
        }

        RosterEntry updated = edited;
        foreach (CiRole role in secrets.Select(CiRole.FromTokenSecret))
        {
            if (roster.Entries.FirstOrDefault(other => other.Email != edited.Email && other.CiRoles.Any(held =>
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

    private static bool Holds(RosterEntry entry, CiRoleAssignment named) =>
        entry.CiRoles.FirstOrDefault(held => held.Role.Equals(named.Role)) is CiRoleAssignment held
        && (!named.HasToken || (named.TokenSetOn, named.TokenSetAt) == (held.TokenSetOn, held.TokenSetAt))
        && (!named.HasKey || (named.KeySetOn, named.KeySetAt) == (held.KeySetOn, held.KeySetAt));

    private static Result<BrowserFamily?, string> ParseBrowser(JsonObject body, string key) =>
        ParseOptional<BrowserFamily>(
            body,
            key,
            "browser must be one of " + string.Join(", ", Enum.GetNames<BrowserFamily>()).ToLowerInvariant(),
            static text => Enum.TryParse(text, ignoreCase: true, out BrowserFamily browser) ? browser : null);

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
        return invalid is null
            ? Result<CiRoleAssignment, string>.Success(new CiRoleAssignment(role.Value, tokenSetOn.Value, tokenSetAt.Value, keySetOn.Value, keySetAt.Value))
            : Result<CiRoleAssignment, string>.Failure(invalid);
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

    private static Result<DateOnly?, string> ParseDate(JsonObject body, string key) =>
        ParseOptional<DateOnly>(
            body,
            key,
            key + " must be a date (yyyy-mm-dd)",
            static text => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly parsed) ? parsed : null);

    private static Result<DateTimeOffset?, string> ParseInstant(JsonObject body, string key) =>
        ParseOptional<DateTimeOffset>(
            body,
            key,
            key + " must be an ISO 8601 instant with its offset",
            static text => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsed) ? parsed : null);

    private static Result<T?, string> ParseOptional<T>(JsonObject body, string key, string invalid, Func<string, T?> parse)
        where T : struct
    {
        Result<string?, string> value = RequiredString(body, key, invalid);
        if (value.IsFailure)
        {
            return Result<T?, string>.Failure(value.Error);
        }

        if (value.Value is not string text)
        {
            return Result<T?, string>.Success(null);
        }

        return parse(text) is T parsed ? Result<T?, string>.Success(parsed) : Result<T?, string>.Failure(invalid);
    }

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

    private const int DefaultLaneHistoryPageLimit = 50;
    private const int MinLaneHistoryPageLimit = 1;
    private const int MaxLaneHistoryPageLimit = 200;

    private static async Task<IResult> ReadPagedLaneHistoryAsync(
        DateTimeOffset? since,
        int? limit,
        string? cursor,
        RosterFile rosterFile,
        CancellationToken cancellationToken)
    {
        if (limit is int requested && (requested < MinLaneHistoryPageLimit || requested > MaxLaneHistoryPageLimit))
        {
            return Results.BadRequest(new { error = "limit must be between 1 and 200" });
        }

        int pageLimit = limit ?? DefaultLaneHistoryPageLimit;
        DateTimeOffset? effectiveSince = since;
        string? effectiveAfterKey = null;

        if (!string.IsNullOrWhiteSpace(cursor))
        {
            if (!TryDecodeLaneHistoryCursor(cursor, out DateTimeOffset cursorAt, out string? cursorAfterKey))
            {
                return Results.BadRequest(new { error = "cursor is invalid" });
            }

            if (effectiveSince is null || cursorAt >= effectiveSince.Value)
            {
                effectiveSince = cursorAt;
                effectiveAfterKey = cursorAfterKey;
            }
        }

        LaneHistoryBatch batch = await rosterFile.History.ReadSinceAsync(
            effectiveSince,
            maxBytes: int.MaxValue / 2,
            cancellationToken,
            afterKey: effectiveAfterKey);

        bool hasMore = batch.HasMore || batch.Entries.Count > pageLimit;
        List<LaneHistoryEntry> page = [.. batch.Entries.Take(pageLimit)];
        string? nextCursor = null;
        if (hasMore && page.Count > 0)
        {
            LaneHistoryEntry last = page[^1];
            LaneHistoryBatch pageBatch = new(page, last.At, HasMore: true, EstimatedBytes: 0, NextAfterKey: last.DeduplicationKey());
            nextCursor = EncodeLaneHistoryCursor(pageBatch);
        }

        return Results.Ok(new JsonObject
        {
            ["entries"] = new JsonArray([.. page.Select(static entry => (JsonNode)entry.ToJson())]),
            ["nextCursor"] = nextCursor,
            ["hasMore"] = hasMore,
        });
    }

    private static string? EncodeLaneHistoryCursor(LaneHistoryBatch batch)
    {
        if (batch.NextCursor is not DateTimeOffset nextAt)
        {
            return null;
        }

        JsonObject payload = new()
        {
            ["at"] = nextAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["afterKey"] = batch.NextAfterKey,
        };
        byte[] bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static bool TryDecodeLaneHistoryCursor(string token, out DateTimeOffset at, out string? afterKey)
    {
        at = default;
        afterKey = null;
        try
        {
            string padded = token.Trim().Replace('-', '+').Replace('_', '/');
            int remainder = padded.Length % 4;
            if (remainder == 1)
            {
                return false;
            }

            if (remainder > 0)
            {
                padded = padded.PadRight(padded.Length + (4 - remainder), '=');
            }

            byte[] bytes = Convert.FromBase64String(padded);
            if (JsonNode.Parse(bytes) is not JsonObject obj
                || obj["at"] is not JsonValue atVal
                || !atVal.TryGetValue(out string? atText)
                || !DateTimeOffset.TryParse(atText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out at))
            {
                return false;
            }

            if (obj["afterKey"] is JsonValue keyVal && keyVal.TryGetValue(out string? keyText) && !string.IsNullOrWhiteSpace(keyText))
            {
                afterKey = keyText;
            }

            return true;
        }
        catch (Exception exception) when (exception is FormatException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "logout for {Account} completed")]
    private static partial void LogLogoutCompleted(ILogger logger, string account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "logout for {Account} failed")]
    private static partial void LogLogoutFailed(ILogger logger, string account);
}

internal sealed record RemovalView(string Removed, bool LoggedOut, string? Warning);
