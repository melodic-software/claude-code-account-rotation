using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.App.Sandbox;

internal sealed class SandboxClaudeCli(SandboxRuntime runtime, ClaudeStateFile stateFile) : IClaudeCliAuthStatus, IClaudeCliLogout
{
    private static readonly ClaudeAuthStatus _loggedOut = new(false, null, "none", null, null, null);

    public async Task<Result<ClaudeAuthStatus, string>> ReadAsync(string? configDirectory, CancellationToken cancellationToken)
    {
        string targetDir = string.IsNullOrWhiteSpace(configDirectory)
            ? runtime.Configuration.LiveConfigDirectory
            : Path.GetFullPath(configDirectory);

        if (runtime.IsDirectoryLoggedOut(targetDir))
        {
            return Result<ClaudeAuthStatus, string>.Success(_loggedOut);
        }

        string? email = await SandboxLiveAccount.EmailAsync(runtime, stateFile, cancellationToken);

        return email is null
            ? Result<ClaudeAuthStatus, string>.Success(_loggedOut)
            : Result<ClaudeAuthStatus, string>.Success(new ClaudeAuthStatus(true, email, "claude.ai", "Sandbox Org", "max", null));
    }

    public Task<Result<Unit, string>> LogoutAsync(string configDirectory, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configDirectory);
        string normalized = Path.GetFullPath(configDirectory);
        runtime.MarkDirectoryLoggedOut(normalized);
        runtime.RecordSideEffect(
            "claude.logout",
            Path.GetFileName(Path.TrimEndingDirectorySeparator(normalized)),
            ("configDirectory", normalized));
        return Task.FromResult(Result<Unit, string>.Success(Unit.Value));
    }
}

internal static class SandboxLiveAccount
{
    public static async Task<string?> EmailAsync(SandboxRuntime runtime, ClaudeStateFile stateFile, CancellationToken cancellationToken)
    {
        OAuthAccountBlock? liveAccount = await stateFile.ReadAccountBlockAsync(cancellationToken);
        return liveAccount?.Email?.Value
            ?? runtime.Scenario.Accounts.FirstOrDefault(static a => a.IsLive)?.Email;
    }
}

internal sealed class SandboxLiveUsageReader(SandboxRuntime runtime, ClaudeStateFile stateFile) : ILiveUsageReader
{
    public async Task<Result<LiveUsageAnswer, string>> ReadAsync(CancellationToken cancellationToken)
    {
        if (runtime.Faults.UsageFailureDetail() is string rateLimited)
        {
            return Result<LiveUsageAnswer, string>.Failure(rateLimited);
        }

        string? email = await SandboxLiveAccount.EmailAsync(runtime, stateFile, cancellationToken);
        if (email is null || runtime.FindAccountByEmail(email) is not SandboxAccountScenario account)
        {
            return Result<LiveUsageAnswer, string>.Failure("no live sandbox account found");
        }

        DateTimeOffset now = runtime.Clock.GetUtcNow();
        JsonObject payload = SandboxUsagePayload.Build(account);
        return Result<LiveUsageAnswer, string>.Success(new LiveUsageAnswer(payload, now));
    }
}

internal sealed class SandboxUsageEndpointClient(SandboxRuntime runtime) : IUsageEndpointClient
{
    public Task<Result<JsonDocument, UsageReadFailure>> ReadUsageAsync(string accessToken, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        if (runtime.Faults.UsageFailure() is UsageReadFailure rateLimited)
        {
            return Task.FromResult(Result<JsonDocument, UsageReadFailure>.Failure(rateLimited));
        }

        if (runtime.FindAccountByToken(accessToken) is not SandboxAccountScenario account)
        {
            return Task.FromResult(Result<JsonDocument, UsageReadFailure>.Failure(new UsageReadFailure(
                UsageReadFailureKind.Unauthorized,
                "sandbox access token did not match any scenario account")));
        }

        JsonObject payload = SandboxUsagePayload.Build(account);
        var document = JsonDocument.Parse(payload.ToJsonString());
        return Task.FromResult(Result<JsonDocument, UsageReadFailure>.Success(document));
    }
}

