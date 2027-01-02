using System.Text.Json;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.App.Tests.Quota;

internal sealed class ScriptedUsage : IUsageEndpointClient
{
    public List<string> AccessTokens { get; } = [];

    public Queue<Result<JsonDocument, UsageReadFailure>> Answers { get; } = new();

    public Func<int, Result<JsonDocument, UsageReadFailure>>? AnswerAt { get; set; }

    public Action? BeforeAnswer { get; set; }

    public bool Unscripted { get; private set; }

    public int Calls => AccessTokens.Count;

    public static Result<JsonDocument, UsageReadFailure> Ok(string body = """{"limits":[{"kind":"session","percent":43,"is_active":true}]}""") =>
        Result<JsonDocument, UsageReadFailure>.Success(JsonDocument.Parse(body));

    public static Result<JsonDocument, UsageReadFailure> Failed(UsageReadFailureKind kind, TimeSpan? retryAfter = null) =>
        Result<JsonDocument, UsageReadFailure>.Failure(new UsageReadFailure(kind, "scripted " + kind, retryAfter));

    public Task<Result<JsonDocument, UsageReadFailure>> ReadUsageAsync(string accessToken, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AccessTokens.Add(accessToken);
        BeforeAnswer?.Invoke();
        if (Answers.Count > 0)
        {
            return Task.FromResult(Answers.Dequeue());
        }

        if (AnswerAt is not null)
        {
            return Task.FromResult(AnswerAt(AccessTokens.Count));
        }

        Unscripted = true;
        return Task.FromResult(Failed(UsageReadFailureKind.Transport));
    }
}

internal sealed class ScriptedLiveUsage : ILiveUsageReader
{
    public const string NoCli = "no CLI in this test";

    public Queue<Result<LiveUsageAnswer, string>> Answers { get; } = new();

    public Func<Task>? BeforeAnswer { get; set; }

    public int Calls { get; private set; }

    public static Result<LiveUsageAnswer, string> Ok(DateTimeOffset capturedAt, double percent = 61) =>
        Result<LiveUsageAnswer, string>.Success(new LiveUsageAnswer(
            (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse("{\"limits\":[{\"kind\":\"session\",\"percent\":" + percent.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"is_active\":true}]}")!,
            capturedAt));

    public Exception? Throws { get; set; }

    public async Task<Result<LiveUsageAnswer, string>> ReadAsync(CancellationToken cancellationToken)
    {
        Calls++;
        if (BeforeAnswer is not null)
        {
            await BeforeAnswer();
        }

        if (Throws is not null)
        {
            throw Throws;
        }

        return Answers.Count > 0 ? Answers.Dequeue() : Result<LiveUsageAnswer, string>.Failure(NoCli);
    }
}

internal sealed class ScriptedTokens : ITokenRefreshClient
{
    public List<string> RefreshTokens { get; } = [];

    public Queue<Result<RefreshedTokens, UsageReadFailure>> Answers { get; } = new();

    public Func<int, Result<RefreshedTokens, UsageReadFailure>>? AnswerAt { get; set; }

    public bool Unscripted { get; private set; }

    public int Calls => RefreshTokens.Count;

    public static Result<RefreshedTokens, UsageReadFailure> Rotated(
        string suffix,
        DateTimeOffset accessTokenExpiresAt,
        DateTimeOffset? loginExpiresAt) =>
        Result<RefreshedTokens, UsageReadFailure>.Success(
            new RefreshedTokens("access-" + suffix, "refresh-" + suffix, accessTokenExpiresAt, loginExpiresAt, ["user:inference"]));

    public static Result<RefreshedTokens, UsageReadFailure> Failed(UsageReadFailureKind kind, TimeSpan? retryAfter = null) =>
        Result<RefreshedTokens, UsageReadFailure>.Failure(new UsageReadFailure(kind, "scripted " + kind, retryAfter));

