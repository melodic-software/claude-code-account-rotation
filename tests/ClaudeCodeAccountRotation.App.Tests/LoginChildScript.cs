using System.Text.Json.Nodes;
using System.Threading.Channels;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Tests;

internal sealed class LoginChildScript
{
    public const string AuthorizeBase = "https://claude.com/cai/oauth/authorize";

    private readonly Lock _childrenGate = new();
    private readonly List<ScriptedLoginChild> _children = [];

    public IReadOnlyList<ScriptedLoginChild> Children
    {
        get
        {
            lock (_childrenGate)
            {
                return [.. _children];
            }
        }
    }

    public ScriptedLoginChild Last => Children[^1];

    public string? StartError { get; set; }

    public bool PrintsUrl { get; set; } = true;

    public Func<ScriptedLoginChild, string, Task> OnCode { get; set; } = (child, code) =>
    {
        child.Emit("Invalid code (" + code + "). Please make sure the full code was copied.\r\n");
        return Task.CompletedTask;
    };

    public static async Task CompleteLoginAsync(ScriptedLoginChild child, string code)
    {
        ArgumentNullException.ThrowIfNull(child);
        await CredentialFiles.WriteAsync(child.ConfigDirectory, "refresh-" + child.Email, CancellationToken.None);
        JsonObject state = new() { ["numStartups"] = 1, ["oauthAccount"] = AppFactory.AccountJson(child.Email) };
        await File.WriteAllTextAsync(Path.Combine(child.ConfigDirectory, ".claude.json"), state.ToJsonString(), CancellationToken.None);
        Directory.CreateDirectory(Path.Combine(child.ConfigDirectory, "backups"));
        child.Emit("Login successful. Logged in as " + child.Email + ".\r\n");
        child.Exit();
    }

    public Result<ILoginChild, string> Start(IReadOnlyList<string> arguments, string configDirectory)
    {
        if (StartError is string error)
        {
            return Result<ILoginChild, string>.Failure(error);
        }

        ScriptedLoginChild child = new(this, arguments, configDirectory);
        lock (_childrenGate)
        {
            _children.Add(child);
        }

        return Result<ILoginChild, string>.Success(child);
    }
}

internal sealed class ScriptedLoginChild : ILoginChild
{
    private const char Escape = (char)0x1b;
    private const char Bell = (char)0x07;

    private readonly LoginChildScript _script;
    private readonly Channel<string> _chunks = Channel.CreateUnbounded<string>();

    public ScriptedLoginChild(LoginChildScript script, IReadOnlyList<string> arguments, string configDirectory)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(arguments);
        _script = script;
        Arguments = [.. arguments];
        ConfigDirectory = configDirectory;
        Email = arguments.SkipWhile(static argument => argument != "--email").Skip(1).FirstOrDefault() ?? "unknown@example.com";
        SignInUrl = LoginChildScript.AuthorizeBase + "?code=true&client_id=cli&redirect_uri="
            + Uri.EscapeDataString("https://platform.claude.com/oauth/code/callback")
            + "&login_hint=" + Uri.EscapeDataString(Email);
        if (script.PrintsUrl)
        {
            Emit(Escape + "]8;;" + SignInUrl + Bell + SignInUrl + Escape + "]8;;" + Bell
                + "\r\nPaste code here if prompted > ");
        }
        else
        {
            Emit("Opening browser...\r\n");
        }
    }

    public IReadOnlyList<string> Arguments { get; }

    public string ConfigDirectory { get; }

    public string Email { get; }

    public string SignInUrl { get; }

    public List<string> CodesWritten { get; } = [];

    public bool Killed { get; private set; }

    public void Emit(string chunk) => _chunks.Writer.TryWrite(chunk);

    public void Exit() => _chunks.Writer.TryComplete();

    public async Task<string?> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _chunks.Reader.ReadAsync(cancellationToken);
        }
        catch (ChannelClosedException)
        {
            return null;
        }
    }

    public Task WriteCodeAsync(string code, CancellationToken cancellationToken)
    {
        CodesWritten.Add(code);
        return _script.OnCode(this, code);
    }

    public void Kill()
    {
        Killed = true;
        _chunks.Writer.TryComplete();
    }

    public void Dispose() => Kill();
}
