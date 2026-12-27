using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Tests;

internal sealed class SetupTokenScript : ChildScript<ScriptedSetupTokenChild>
{
    private const char Escape = (char)0x1b;

    public const string TokenPrefix = "sk-ant-" + "oat01-";

    public static readonly string Token = FakeToken('T', 95);

    public static string FakeToken(char filler, int length) => TokenPrefix + new string(filler, length) + "AA";

    public const string SignInUrl =
        "https://claude.com/cai/oauth/authorize?code=true&client_id=cli&response_type=code&scope=user%3Ainference&code_challenge=c0de&code_challenge_method=S256&state=scripted";

    public Action<ScriptedSetupTokenChild, string> OnCode { get; set; } = static (child, _) => child.Emit(SuccessScreen(Token));

    public static string SuccessScreen(string token) =>
        Escape + "[2K" + Escape + "[32m✓ Long-lived authentication token created successfully!" + Escape + "[39m\r\n\r\n"
        + "Your OAuth token (valid for 1 year):\r\n\r\n"
        + Escape + "[1m" + token + Escape + "[22m\r\n\r\n"
        + "Store this token securely. You won't be able to see it again.\r\n";

    public static string RetryScreen =>
        Escape + "[31mOAuth error: Request failed with status code 400" + Escape + "[39m\r\n\r\n Press Enter to retry.\r\n";

    protected override ScriptedSetupTokenChild CreateChild(IReadOnlyList<string> arguments, string configDirectory) => new(this, arguments, configDirectory);
}

internal sealed class ScriptedSetupTokenChild : ScriptedChild
{
    private readonly SetupTokenScript _script;

    public ScriptedSetupTokenChild(SetupTokenScript script, IReadOnlyList<string> arguments, string configDirectory)
        : base(arguments, configDirectory)
    {
        _script = script;
        Emit(Escape + "[?25lWelcome to Claude Code v2.1.290\r\n\r\n");
        if (script.PrintsUrl)
        {
            Emit(" Browser didn't open? Use the url below to sign in (c to copy)\r\n\r\n" + Escape + "[2m" + SetupTokenScript.SignInUrl[..40]);
            Emit(SetupTokenScript.SignInUrl[40..] + Escape + "[22m\r\n\r\n Paste code here if prompted > ");
        }
    }

    protected override Task AnswerAsync(string code)
    {
        _script.OnCode(this, code);
        return Task.CompletedTask;
    }
}

internal sealed class RecordingSecretWriter : ICiSecretWriter
{
    public string? CheckError { get; set; }

    public string? SetError { get; set; }

    public Func<CiTokenSecret, string?>? SetErrorFor { get; set; }

    public Func<CiTokenSecret, Task<string?>>? SetErrorForAsync { get; set; }

    public List<(CiTokenSecret Secret, OrgSecretVisibility? Visibility, IReadOnlyList<string> Repositories, string Value)> Sets { get; } = [];

    public int Checks { get; private set; }

    public Task<Result<Unit, string>> CheckAsync(CancellationToken cancellationToken)
    {
        Checks++;
        return Task.FromResult(CheckError is string error ? Result<Unit, string>.Failure(error) : Result<Unit, string>.Success(Unit.Value));
    }

    public async Task<Result<Unit, string>> SetAsync(
        CiTokenSecret secret,
        OrgSecretVisibility? visibility,
        IReadOnlyList<string> repositories,
        string value,
        CancellationToken cancellationToken)
    {
        Sets.Add((secret, visibility, repositories, value));
        string? failure = SetErrorFor?.Invoke(secret);
        if (failure is null && SetErrorForAsync is not null)
        {
            failure = await SetErrorForAsync(secret);
        }

        failure ??= SetError;
        return failure is string error ? Result<Unit, string>.Failure(error) : Result<Unit, string>.Success(Unit.Value);
    }
}

internal sealed class RecordingVariableWriter : IGhVariableWriter
{
    public List<(string Organization, string Name, string Value, string Visibility)> Calls { get; } = [];

    public Result<Unit, GhApiFailure> Answer { get; set; } = Result<Unit, GhApiFailure>.Success(Unit.Value);

    public Task<Result<Unit, GhApiFailure>> SetOrganizationVariableAsync(string organization, string name, string value, VariableVisibility visibility, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(visibility);
        Calls.Add((organization, name, value, visibility.Kind));
        return Task.FromResult(Answer);
    }
}