internal sealed class SandboxTokenRefreshClient(SandboxRuntime runtime) : ITokenRefreshClient
{
    public Task<Result<RefreshedTokens, UsageReadFailure>> RefreshAsync(string refreshToken, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(refreshToken);
        if (runtime.Faults.UsageFailure() is UsageReadFailure rateLimited)
        {
            return Task.FromResult(Result<RefreshedTokens, UsageReadFailure>.Failure(rateLimited));
        }

        if (runtime.FindAccountByToken(refreshToken) is not SandboxAccountScenario account)
        {
            return Task.FromResult(Result<RefreshedTokens, UsageReadFailure>.Failure(new UsageReadFailure(
                UsageReadFailureKind.LoginRejected,
                "sandbox refresh token did not match any scenario account")));
        }

        int seq = runtime.NextRefreshSequence();
        string suffix = "-r" + seq.ToString(CultureInfo.InvariantCulture);
        string nextAccess = SandboxRuntime.InitialAccessToken(account.Email) + suffix;
        string nextRefresh = SandboxRuntime.InitialRefreshToken(account.Email) + suffix;
        runtime.RegisterTokens(account.Email, nextAccess, nextRefresh);
        runtime.RecordSideEffect(
            "token.refresh",
            account.Email,
            ("email", account.Email),
            ("sequence", seq.ToString(CultureInfo.InvariantCulture)));

        DateTimeOffset now = runtime.Clock.GetUtcNow();
        RefreshedTokens tokens = new(
            nextAccess,
            nextRefresh,
            now.AddHours(8),
            now.AddDays(28),
            ["user:inference", "user:profile"]);
        return Task.FromResult(Result<RefreshedTokens, UsageReadFailure>.Success(tokens));
    }
}

internal sealed class SandboxAdminApiKeysClient(SandboxRuntime runtime) : IAdminApiKeysClient
{
    public Task<Result<IReadOnlyList<ListedApiKey>, AdminApiFailure>> ListAsync(string adminKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(adminKey);
        if (runtime.Faults.UsageRateLimited)
        {
            return Task.FromResult(Result<IReadOnlyList<ListedApiKey>, AdminApiFailure>.Failure(
                new AdminApiFailure(AdminApiFailureKind.RateLimited, "sandbox injected rate limit")));
        }

        DateTimeOffset now = runtime.Clock.GetUtcNow();
        List<ListedApiKey> keys =
        [
            .. runtime.Scenario.Accounts
                .Where(static a => a.HasConsoleApiKey)
                .Select((a, idx) => new ListedApiKey(
                    "apikey-sandbox-" + (idx + 1).ToString(CultureInfo.InvariantCulture),
                    "sandbox-" + (a.Alias ?? a.Email),
                    "active",
                    "sk-ant-api03-***" + (idx + 1).ToString("D2", CultureInfo.InvariantCulture),
                    now.AddDays(90))),
        ];
        return Task.FromResult(Result<IReadOnlyList<ListedApiKey>, AdminApiFailure>.Success(keys));
    }
}

internal sealed class SandboxLoginSessions(SandboxRuntime runtime)
{
    private readonly ConcurrentDictionary<string, LoginSession> _sessions = new(StringComparer.Ordinal);

    public LoginSession Open(AccountEmail email, Uri signInUrl, string message, SessionFamilyId? family = null)
    {
        LoginSession session = new(
            LoginSessionId.New(),
            email,
            signInUrl,
            LoginSessionState.Pending,
            message,
            runtime.Clock.GetUtcNow().AddMinutes(10),
            family);
        _sessions[session.Id.Value] = session;
        return session;
    }

    public Result<LoginSession, string> Complete(LoginSessionId id, string notFoundMessage, string completedMessage, string sideEffectKind)
    {
        if (!_sessions.TryGetValue(id.Value, out LoginSession? existing))
        {
            return Result<LoginSession, string>.Failure(notFoundMessage);
        }

        LoginSession completed = existing with
        {
            State = LoginSessionState.Completed,
            Message = completedMessage,
        };
        _sessions[id.Value] = completed;
        runtime.RecordSideEffect(
            sideEffectKind,
            existing.Email.Value,
            ("email", existing.Email.Value),
            ("sessionId", id.Value));
        return Result<LoginSession, string>.Success(completed);
    }

    public LoginSession? Cancel(LoginSessionId id, string cancelledMessage, string sideEffectKind)
    {
        if (!_sessions.TryGetValue(id.Value, out LoginSession? existing))
        {
            return null;
        }

        if (existing.State != LoginSessionState.Pending)
        {
            return existing;
        }

        LoginSession cancelled = existing with
        {
            State = LoginSessionState.Cancelled,
            Message = cancelledMessage,
        };
        _sessions[id.Value] = cancelled;
        runtime.RecordSideEffect(
            sideEffectKind,
            existing.Email.Value,
            ("email", existing.Email.Value),
            ("sessionId", id.Value));
        return cancelled;
    }

    public LoginSession? Status(LoginSessionId id) => _sessions.GetValueOrDefault(id.Value);
}

internal sealed class SandboxLoginSessionRunner(SandboxRuntime runtime) : ILoginSessionRunner, ISessionFamilyLoginRunner
{
    private readonly SandboxLoginSessions _sessions = new(runtime);

