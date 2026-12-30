using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using static ClaudeCodeAccountRotation.App.Endpoints.EndpointRefusals;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal static partial class ApiKeyEndpoints
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        RouteGroupBuilder mutations = routes.MapGroup("/api").AddEndpointFilter<SameOriginMutationFilter>();

        MapStoredKey(mutations, "/accounts/{email}/api-key", SecretKind.ConsoleApiKey);
        MapAdminKey(mutations);
        MapStoredKey(mutations, "/accounts/{email}/ci-token-value", SecretKind.CiToken);
    }

    private static void MapStoredKey(RouteGroupBuilder mutations, string route, SecretKind kind)
    {
        mutations.MapPut(route, (
            string email,
            JsonObject body,
            [AsParameters] StoredKeyServices services,
            CancellationToken cancellationToken) =>
            PutKeyAsync(kind, email, body, services, cancellationToken));

        mutations.MapDelete(route, (
            string email,
            bool? keepStoredKey,
            [AsParameters] StoredKeyServices services,
            CancellationToken cancellationToken) =>
            DeleteKeyAsync(kind, email, keepStoredKey, services, cancellationToken));
    }

    internal sealed record StoredKeyServices(
        RosterFile RosterFile,
        QuotaState Quota,
        ISecretStore Store,
        CredentialMutationGate Gate,
        SwitchOptions Options,
        TimeProvider Clock,
        ILoggerFactory Loggers,
        LaneCatalogStore LaneCatalog)
    {
        public ILogger Logger { get; } = Loggers.CreateLogger(typeof(ApiKeyEndpoints).FullName!);
    }

    internal sealed record PushServices(
        RosterFile RosterFile,
        ISecretStore Store,
        ICiSecretWriter Writer,
        KeyCreditMarks Marks,
        IGhApiReader Github,
        TimeProvider Clock,
        ILoggerFactory Loggers,
        LaneCatalogStore LaneCatalog,
        QuotaState Quota)
    {
        public ILogger Logger { get; } = Loggers.CreateLogger(typeof(ApiKeyEndpoints).FullName!);
    }

    internal sealed record CheckServices(
        RosterFile RosterFile,
        ISecretStore Store,
        IAdminApiKeysClient Admin,
        TimeProvider Clock,
        ILoggerFactory Loggers)
    {
        public ILogger Logger { get; } = Loggers.CreateLogger(typeof(ApiKeyEndpoints).FullName!);
    }

    private static void MapAdminKey(RouteGroupBuilder mutations)
    {
        MapStoredKey(mutations, "/accounts/{email}/admin-key", SecretKind.AdminKey);

        mutations.MapPost("/accounts/{email}/api-key/check", CheckAsync);
        mutations.MapPost("/accounts/{email}/api-key/push", PushAsync);
    }

    private static async Task<IResult> CheckAsync(
        string email,
        [AsParameters] CheckServices services,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        Result<AccountEmail, string> parsed = AccountEmail.Parse(email);
        if (parsed.IsFailure)
        {
            return Results.BadRequest(new { error = parsed.Error });
        }

        AccountEmail target = parsed.Value;
        if ((await services.RosterFile.ReadAsync(cancellationToken)).Find(target) is null)
        {
            return NotOnRoster(target);
        }

        Result<string, IResult> consoleKey = await ReadStoredKeyAsync(
            services.Store,
            SecretKind.ConsoleApiKey,
            target,
            whenMissing: Refused("NoConsoleKey", "No Console API key is stored for " + target.Value + " on this machine. Set it first."),
            cancellationToken);
        if (consoleKey.IsFailure)
        {
            return consoleKey.Error;
        }

        Result<string, IResult> adminKey = await ReadStoredKeyAsync(
            services.Store,
            SecretKind.AdminKey,
            target,
            whenMissing: Refused("NoAdminKey", "No Admin key is stored for " + target.Value + " on this machine. Set one to check the Console key."),
            cancellationToken);
        if (adminKey.IsFailure)
        {
            return adminKey.Error;
        }

        Result<IReadOnlyList<ListedApiKey>, AdminApiFailure> listed = await services.Admin.ListAsync(adminKey.Value, cancellationToken);
        if (listed.IsFailure)
        {
            LogCheckFailed(services.Logger, target.Value, listed.Error.Kind);
            return listed.Error.Kind switch
            {
                AdminApiFailureKind.Unavailable => Refused("AdminApiUnavailable", listed.Error.Message),
                AdminApiFailureKind.RateLimited => Refused("RateLimited", listed.Error.Message),
                _ => Results.Json(new { error = listed.Error.Message }, statusCode: StatusCodes.Status502BadGateway),
            };
        }

        DateTimeOffset now = services.Clock.GetUtcNow();
        KeyHintMatch match = PartialKeyHint.Match(consoleKey.Value, listed.Value);
        ApiKeyCheckView view = match.Key is ListedApiKey found
            ? new ApiKeyCheckView("found", null, found.Name, found.Status, found.ExpiresAt, Flag(ApiKeyStanding.Of(found, now)), now)
            : new ApiKeyCheckView("cannotTell", match.Reason, null, null, null, null, now);
        string standing = view.Flag ?? view.Status ?? "none";
        LogChecked(services.Logger, target.Value, view.Outcome, standing);
        return Results.Ok(view);
    }

    private static async Task<Result<string, IResult>> ReadStoredKeyAsync(
        ISecretStore store,
        SecretKind kind,
        AccountEmail target,
        IResult whenMissing,
        CancellationToken cancellationToken)
    {
        Result<string?, string> read = await store.ReadAsync(kind, target, cancellationToken);
        if (read.IsFailure)
        {
            return Result<string, IResult>.Failure(Refused("KeyStoreUnavailable", read.Error));
        }

        return read.Value is string key
            ? Result<string, IResult>.Success(key)
            : Result<string, IResult>.Failure(whenMissing);
    }

    private static async Task<IResult> PushAsync(
        string email,
        HttpRequest request,
        [AsParameters] PushServices services,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(services);
        Result<AccountEmail, string> parsed = AccountEmail.Parse(email);
        if (parsed.IsFailure)
        {
            return Results.BadRequest(new { error = parsed.Error });
        }

        Result<JsonObject?, string> body = await OptionalBodyAsync(request, cancellationToken);
        if (body.IsFailure)
        {
            return Results.BadRequest(new { error = body.Error });
        }

        Result<IReadOnlyList<CiRole>?, string> picked = body.Value is JsonObject named
            ? CiTokenEndpoints.ParseRoles(named)
            : Result<IReadOnlyList<CiRole>?, string>.Success(null);
        if (picked.IsFailure)
        {
            return Results.BadRequest(new { error = picked.Error });
        }

        AccountEmail target = parsed.Value;
        RosterEntry? entry = (await services.RosterFile.ReadForUpdateAsync(cancellationToken)).Find(target);
        if (entry is null)
        {
            return NotOnRoster(target);
        }

        Result<Func<CiRole, bool>, string> keying = await services.LaneCatalog.KeyedForWriteAsync(cancellationToken);
        if (keying.IsFailure)
        {
            return Refused("CatalogUnreadable", keying.Error);
        }

        Result<IReadOnlyList<CiRole>, IResult> roles = PickPushRoles(entry, picked.Value, services.LaneCatalog.Snapshot.Catalog, keying.Value);
        if (roles.IsFailure)
        {
            return roles.Error;
        }

        if (entry.ConsoleApiKeySetOn is null)
        {
            return Refused("NoConsoleKey", "paste this account's Console key first (Set API key).");
        }

        if (await CostGateAsync(target, CostAnswer(body.Value), new(services.RosterFile, services.Quota, services.Clock), cancellationToken) is IResult gated)
        {
            return gated;
        }

        Result<List<(CiRole Role, SecretTarget Secret, string Value)>, IResult> writes = await PrepareKeyWritesAsync(services, target, roles.Value, cancellationToken);
        return writes.IsFailure
            ? writes.Error
            : await SendKeyAsync(services, target, writes.Value, keying.Value);
    }

    private static Result<IReadOnlyList<CiRole>, IResult> PickPushRoles(
        RosterEntry entry,
        IReadOnlyList<CiRole>? picked,
        LaneCatalog? catalog,
        Func<CiRole, bool> keyed)
    {
        if (picked is null)
        {
            IReadOnlyList<CiRole> backed = PushTargets(entry, keyed);
            return backed.Count > 0
                ? Result<IReadOnlyList<CiRole>, IResult>.Success(backed)
                : Result<IReadOnlyList<CiRole>, IResult>.Failure(
                    Refused("NoKeyHalf", entry.Email.Value + " backs no role with a key half; pick one in Set API key, or assign one with Generate CI token."));
        }

        bool Listed(CiRole role) => catalog is null || catalog.Lists(role);
        if (picked.FirstOrDefault(role => !Listed(role) || !keyed(role)) is not CiRole refused)
        {
            return Result<IReadOnlyList<CiRole>, IResult>.Success(picked);
        }

        string reason = Listed(refused) ? " takes no API key: its lanes read a token only" : " is not in the lane catalog";
        return Result<IReadOnlyList<CiRole>, IResult>.Failure(Results.BadRequest(new { error = "roles: " + refused + reason }));
    }

    private static async Task<Result<List<(CiRole Role, SecretTarget Secret, string Value)>, IResult>> PrepareKeyWritesAsync(
        PushServices services,
        AccountEmail target,
        IReadOnlyList<CiRole> roles,
        CancellationToken cancellationToken)
    {
        List<(CiRole Role, SecretTarget Secret)> targets = [];
        foreach (CiRole role in roles)
        {
            Result<SecretTarget, GhApiFailure> access = await services.Github.ReadAccessAsync(role.KeySecret!, cancellationToken);
            if (access.IsFailure)
            {
                return Result<List<(CiRole Role, SecretTarget Secret, string Value)>, IResult>.Failure(
                    Refused("SecretUnreadable", CiTokenEndpoints.Describe(access.Error)));
            }

            targets.Add((role, access.Value));
        }

        Result<string, IResult> key = await ReadStoredKeyAsync(
            services.Store,
            SecretKind.ConsoleApiKey,
            target,
            whenMissing: Refused("NoConsoleKey", "the OS store holds no Console key for " + target.Value + "; paste it again (Set API key)."),
            cancellationToken);
        return key.IsFailure
            ? Result<List<(CiRole Role, SecretTarget Secret, string Value)>, IResult>.Failure(key.Error)
            : Result<List<(CiRole Role, SecretTarget Secret, string Value)>, IResult>.Success(
                [.. targets.Select(item => (item.Role, item.Secret, key.Value))]);
    }

    private static async Task<IResult> SendKeyAsync(
        PushServices services,
        AccountEmail target,
        List<(CiRole Role, SecretTarget Secret, string Value)> writes,
        Func<CiRole, bool> keyed)
    {
        SecretWriteBatch<CiRole> batch = await SecretWrites.SendAsync(
            writes,
            services.Writer,
            services.Clock,
            (_, secret, isSet) =>
            {
                if (isSet)
                {
                    LogKeyPushed(services.Logger, target.Value, secret.Secret.Name);
                }
                else
                {
                    LogKeyPushFailed(services.Logger, target.Value, secret.Secret.Name);
                }
            });

        var today = DateOnly.FromDateTime(services.Clock.GetLocalNow().DateTime);
        string message = SecretWrites.Describe(batch, target, "No key secret was set.");
        RosterEntry? updated = null;
        string? unrecorded = null;
        try
        {
            await services.RosterFile.UpdateAsync(
                roster =>
                {
                    updated = roster.Find(target);
                    foreach ((CiRole role, _, DateTimeOffset setAt) in batch.Sent)
                    {
                        updated = updated?.ClaimingKey(role, today, setAt);
                    }

                    return updated is null ? roster : roster.With(updated);
                },
                CancellationToken.None,
                via: LaneVia.Push);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            unrecorded = exception.GetType().Name;
        }

        services.Marks.Start(batch.Sent.Select(static half => half.Secret.Secret), batch.RateLimited);

        return unrecorded is null
            ? Results.Ok(new ApiKeyPushView(DashboardAssembler.View(updated, keyed, services.Clock.GetUtcNow()), message, batch.Failed.Count))
            : Failed(message + " The roster could not record it (" + unrecorded + "), so the card does not show it yet; push again to record it.");
    }

    internal static CostSettingsAnswer CostAnswer(JsonObject? body) => CostAnswerFromSettings(body?["costSettings"] as JsonObject);

    internal static CostSettingsAnswer CostAnswerFromSettings(JsonObject? settings) =>
        settings is null
            ? CostSettingsAnswer.None
            : new CostSettingsAnswer(CostSettingsAnswer.Setting(Text(settings, "autoReload")), CostSettingsAnswer.Setting(Text(settings, "extraUsage")));

    private static string? Text(JsonObject node, string name) =>
        node[name] is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    internal sealed record CostGateServices(RosterFile RosterFile, QuotaState Quota, TimeProvider Clock);

    internal static async Task<IResult?> CostGateAsync(
        AccountEmail email,
        CostSettingsAnswer answer,
        CostGateServices services,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(answer);
        CostGateRefusal? refusal = CostGate.Check(email, answer, services.Quota.MergedFor(email)?.Merged.ExtraUsage);
        if (refusal?.Code != CostGate.Unconfirmed)
        {
            DateOnly? record = refusal is null ? DateOnly.FromDateTime(services.Clock.GetLocalNow().DateTime) : null;
            await services.RosterFile.UpdateAsync(
                roster => roster.Find(email) is RosterEntry entry ? roster.With(entry with { CostSettingsConfirmedOn = record }) : roster,
                cancellationToken);
        }

        return refusal is null ? null : Refused(refusal.Code, refusal.Message);
    }

    private static async Task<Result<JsonObject?, string>> OptionalBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength is 0 || (request.ContentLength is null && !request.HasJsonContentType()))
        {
            return Result<JsonObject?, string>.Success(null);
        }

        try
        {
            return await request.ReadFromJsonAsync<JsonNode>(cancellationToken) switch
            {
                null => Result<JsonObject?, string>.Success(null),
                JsonObject node => Result<JsonObject?, string>.Success(node),
                _ => Result<JsonObject?, string>.Failure("the body is a JSON object"),
            };
        }
        catch (System.Text.Json.JsonException)
        {
            return Result<JsonObject?, string>.Failure("the body is not JSON");
        }
        catch (InvalidOperationException)
        {
            return Result<JsonObject?, string>.Failure("the body is a JSON object");
        }
    }

    private static string? Flag(ApiKeyWarning? flag) => flag switch
    {
        ApiKeyWarning.Archived => "archived",
        ApiKeyWarning.Inactive => "inactive",
        ApiKeyWarning.Expired => "expired",
        ApiKeyWarning.ExpiresSoon => "expiresSoon",
        _ => null,
    };

    private static async Task<IResult> PutKeyAsync(
        SecretKind kind,
        string email,
        JsonObject body,
        StoredKeyServices services,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(services);
        Result<AccountEmail, string> parsed = AccountEmail.Parse(email);
        if (parsed.IsFailure)
        {
            return Results.BadRequest(new { error = parsed.Error });
        }

        Result<string, string> key = ParseKey(kind, body);
        if (key.IsFailure)
        {
            return Results.BadRequest(new { error = key.Error });
        }

        AccountEmail target = parsed.Value;
        bool confirmCostSettings = false;
        if (kind == SecretKind.ConsoleApiKey && body["costSettings"] is JsonObject)
        {
            CostGateRefusal? refusal = CostGate.Check(target, CostAnswer(body), services.Quota.MergedFor(target)?.Merged.ExtraUsage);
            if (refusal is { Code: CostGate.SettingOn or CostGate.ExtraUsageRead })
            {
                await services.RosterFile.UpdateAsync(
                    roster => roster.Find(target) is RosterEntry entry ? roster.With(entry with { CostSettingsConfirmedOn = null }) : roster,
                    cancellationToken);
                return Refused(refusal.Code, refusal.Message);
            }

            confirmCostSettings = refusal is null;
        }

        using IDisposable? permit = await services.Gate.TryAcquireAsync(services.Options.MutationGateTimeout, cancellationToken);
        if (permit is null)
        {
            return MutationInProgress();
        }

        if ((await services.RosterFile.ReadForUpdateAsync(cancellationToken)).Find(target) is null)
        {
            return NotOnRoster(target);
        }

        Result<Unit, string> usable = await services.Store.ProbeAsync(cancellationToken);
        Result<Unit, string> written = usable.IsSuccess
            ? await services.Store.WriteAsync(kind, target, key.Value, CancellationToken.None)
            : usable;
        if (written.IsFailure)
        {
            LogStoreRefused(services.Logger, target.Value);
            return Refused("KeyStoreUnavailable", written.Error);
        }

        string label = Label(kind);
        LogKeyStored(services.Logger, label, target.Value);
        return await RecordStoredKeyAsync(kind, target, confirmCostSettings, services);
    }

    private static Result<string, string> ParseKey(SecretKind kind, JsonObject body)
    {
        string field = kind == SecretKind.CiToken ? "token" : "key";
        string? key = body[field] is JsonValue value && value.TryGetValue(out string? text) ? text.Trim() : null;
        if (string.IsNullOrEmpty(key))
        {
            return Result<string, string>.Failure(field + " must be the " + Title(kind) + ", as text");
        }

        return kind == SecretKind.CiToken && !LooksLikeCiToken(key)
            ? Result<string, string>.Failure("token must be the one claude setup-token printed: sk-ant-oat01- followed by letters, digits, '_' and '-'")
            : Result<string, string>.Success(key);
    }

    private static async Task<IResult> RecordStoredKeyAsync(SecretKind kind, AccountEmail target, bool confirmCostSettings, StoredKeyServices services)
    {
        var today = DateOnly.FromDateTime(services.Clock.GetLocalNow().DateTime);
        Result<RosterEntry, string> recorded = await TryRecordAsync(services.RosterFile, kind, target, today, confirmCostSettings ? today : null);
        if (recorded.IsSuccess)
        {
            Func<CiRole, bool> keyed = services.LaneCatalog.IsKeyedNow;
            IReadOnlyList<string> pushesTo = kind == SecretKind.ConsoleApiKey
                ? [.. PushTargets(recorded.Value, keyed).Select(static role => role.KeySecret!.ToString())]
                : [];
            return Results.Ok(new ApiKeyStoredView(DashboardAssembler.View(recorded.Value, keyed, services.Clock.GetUtcNow())!, services.Store.DisplayName, pushesTo));
        }

        Result<Unit, string> undone = await services.Store.DeleteAsync(kind, target, CancellationToken.None);
        LogRecordFailedAfterWrite(services.Logger, Label(kind), target.Value, undone.IsSuccess);
        return Failed("The key was stored but the roster could not record it ("
            + recorded.Error + "), so "
            + (undone.IsSuccess
                ? "it was deleted from the store again. Try again."
                : "it is still in the store and could not be deleted (" + undone.Error + "); remove it by hand: " + ManualRemoval(kind, target)));
    }

    private static async Task<IResult> DeleteKeyAsync(
        SecretKind kind,
        string email,
        bool? keepStoredKey,
        StoredKeyServices services,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        Result<AccountEmail, string> parsed = AccountEmail.Parse(email);
        if (parsed.IsFailure)
        {
            return Results.BadRequest(new { error = parsed.Error });
        }

        AccountEmail target = parsed.Value;
        string label = Label(kind);
        ILogger logger = services.Logger;
        using IDisposable? permit = await services.Gate.TryAcquireAsync(services.Options.MutationGateTimeout, cancellationToken);
        if (permit is null)
        {
            return MutationInProgress();
        }

        RosterEntry? existing = (await services.RosterFile.ReadForUpdateAsync(cancellationToken)).Find(target);
        if (existing is null)
        {
            return NotOnRoster(target);
        }

        StoredKeyRemoval removal = await DeleteStoredKeysAsync(
            services.Store, new StoredKeyRemovalRequest(existing, [kind], keepStoredKey ?? false), logger, CancellationToken.None);
        if (removal.Refusal is string refusal)
        {
            return Refused("StoredKeyKept", refusal);
        }

        if (removal.AllDeleted)
        {
            LogKeyDeleted(logger, label, target.Value);
        }
        else if (removal.Warning is null)
        {
            LogNoKeyRecorded(logger, label, target.Value);
        }

        Result<RosterEntry, string> recorded = await TryRecordAsync(services.RosterFile, kind, target, null);
        if (recorded.IsFailure)
        {
            LogBadgeStale(logger, label, target.Value);
            return Failed("The key is out of the store but the roster could not record that (" + recorded.Error
                + "), so the card still shows a key. Delete it again to clear the badge.");
        }

        return Results.Ok(new ApiKeyDeletionView(DashboardAssembler.View(recorded.Value, services.LaneCatalog.IsKeyedNow, services.Clock.GetUtcNow())!, removal.Warning));
    }

    internal static IReadOnlyList<CiRole> PushTargets(RosterEntry entry, Func<CiRole, bool> keyed) =>
        [.. entry.CiRoles
            .Select(static held => held.Role)
            .Where(role => keyed(role) && role.KeySecret is { Scope: CiSecretScope.Organization })];

    private static string Label(SecretKind kind) => kind switch
    {
        SecretKind.AdminKey => "Admin key",
        SecretKind.CiToken => "CI token",
        _ => "console API key",
    };

    private static string Title(SecretKind kind) => kind switch
    {
        SecretKind.AdminKey => "Admin key",
        SecretKind.CiToken => "CI token",
        _ => "Console API key",
    };

    internal static bool LooksLikeCiToken(string value) =>
        value.StartsWith(CiTokenPrefix, StringComparison.Ordinal)
        && value.Length > CiTokenPrefix.Length
        && value.AsSpan(CiTokenPrefix.Length).IndexOfAnyExcept(_ciTokenCharacters) < 0;

    private const string CiTokenPrefix = "sk-ant-oat01-";

    private static readonly System.Buffers.SearchValues<char> _ciTokenCharacters =
        System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-");

    private static IResult Failed(string message) =>
        Results.Json(new { error = message }, statusCode: StatusCodes.Status500InternalServerError);

    private static async Task<Result<RosterEntry, string>> TryRecordAsync(
        RosterFile rosterFile,
        SecretKind kind,
        AccountEmail target,
        DateOnly? setOn,
        DateOnly? costSettingsConfirmedOn = null)
    {
        try
        {
            RosterEntry? updated = await RecordAsync(rosterFile, kind, target, setOn, costSettingsConfirmedOn);
            return updated is null
                ? Result<RosterEntry, string>.Failure(target.Value + " is no longer on the roster")
                : Result<RosterEntry, string>.Success(updated);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Result<RosterEntry, string>.Failure(exception.GetType().Name);
        }
    }

    internal static async Task<StoredKeyRemoval> DeleteStoredKeysAsync(
        ISecretStore store,
        StoredKeyRemovalRequest request,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(request);
        (RosterEntry entry, IReadOnlyList<SecretKind> kinds, bool keepStoredKey) = request;
        List<string> left = [];
        bool allDeleted = true;
        foreach (SecretKind kind in kinds)
        {
            Result<Unit, string> deleted = await store.DeleteAsync(kind, entry.Email, cancellationToken);
            allDeleted &= deleted.IsSuccess;
            if (deleted.IsSuccess || entry.StoredOn(kind) is null)
            {
                continue;
            }

            string target = SecretNames.Target(kind, entry.Email);
            if (!keepStoredKey)
            {
                LogStoreRefused(logger, entry.Email.Value);
                return new StoredKeyRemoval(
                    "The OS store could not delete the stored key " + target + ": " + deleted.Error
                    + " Nothing was removed from the roster. Fix that and try again, or retry with keepStoredKey=true to go ahead and leave the key in the store.",
                    null,
                    AllDeleted: false);
            }

            string manual = ManualRemoval(kind, entry.Email);
            LogStoredKeyLeft(logger, target, manual);
            left.Add("The stored key " + target + " was left in the OS store (" + deleted.Error + "); remove it by hand: " + manual);
        }

        return new StoredKeyRemoval(null, left.Count == 0 ? null : string.Join(" ", left), allDeleted);
    }

    internal static string ManualRemoval(SecretKind kind, AccountEmail email) => OperatingSystem.IsWindows()
        ? "cmdkey /delete:" + SecretNames.Target(kind, email)
        : "unlock the keyring, then run secret-tool clear kind " + SecretNames.Kind(kind) + " email " + email.Value;

    private static async Task<RosterEntry?> RecordAsync(
        RosterFile rosterFile,
        SecretKind kind,
        AccountEmail target,
        DateOnly? setOn,
        DateOnly? costSettingsConfirmedOn)
    {
        RosterEntry? updated = null;
        await rosterFile.UpdateAsync(
            roster =>
            {
                if (roster.Find(target) is not RosterEntry entry)
                {
                    updated = null;
                    return roster;
                }

                updated = kind switch
                {
                    SecretKind.AdminKey => entry with { AdminKeySetOn = setOn },
                    SecretKind.CiToken => entry with { CiTokenStoredOn = setOn },
                    _ => entry with
                    {
                        ConsoleApiKeySetOn = setOn,
                        CostSettingsConfirmedOn = costSettingsConfirmedOn ?? entry.CostSettingsConfirmedOn,
                    },
                };
                return roster.With(updated);
            },
            CancellationToken.None);
        return updated;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Key} for {Account} stored")]
    private static partial void LogKeyStored(ILogger logger, string key, string account);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Key} for {Account} deleted")]
    private static partial void LogKeyDeleted(ILogger logger, string key, string account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the OS store refused a stored key for {Account}")]
    private static partial void LogStoreRefused(ILogger logger, string account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "stored key {Target} was left in the OS store at the operator's request; to remove it by hand: {Command}")]
    private static partial void LogStoredKeyLeft(ILogger logger, string target, string command);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Key} for {Account} stored but not recorded on the roster; deleted from the store again: {Undone}")]
    private static partial void LogRecordFailedAfterWrite(ILogger logger, string key, string account, bool undone);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Key} for {Account} deleted from the store but the roster still records it; the card's badge is stale")]
    private static partial void LogBadgeStale(ILogger logger, string key, string account);

    [LoggerMessage(Level = LogLevel.Information, Message = "console API key for {Account} pushed to secret {Secret}")]
    private static partial void LogKeyPushed(ILogger logger, string account, string secret);

    [LoggerMessage(Level = LogLevel.Warning, Message = "console API key for {Account} could not be pushed to secret {Secret}")]
    private static partial void LogKeyPushFailed(ILogger logger, string account, string secret);

    [LoggerMessage(Level = LogLevel.Information, Message = "no stored {Key} recorded for {Account}")]
    private static partial void LogNoKeyRecorded(ILogger logger, string key, string account);

    [LoggerMessage(Level = LogLevel.Information, Message = "API key check for {Account}: {Outcome}, {Standing}")]
    private static partial void LogChecked(ILogger logger, string account, string outcome, string standing);

    [LoggerMessage(Level = LogLevel.Warning, Message = "API key check for {Account} could not list keys: {Kind}")]
    private static partial void LogCheckFailed(ILogger logger, string account, AdminApiFailureKind kind);
}

internal sealed record StoredKeyRemovalRequest(RosterEntry Entry, IReadOnlyList<SecretKind> Kinds, bool KeepStoredKey);

internal sealed record StoredKeyRemoval(string? Refusal, string? Warning, bool AllDeleted);

internal sealed record ApiKeyPushView(RosterEntryView? Roster, string Message, int Failed);

internal sealed record ApiKeyStoredView(RosterEntryView Roster, string StoredIn, IReadOnlyList<string> PushesTo);

internal sealed record ApiKeyDeletionView(RosterEntryView Roster, string? Warning);

internal sealed record ApiKeyCheckView(
    string Outcome,
    string? Reason,
    string? Name,
    string? Status,
    DateTimeOffset? ExpiresAt,
    string? Flag,
    DateTimeOffset CheckedAt);