    public Task<Result<RefreshedTokens, UsageReadFailure>> RefreshAsync(string refreshToken, CancellationToken cancellationToken)
    {
        RefreshTokens.Add(refreshToken);
        if (Answers.Count > 0)
        {
            return Task.FromResult(Answers.Dequeue());
        }

        if (AnswerAt is not null)
        {
            return Task.FromResult(AnswerAt(RefreshTokens.Count));
        }

        Unscripted = true;
        return Task.FromResult(Failed(UsageReadFailureKind.Transport));
    }
}

internal sealed class ScriptedLogins : ILoginSessionRunner
{
    public HashSet<string> Busy { get; } = [with(StringComparer.OrdinalIgnoreCase)];

    public Action<string>? OnAsk { get; set; }

    public Task<Result<LoginSession, string>> StartAsync(AccountEmail email, string folderPath, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<Result<LoginSession, string>> SubmitCodeAsync(LoginSessionId id, string code, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public LoginSession? Cancel(LoginSessionId id) => null;

    public LoginSession? Status(LoginSessionId id) => null;

    public bool IsRunningAgainst(string folderPath)
    {
        OnAsk?.Invoke(folderPath);
        return Busy.Contains(Path.GetFullPath(folderPath));
    }
}

internal sealed class FaultyPairStore(ICredentialPairStore inner) : ICredentialPairStore
{
    public static IOException Locked => new("the credential file is locked by another process");

    public Exception? ThrowOnReadLiveWith { get; set; }

    public Exception? ThrowOnWriteWith { get; set; }

    public string? RefuseWriteWith { get; set; }

    public int WriteAttempts { get; private set; }

    public Task<CredentialPair?> ReadLiveAsync(CancellationToken cancellationToken) =>
        ThrowOnReadLiveWith is Exception fault ? Task.FromException<CredentialPair?>(fault) : inner.ReadLiveAsync(cancellationToken);

    public Task<CredentialPair?> ReadParkedAsync(string folderPath, CancellationToken cancellationToken) =>
        inner.ReadParkedAsync(folderPath, cancellationToken);

    public Task MoveLiveToParkedAsync(string folderPath, CancellationToken cancellationToken) =>
        inner.MoveLiveToParkedAsync(folderPath, cancellationToken);

    public Task MoveParkedToLiveAsync(string folderPath, CancellationToken cancellationToken) =>
        inner.MoveParkedToLiveAsync(folderPath, cancellationToken);

    public Task MoveParkedToQuarantineAsync(string folderPath, string destinationDirectory, CancellationToken cancellationToken) =>
        inner.MoveParkedToQuarantineAsync(folderPath, destinationDirectory, cancellationToken);

    public Task<Result<Unit, string>> WriteParkedAsync(string folderPath, CredentialPair pair, RefreshTokenFingerprint expected, CancellationToken cancellationToken)
    {
        WriteAttempts++;
        if (ThrowOnWriteWith is Exception fault)
        {
            throw fault;
        }

        return RefuseWriteWith is string refusal
            ? Task.FromResult(Result<Unit, string>.Failure(refusal))
            : inner.WriteParkedAsync(folderPath, pair, expected, cancellationToken);
    }

    public Task<Result<IAsyncDisposable, string>> AcquireRefreshLockAsync(TimeSpan waitBound, CancellationToken cancellationToken) =>
        inner.AcquireRefreshLockAsync(waitBound, cancellationToken);

    public string? FreshLockFileName(TimeSpan maxAge) => inner.FreshLockFileName(maxAge);
}

internal sealed class CannedIdentity : IClaudeCliAuthStatus
{
    public string? Email { get; set; }

    public Task<Result<ClaudeAuthStatus, string>> ReadAsync(string? configDirectory, CancellationToken cancellationToken) =>
        Task.FromResult(Result<ClaudeAuthStatus, string>.Success(new ClaudeAuthStatus(true, Email, "claude.ai", "Personal", "max", null)));
}