    public Task<Result<LoginSession, string>> StartAsync(AccountEmail email, string folderPath, CancellationToken cancellationToken)
    {
        Uri url = new("https://claude.ai/oauth/authorize?sandbox=1&login_hint=" + Uri.EscapeDataString(email.Value));
        LoginSession session = _sessions.Open(email, url, "Sandbox login session ready.");
        runtime.RecordSideEffect(
            "claude.login.start",
            email.Value,
            ("email", email.Value),
            ("sessionId", session.Id.Value));
        return Task.FromResult(Result<LoginSession, string>.Success(session));
    }

    public Task<Result<LoginSession, string>> SubmitCodeAsync(LoginSessionId id, string code, CancellationToken cancellationToken) =>
        Task.FromResult(_sessions.Complete(
            id,
            notFoundMessage: "no sandbox login session with that id",
            completedMessage: "Sandbox login completed.",
            sideEffectKind: "claude.login.complete"));

    public LoginSession? Cancel(LoginSessionId id) =>
        _sessions.Cancel(id, "Sandbox login cancelled.", "claude.login.cancel");

    public LoginSession? Status(LoginSessionId id) => _sessions.Status(id);

    public bool IsRunningAgainst(string folderPath) => false;

    public Task<Result<LoginSession, SessionFamilyLoginError>> StartSessionFamilyAsync(
        AccountEmail email,
        SessionFamilyId? familyId,
        CancellationToken cancellationToken)
    {
        SessionFamilyId resolvedFamily = familyId ?? SessionFamilyId.Parse("s2").Value;
        Uri url = new("https://claude.ai/oauth/authorize?sandbox=1&family=" + Uri.EscapeDataString(resolvedFamily.Value));
        LoginSession session = _sessions.Open(email, url, "Sandbox session-family login ready.", resolvedFamily);
        runtime.RecordSideEffect(
            "claude.login.session-family.start",
            email.Value,
            ("email", email.Value),
            ("family", resolvedFamily.Value),
            ("sessionId", session.Id.Value));
        return Task.FromResult(Result<LoginSession, SessionFamilyLoginError>.Success(session));
    }

    public bool IsSessionFamilyLoginRunning(AccountEmail email) => false;
}

internal sealed class SandboxCiTokenSessionRunner(SandboxRuntime runtime) : ICiTokenSessionRunner
{
    private readonly SandboxLoginSessions _sessions = new(runtime);

    public Task<Result<LoginSession, string>> StartAsync(CiTokenRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        Uri url = new("https://claude.ai/oauth/authorize?sandbox=1&setup_token=1&login_hint=" + Uri.EscapeDataString(request.Email.Value));
        LoginSession session = _sessions.Open(request.Email, url, "Sandbox CI token session ready.");
        runtime.RecordSideEffect(
            "claude.setup-token.start",
            request.Email.Value,
            ("email", request.Email.Value),
            ("roleCount", request.Roles.Count.ToString(CultureInfo.InvariantCulture)),
            ("sessionId", session.Id.Value));
        return Task.FromResult(Result<LoginSession, string>.Success(session));
    }

    public Task<Result<LoginSession, string>> SubmitCodeAsync(LoginSessionId id, string code, CancellationToken cancellationToken) =>
        Task.FromResult(_sessions.Complete(
            id,
            notFoundMessage: "no sandbox CI token session with that id",
            completedMessage: "Sandbox CI token generated and recorded.",
            sideEffectKind: "claude.setup-token.complete"));

    public LoginSession? Cancel(LoginSessionId id) =>
        _sessions.Cancel(id, "Sandbox CI token session cancelled.", "claude.setup-token.cancel");

    public LoginSession? Status(LoginSessionId id) => _sessions.Status(id);
}

internal static class SandboxUsagePayload
{
    public static string SeverityFor(double percent)
    {
        if (percent >= 90)
        {
            return "critical";
        }

        return percent >= 70 ? "warning" : "ok";
    }

    public static JsonObject Build(SandboxAccountScenario account)
    {
        JsonArray limits = [];
        foreach (SandboxUsageWindowScenario window in account.UsageWindows)
        {
            string group = string.Equals(window.Kind, "session", StringComparison.OrdinalIgnoreCase) ? "session" : "weekly";
            JsonObject entry = new()
            {
                ["kind"] = window.Kind,
                ["group"] = group,
                ["percent"] = window.Percent,
                ["severity"] = window.Severity ?? SandboxUsagePayload.SeverityFor(window.Percent),
                ["resets_at"] = window.ResetsAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                ["scope"] = string.IsNullOrWhiteSpace(window.ScopeDisplayName)
                    ? null
                    : new JsonObject { ["model"] = new JsonObject { ["display_name"] = window.ScopeDisplayName } },
                ["is_active"] = window.IsActive,
            };
            limits.Add(entry);
        }

        return new JsonObject
        {
            ["limits"] = limits,
            ["extra_usage"] = new JsonObject
            {
                ["is_enabled"] = false,
                ["disabled_reason"] = "not_enabled",
                ["spend_limit_reached"] = false,
            },
        };
    }
}
